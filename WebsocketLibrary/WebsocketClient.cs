using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LucHeart.WebsocketLibrary.Reconnection;
using LucHeart.WebsocketLibrary.Serialization;
using LucHeart.WebsocketLibrary.Updatables;
using LucHeart.WebsocketLibrary.Utils;
using Microsoft.Extensions.Logging;
using OneOf.Types;
using OpenShock.MinimalEvents;

namespace LucHeart.WebsocketLibrary;

/// <summary>
/// Reconnecting websocket client. Framing, the connection lifetime and the reconnect policy live
/// here, the wire format comes from the <see cref="IWebsocketMessageCodec{TRec,TSend}"/> it is
/// given.
/// </summary>
/// <typeparam name="TRec">Type of received messages.</typeparam>
/// <typeparam name="TSend">Type of sent messages.</typeparam>
public class WebsocketClient<TRec, TSend> : IAsyncDisposable
{
    private readonly IWebsocketMessageCodec<TRec, TSend> _codec;
    private readonly WebsocketConnectHook _connectHook;

    private readonly ILogger? _logger;
    private ClientWebSocket? _clientWebSocket;

    private readonly CancellationTokenSource _dispose;
    private CancellationTokenSource? _currentConnectionToken;
    private readonly IDictionary<string, string> _headers = new Dictionary<string, string>();
    private readonly IReconnectPolicy _reconnectPolicy;
    private readonly ReconnectionContext _reconnectionContext = new();
    private readonly TimeSpan _keepAliveInterval;
    private readonly TimeSpan _keepAliveTimeout;
    private readonly uint _maxMessageSize;

    /// <summary>
    /// Upper bound for each step of closing: sending the close frame, waiting for the server to
    /// answer it, and waiting for the message handlers to finish.
    /// </summary>
    private readonly TimeSpan _closeTimeout;

    private Channel<TSend> _channel = Channel.CreateUnbounded<TSend>();

    /// <summary>
    /// Received messages waiting for the dispatch loop, only used in
    /// <see cref="MessageDispatchMode.Ordered"/>. Lives as long as the client, not the connection,
    /// so messages that came in just before a disconnect are still delivered.
    /// </summary>
    private readonly Channel<TRec>? _receivedMessages;

    private Task? _dispatchLoop;

    // Set while code runs inside the connection lifetime (OnConnected, OnConnectError,
    // OnDisconnected) or the ordered dispatch loop (OnMessage). CloseAsync waits for both to wind
    // down, which would hang when it is called from inside one of them, so it skips that wait.
    private readonly AsyncLocal<bool> _inLifetime = new();
    private readonly AsyncLocal<bool> _inDispatchLoop = new();

    private Task? _messageLoop;

    /// <summary>
    /// The running <see cref="WebsocketLifetime"/>, so <see cref="CloseAsync"/> can wait for the
    /// server to answer its close frame.
    /// </summary>
    private Task? _currentLifetime;

    // Ints rather than bools so they can be flipped atomically on every target.
    private int _disposed;
    private int _isStarted;

    /// <summary>
    /// Guards <see cref="_closeRequested"/> together with swapping <see cref="_channel"/>, so a
    /// reconnect can never hand out a fresh, open send channel after <see cref="CloseAsync"/>.
    /// </summary>
    private readonly object _closeLock = new();
    private bool _closeRequested;
    private Task? _closeTask;

    public WebsocketClient(WebsocketConnectHook connectHook, IWebsocketMessageCodec<TRec, TSend> codec,
        WebsocketClientOptions? options = null) : this(codec, options)
    {
        _connectHook = connectHook;
    }

    public WebsocketClient(Uri uri, IWebsocketMessageCodec<TRec, TSend> codec,
        WebsocketClientOptions? options = null) : this(codec, options)
    {
        _connectHook = () => Task.FromResult(OneOf.OneOf<WebsocketConnectOptions, Error>.FromT0(
            new WebsocketConnectOptions
            {
                Uri = uri
            }));
    }

#pragma warning disable CS8618 // Connect hook is set by the two public constructors, so it is never null.
    private WebsocketClient(IWebsocketMessageCodec<TRec, TSend> codec, WebsocketClientOptions? options)
#pragma warning restore CS8618
    {
        _codec = codec;
        _dispose = new CancellationTokenSource();

        _logger = options?.Logger;

        _reconnectPolicy = options?.ReconnectPolicy ?? new DefaultReconnectPolicy();
        _keepAliveInterval = options?.KeepAliveInterval ?? WebsocketClientOptions.DefaultKeepAliveInterval;
        _keepAliveTimeout = options?.KeepAliveTimeout ?? WebsocketClientOptions.DefaultKeepAliveTimeout;
        _maxMessageSize = options?.MaxMessageSize ?? WebsocketClientOptions.DefaultMaxMessageSize;

        _closeTimeout = options?.CloseTimeout ?? WebsocketClientOptions.DefaultCloseTimeout;
        if (_closeTimeout < TimeSpan.Zero && _closeTimeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(options), _closeTimeout,
                "CloseTimeout must be zero or more, or Timeout.InfiniteTimeSpan");

        if ((options?.MessageDispatch ?? MessageDispatchMode.Ordered) == MessageDispatchMode.Ordered)
            _receivedMessages = CreateReceiveQueue(options);

        if (options is null) return;
        _headers = options.Headers;
    }

    private Channel<TRec> CreateReceiveQueue(WebsocketClientOptions? options)
    {
        var capacity = options?.ReceiveQueueCapacity;
        if (capacity is null)
        {
            return Channel.CreateUnbounded<TRec>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });
        }

        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(options), capacity,
                "ReceiveQueueCapacity must be at least 1, or null for no limit");

        var fullMode = options!.ReceiveQueueFullMode switch
        {
            ReceiveQueueFullMode.Wait => BoundedChannelFullMode.Wait,
            ReceiveQueueFullMode.DropOldest => BoundedChannelFullMode.DropOldest,
            ReceiveQueueFullMode.DropIncoming => BoundedChannelFullMode.DropWrite,
            var unknown => throw new ArgumentOutOfRangeException(nameof(options), unknown,
                "Unknown ReceiveQueueFullMode")
        };

        return Channel.CreateBounded<TRec>(new BoundedChannelOptions(capacity.Value)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = fullMode
        }, _ => _logger?.LogWarning("Receive queue full, dropped a message"));
    }

    /// <summary>
    /// Queues a message for sending. Messages queued while disconnected are dropped when the
    /// connection is rebuilt. Throws <see cref="ChannelClosedException"/> once the client is closed,
    /// stopped or disposed.
    /// </summary>
    public ValueTask QueueMessage(TSend data)
    {
        // The channel is unbounded, so TryWrite only fails once CloseAsync completed it.
        if (_dispose.IsCancellationRequested || !_channel.Writer.TryWrite(data))
            return new ValueTask(Task.FromException(new ChannelClosedException()));

        return default;
    }

    public IAsyncUpdatable<WebsocketConnectionState> State => _state;

    private readonly AsyncUpdatableVariable<WebsocketConnectionState> _state =
        new(WebsocketConnectionState.NotStarted);

    private readonly object _stateLock = new();
    private bool _stateFinal;

    /// <summary>
    /// Moves to the given state, unless the client has already ended. The background loops wind
    /// down on their own after a close or dispose, and must not flip the state back to, say,
    /// <see cref="WebsocketConnectionState.WaitingForReconnect"/> on their way out.
    /// </summary>
    private void SetState(WebsocketConnectionState state)
    {
        lock (_stateLock)
        {
            if (_stateFinal) return;
            _state.Value = state;
        }
    }

    /// <summary>
    /// The client has ended, <see cref="WebsocketConnectionState.Disconnected"/> for good.
    /// </summary>
    private void SetFinalState()
    {
        lock (_stateLock)
        {
            if (_stateFinal) return;
            _stateFinal = true;
            _state.Value = WebsocketConnectionState.Disconnected;
        }
    }

    public IAsyncMinimalEventObservable<TRec> OnMessage => _onMessage;
    private readonly AsyncMinimalEvent<TRec> _onMessage = new();

    /// <summary>
    /// Raised every time a connection is established, including reconnects.
    /// </summary>
    public IAsyncMinimalEventObservable OnConnected => _onConnected;
    private readonly AsyncMinimalEvent _onConnected = new();

    /// <summary>
    /// Raised every time an established connection is lost.
    /// </summary>
    public IAsyncMinimalEventObservable OnDisconnected => _onDisconnected;
    private readonly AsyncMinimalEvent _onDisconnected = new();

    /// <summary>
    /// Raised when a connection attempt fails. Lets a consumer inspect the failure and decide it is
    /// terminal, for example by calling <see cref="CloseAsync"/> on a rejected handshake.
    /// </summary>
    public IAsyncMinimalEventObservable<Exception> OnConnectError => _onConnectError;
    private readonly AsyncMinimalEvent<Exception> _onConnectError = new();

    private async Task MessageLoop(Channel<TSend> channel, ClientWebSocket websocket,
        CancellationTokenSource connectionToken)
    {
        var token = connectionToken.Token;

        try
        {
            await foreach (var msg in channel.Reader.ReadAllAsync(token))
                await WebsocketMessageUtils.SendFullMessageAsync(msg, websocket, _codec, _maxMessageSize, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Error in message loop");

            // A dead send side means a dead connection. Without this the receive loop keeps
            // waiting and the client reports Connected while nothing can be sent.
            try
            {
#if NET7_0_OR_GREATER
                if (!token.IsCancellationRequested) await connectionToken.CancelAsync();
#else
                if (!token.IsCancellationRequested) connectionToken.Cancel();
#endif
            }
            catch (ObjectDisposedException)
            {
                // Connection already torn down
            }
        }
    }

    /// <summary>
    /// Start the websocket.
    /// </summary>
    /// <returns>False if it has been started before, or disposed</returns>
    public bool Start()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            _logger?.LogWarning("Start called after disposed, ignoring");
            return false;
        }

        if (Interlocked.Exchange(ref _isStarted, 1) == 1)
        {
            _logger?.LogWarning("Start called while already started, ignoring");
            return false;
        }

        if (_receivedMessages is not null) _dispatchLoop = Run(() => DispatchLoop(_receivedMessages));
        Run(ReconnectionLoop);

        return true;
    }

    /// <summary>
    /// The single consumer behind <see cref="MessageDispatchMode.Ordered"/>. Awaits every message's
    /// handlers before taking the next one, so messages are handled in arrival order.
    /// </summary>
    private async Task DispatchLoop(Channel<TRec> receivedMessages)
    {
        _inDispatchLoop.Value = true;

        try
        {
            await foreach (var message in receivedMessages.Reader.ReadAllAsync(_dispose.Token))
            {
                try
                {
                    await _onMessage.InvokeAsyncParallel(message);
                }
                catch (Exception e)
                {
                    // One failing handler must not stop delivery of everything after it.
                    _logger?.LogError(e, "Error in message handler");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client stopped or disposed
        }
    }

    /// <summary>
    /// Stops the client for good. Same as <see cref="CloseAsync"/>, which it now forwards to.
    /// </summary>
    [Obsolete("Use CloseAsync, which ends the client the same way but closes the connection cleanly. " +
              "StopAsync will be removed in 2.0.")]
    public Task StopAsync() => CloseAsync();

    private async Task ReconnectionLoop()
    {
        while (!_dispose.IsCancellationRequested && !IsCloseRequested)
        {
            try
            {
                var lifetime = WebsocketLifetime();
                _currentLifetime = lifetime;
                await lifetime;
            }
            catch (OperationCanceledException) when (_dispose.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "Error in websocket lifetime, reconnecting...");
            }

            if (_dispose.IsCancellationRequested || IsCloseRequested)
            {
                _logger?.LogInformation("Client closed or disposed, not reconnecting");
                break;
            }

            SetState(WebsocketConnectionState.WaitingForReconnect);

            _reconnectionContext.Attempt += 1;
            var waitTime = NextReconnectionDelay();
            _logger?.LogInformation("Waiting for {WaitTime} before reconnecting, attempt {Attempt}", waitTime,
                _reconnectionContext.Attempt);

            try
            {
                await Task.Delay(waitTime, _dispose.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetFinalState();
    }

    private static readonly IReconnectPolicy FallbackReconnectPolicy = new DefaultReconnectPolicy();

    // Task.Delay rejects anything above int.MaxValue milliseconds.
    private static readonly TimeSpan MaxReconnectionDelay = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>
    /// Asks the policy for the next delay. A misbehaving policy must not end the reconnect loop,
    /// which would leave the client stuck in <see cref="WebsocketConnectionState.WaitingForReconnect"/>
    /// for good, so a throw falls back to the default policy and the delay is clamped to what
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> accepts.
    /// </summary>
    private TimeSpan NextReconnectionDelay()
    {
        TimeSpan delay;
        try
        {
            delay = _reconnectPolicy.NextReconnectionDelay(_reconnectionContext);
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Reconnect policy threw, falling back to the default policy");
            delay = FallbackReconnectPolicy.NextReconnectionDelay(_reconnectionContext);
        }

        if (delay < TimeSpan.Zero) return TimeSpan.Zero;
        return delay > MaxReconnectionDelay ? MaxReconnectionDelay : delay;
    }

    private async Task WebsocketLifetime()
    {
        _inLifetime.Value = true;
        SetState(WebsocketConnectionState.Connecting);

        var connectionToken = new CancellationTokenSource();
        _currentConnectionToken = connectionToken;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token, connectionToken.Token);
        var connected = false;

        try
        {
            var cancellationToken = linked.Token;

            var channel = Channel.CreateUnbounded<TSend>();
            lock (_closeLock)
            {
                // CloseAsync already completed the previous channel. Hand out a completed one too,
                // so nothing queued after the close is accepted.
                if (_closeRequested) channel.Writer.TryComplete();
                _channel = channel;
            }

            ClientWebSocket currentClientWebSocket;
            _clientWebSocket = currentClientWebSocket = new ClientWebSocket();

            foreach (var pair in _headers)
            {
                currentClientWebSocket.Options.SetRequestHeader(pair.Key, pair.Value);
            }

            // Ping/pong. Without it a half open connection (wifi drop, NAT timeout) is never
            // noticed and the receive loop blocks forever while the client reports Connected.
            currentClientWebSocket.Options.KeepAliveInterval = _keepAliveInterval;
#if NET9_0_OR_GREATER
            currentClientWebSocket.Options.KeepAliveTimeout = _keepAliveTimeout;
#endif

            try
            {
                if (await ConnectWebsocket(currentClientWebSocket, cancellationToken))
                {
                    connected = true;

                    _messageLoop = MessageLoop(channel, currentClientWebSocket, linked);
                    ObserveFaults(_messageLoop);

                    _reconnectionContext.Attempt = 0;
                    SetState(WebsocketConnectionState.Connected);

                    await _onConnected.InvokeAsyncParallel();

                    await NewReceiveLoop(currentClientWebSocket, cancellationToken);
                }

                // The receive loop ended while the socket is still usable, for example because the
                // server sent its close frame. Answer it, so the handshake completes on both ends.
                try
                {
                    await CloseConnectionAsync(currentClientWebSocket, WebSocketCloseStatus.NormalClosure,
                        "Normal closure");
                }
                catch (Exception e)
                {
                    _logger?.LogDebug(e, "Error during close handshake");
                }
            }
            finally
            {
                currentClientWebSocket.Abort();
                currentClientWebSocket.Dispose();
            }
        }
        finally
        {
            try
            {
#if NET7_0_OR_GREATER
                if (!connectionToken.IsCancellationRequested) await connectionToken.CancelAsync();
#else
                if (!connectionToken.IsCancellationRequested) connectionToken.Cancel();
#endif
            }
            catch (ObjectDisposedException)
            {
                // Already gone
            }

            _currentConnectionToken = null;
            linked.Dispose();
            connectionToken.Dispose();

            if (connected) await _onDisconnected.InvokeAsyncParallel();
        }
    }

    private async Task<bool> ConnectWebsocket(ClientWebSocket webSocket, CancellationToken cancellationToken)
    {
        try
        {
            _logger?.LogDebug("Running connect hook");
            var connectHook = await _connectHook.Invoke();
            if (connectHook.IsT1)
            {
                _logger?.LogWarning("Websocket connection stopped, not connecting");
                return false;
            }

            var uri = connectHook.AsT0.Uri;
            _logger?.LogDebug("Connecting to websocket at {Uri}", uri);
            await webSocket.ConnectAsync(uri, cancellationToken);

            _logger?.LogInformation("Connected to websocket");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped or disposed mid connect. Not a connection failure, so no error event.
            _logger?.LogDebug("Connect cancelled");
            return false;
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Error while connecting to websocket");

            try
            {
                await _onConnectError.InvokeAsyncParallel(e);
            }
            catch (Exception hookException)
            {
                _logger?.LogError(hookException, "Error while raising connect error event");
            }

            return false;
        }

        return true;
    }

    private async Task NewReceiveLoop(ClientWebSocket webSocket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (webSocket.State is WebSocketState.CloseReceived or WebSocketState.Closed)
                {
                    // The server closed, we will close the connection after this
                    return;
                }

                // CloseSent keeps receiving: after our close frame the server may still send a few
                // messages before its own close frame, which is what ends the handshake.
                if (webSocket.State is not (WebSocketState.Open or WebSocketState.CloseSent))
                {
                    _logger?.LogWarning("WebSocket is not open [{State}], aborting", webSocket.State);
                    webSocket.Abort();
                    return;
                }

                if (!await HandleReceive(webSocket, cancellationToken))
                {
                    // HandleReceive returned false, we will close the connection after this
                    _logger?.LogDebug("HandleReceive returned false, closing connection");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                // When we dont receive a close message from the client, we will get this exception
                webSocket.Abort();
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Exception while processing websocket request");
                webSocket.Abort();
                return;
            }
        }
    }

    private async Task<bool> HandleReceive(ClientWebSocket webSocket, CancellationToken cancellationToken)
    {
        var message =
            await WebsocketMessageUtils.ReceiveFullMessageAsync(webSocket, _codec, _maxMessageSize, cancellationToken);

        var continueLoop = await message.Match(async request =>
            {
                if (request is null)
                {
                    _logger?.LogWarning("Received null data from client");
                    await CloseConnectionAsync(webSocket, WebSocketCloseStatus.InvalidPayloadData, "Null message received");
                    return false;
                }


                if (_receivedMessages is not null)
                {
                    // Only fails when bounded in Wait mode and full. Unbounded, or in a drop mode,
                    // this never blocks the receive side.
                    if (!_receivedMessages.Writer.TryWrite(request))
                    {
                        try
                        {
                            await _receivedMessages.Writer.WriteAsync(request, cancellationToken);
                        }
                        catch (ChannelClosedException)
                        {
                            // Disposed while waiting for room, nobody is handling messages anymore.
                            return false;
                        }
                    }
                }
                else
                {
#pragma warning disable CS4014
                    Run(async () =>
                    {
                        // Detached from the lifetime, so CloseAsync from a handler can still wait
                        // for the close handshake.
                        _inLifetime.Value = false;
                        await _onMessage.InvokeAsyncParallel(request);
                    });
#pragma warning restore CS4014
                }

                return true;
            },
            async failed =>
            {
                _logger?.LogWarning(failed.Exception, "Deserialization failed for websocket message");
                await CloseConnectionAsync(webSocket, WebSocketCloseStatus.InvalidPayloadData, "Invalid message received");
                return false;
            }, closure =>
            {
                _logger?.LogTrace("Client sent closure");
                return Task.FromResult(false);
            });

        return continueLoop;
    }

    private bool IsCloseRequested
    {
        get
        {
            lock (_closeLock) return _closeRequested;
        }
    }


    /// <summary>
    /// Ends the client gracefully and for good. In order:
    /// <list type="number">
    /// <item>sends every queued message, later ones are refused and the client stops reconnecting,</item>
    /// <item>runs the close handshake, still receiving until the server answers the close frame,</item>
    /// <item>lets the message handlers finish every message received up to then,</item>
    /// <item>disposes the client.</item>
    /// </list>
    /// Steps 2 and 3 wait up to <see cref="WebsocketClientOptions.CloseTimeout"/> each, 5 seconds by
    /// default. Cancelling stops waiting and closes right away.
    /// When not connected there is nothing to wait for and the client just stops, which is what to
    /// call from <see cref="OnConnectError"/> when reconnecting is pointless. Safe to call from
    /// inside the client's own event handlers. Calling it again returns the close in progress.
    /// </summary>
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) == 1) return Task.CompletedTask;

        lock (_closeLock)
        {
            if (_closeTask is not null) return _closeTask;

            _closeRequested = true;
            // Completing the writer lets the send loop drain the queue and then end on its own.
            _channel.Writer.TryComplete();

            return _closeTask = CloseCoreAsync(cancellationToken);
        }
    }

    private async Task CloseCoreAsync(CancellationToken cancellationToken)
    {
        // Leave the lock in CloseAsync before doing any real work.
        await Task.Yield();

        // 1. Queued messages
        var messageLoop = _messageLoop;
        if (messageLoop is not null) await WaitQuietly(messageLoop, cancellationToken);

        // 2. Close handshake
        var webSocket = _clientWebSocket;
        var lifetime = _currentLifetime;
        if (webSocket is { State: WebSocketState.Open or WebSocketState.CloseReceived } &&
            !cancellationToken.IsCancellationRequested)
        {
            using var timeout = new CancellationTokenSource(_closeTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            try
            {
                // Not CloseConnectionAsync: that also cuts the connection, and the receive loop has
                // to stay alive until the server's answer arrives.
                await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Normal closure", linked.Token);

                // The receive loop ends the connection once the server's close frame arrives.
                // Called from inside the lifetime, waiting for it would wait for ourselves.
                if (lifetime is not null && !_inLifetime.Value) await WaitQuietly(lifetime, linked.Token);
            }
            catch (Exception e)
            {
                _logger?.LogDebug(e, "Close handshake did not complete, closing anyway");
            }
        }

        // 3. Received messages still waiting for their handlers. Nothing more comes in now.
        _receivedMessages?.Writer.TryComplete();
        var dispatchLoop = _dispatchLoop;
        if (dispatchLoop is not null && !_inDispatchLoop.Value && !cancellationToken.IsCancellationRequested)
        {
            using var timeout = new CancellationTokenSource(_closeTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await WaitQuietly(dispatchLoop, linked.Token);
        }

        // 4.
        await DisposeAsync();
    }

    /// <summary>
    /// Waits for the task, giving up when the token fires. Faults are not rethrown, they are
    /// logged where the task runs.
    /// </summary>
    private static async Task WaitQuietly(Task task, CancellationToken cancellationToken)
    {
        try
        {
#if NET6_0_OR_GREATER
            await task.WaitAsync(cancellationToken);
#else
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.WhenAny(task, cancelled.Task);
            }
#endif
        }
        catch (Exception)
        {
            // Cancelled, or the task itself failed. Either way there is nothing left to wait for.
        }
    }

    /// <summary>
    /// Ends the client right away: sends a close frame without waiting for the answer, drops the
    /// connection and whatever is still queued or waiting for a handler. Use <see cref="CloseAsync"/>
    /// to end it gracefully instead.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _receivedMessages?.Writer.TryComplete();

        var webSocket = _clientWebSocket;
        if (webSocket is not null)
        {
            try
            {
                await CloseConnectionAsync(webSocket, WebSocketCloseStatus.NormalClosure, "Normal closure");
            }
            catch (Exception e)
            {
                _logger?.LogDebug(e, "Could not send close frame during dispose");
            }

            webSocket.Abort();
        }

#if NET7_0_OR_GREATER
        await _dispose.CancelAsync();
#else
        _dispose.Cancel();
#endif

        // _dispose is deliberately not disposed. The background loops may still read its token
        // after this point, which throws once it is disposed, and without a timer it holds nothing
        // that needs releasing.
        SetFinalState();
    }

    /// <summary>
    /// Ends the current connection: sends a close frame with the given status, if the socket can
    /// still send one, then cuts the connection. The client itself carries on and reconnects,
    /// unless it is being closed or disposed. The one place a connection gets closed.
    /// </summary>
    private async Task CloseConnectionAsync(ClientWebSocket webSocket, WebSocketCloseStatus closeStatus,
        string? statusDescription)
    {
        // The close frame has to go out before the connection token is cancelled. Cancelling it
        // cancels the pending ReceiveAsync, and ClientWebSocket aborts the whole socket when a
        // receive is cancelled, so afterwards there is nothing left to send the close frame on.
        try
        {
            if (webSocket is { State: WebSocketState.CloseReceived or WebSocketState.Open })
            {
                using var timeout = new CancellationTokenSource(_closeTimeout);
                await webSocket.CloseOutputAsync(closeStatus, statusDescription, timeout.Token);
            }
        }
        finally
        {
            try
            {
                var currentConnectionToken = _currentConnectionToken;
#if NET7_0_OR_GREATER
                if (currentConnectionToken is not null) await currentConnectionToken.CancelAsync();
#else
                currentConnectionToken?.Cancel();
#endif
            }
            catch (ObjectDisposedException)
            {
                // Connection already torn down
            }
        }
    }

    /// <summary>
    /// Runs the function on the thread pool, logging it if it faults.
    /// </summary>
    private Task Run(Func<Task> function, [CallerFilePath] string file = "",
        [CallerMemberName] string member = "", [CallerLineNumber] int line = -1)
    {
        var task = Task.Run(function);
        ObserveFaults(task, file, member, line);
        return task;
    }

    /// <summary>
    /// Logs the task's exception if it faults, so a fire and forget task does not fail silently.
    /// </summary>
    private void ObserveFaults(Task task, [CallerFilePath] string file = "",
        [CallerMemberName] string member = "", [CallerLineNumber] int line = -1)
    {
        task.ContinueWith(t =>
            {
                var index = file.LastIndexOf('\\');
                if (index == -1) index = file.LastIndexOf('/');
                _logger?.LogError(t.Exception,
                    "Error during task execution. {File}::{Member}:{Line}",
                    file.Substring(index + 1), member, line);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
