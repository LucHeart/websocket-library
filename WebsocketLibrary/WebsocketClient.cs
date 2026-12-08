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

    private Channel<TSend> _channel = Channel.CreateUnbounded<TSend>();

    private Task? _messageLoop;

    private bool _disposed;
    private bool _isStarted;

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

        if (options is null) return;
        _headers = options.Headers;
    }

    /// <summary>
    /// Queues a message for sending. Messages queued while disconnected are dropped when the
    /// connection is rebuilt.
    /// </summary>
    public ValueTask QueueMessage(TSend data) =>
        _channel.Writer.WriteAsync(data, _dispose.Token);

    public IAsyncUpdatable<WebsocketConnectionState> State => _state;

    private readonly AsyncUpdatableVariable<WebsocketConnectionState> _state =
        new(WebsocketConnectionState.NotStarted);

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
    /// terminal, for example by calling <see cref="StopAsync"/> on a rejected handshake.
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
        if (_disposed)
        {
            _logger?.LogWarning("StartAsync called after disposed, ignoring");
            return false;
        }

#if NET7_0_OR_GREATER
        if (Interlocked.CompareExchange(ref _isStarted, true, false))
        {
            _logger?.LogWarning("StartAsync called while already started, ignoring");
            return false;
        }
#else
        if(_isStarted)
        {
            _logger?.LogWarning("StartAsync called while already started, ignoring");
            return false;
        }

        _isStarted = true;
#endif


        Run(ReconnectionLoop);

        return true;
    }

    /// <summary>
    /// Stops the client for good. Use this when reconnecting would be pointless, for example when
    /// the credentials were rejected. The client cannot be started again afterwards.
    /// </summary>
    public async Task StopAsync()
    {
        if (_dispose.IsCancellationRequested) return;

        _logger?.LogInformation("Stopping websocket client");

        try
        {
#if NET7_0_OR_GREATER
            await _dispose.CancelAsync();
#else
            _dispose.Cancel();
            await Task.CompletedTask;
#endif
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _state.Value = WebsocketConnectionState.Disconnected;
    }

    private async Task ReconnectionLoop()
    {
        while (!_dispose.IsCancellationRequested)
        {
            try
            {
                await WebsocketLifetime();
            }
            catch (OperationCanceledException) when (_dispose.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "Error in websocket lifetime, reconnecting...");
            }

            if (_dispose.IsCancellationRequested)
            {
                _logger?.LogWarning("Dispose requested, not reconnecting");
                break;
            }

            _state.Value = WebsocketConnectionState.WaitingForReconnect;

            _reconnectionContext.Attempt += 1;
            var waitTime = _reconnectPolicy.NextReconnectionDelay(_reconnectionContext);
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

        _state.Value = WebsocketConnectionState.Disconnected;
    }

    private async Task WebsocketLifetime()
    {
        _state.Value = WebsocketConnectionState.Connecting;

        var connectionToken = new CancellationTokenSource();
        _currentConnectionToken = connectionToken;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token, connectionToken.Token);
        var connected = false;

        try
        {
            var cancellationToken = linked.Token;

            _channel = Channel.CreateUnbounded<TSend>();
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

                    _messageLoop = MessageLoop(_channel, currentClientWebSocket, linked);
#pragma warning disable CS4014
                    Run(_messageLoop, cancellationToken);
#pragma warning restore CS4014

                    _reconnectionContext.Attempt = 0;
                    _state.Value = WebsocketConnectionState.Connected;

                    await _onConnected.InvokeAsyncParallel();

                    await NewReceiveLoop(currentClientWebSocket, cancellationToken);
                }

                // Only send close if the socket is still open, this allows us to close the websocket from inside the logic
                // We send close if the client sent a close message though
                if (currentClientWebSocket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
                {
                    try
                    {
                        await currentClientWebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,
                            "Normal closure", _dispose.Token);
                    }
                    catch (TaskCanceledException) when (_dispose.IsCancellationRequested)
                    {
                        // Ignore, this happens when the websocket is disposed
                    }
                    catch (Exception e)
                    {
                        _logger?.LogDebug(e, "Error during close handshake");
                    }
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
                if (webSocket.State is WebSocketState.CloseReceived or WebSocketState.CloseSent
                    or WebSocketState.Closed)
                {
                    // Client or we sent close message or both, we will close the connection after this
                    return;
                }

                if (webSocket.State != WebSocketState.Open)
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
                    await ForceClose(webSocket, WebSocketCloseStatus.InvalidPayloadData, "Null message received");
                    return false;
                }


#pragma warning disable CS4014
                Run(async () => await _onMessage.InvokeAsyncParallel(request));
#pragma warning restore CS4014

                return true;
            },
            async failed =>
            {
                _logger?.LogWarning(failed.Exception, "Deserialization failed for websocket message");
                await ForceClose(webSocket, WebSocketCloseStatus.InvalidPayloadData, "Invalid message received");
                return false;
            }, closure =>
            {
                _logger?.LogTrace("Client sent closure");
                return Task.FromResult(false);
            });

        return continueLoop;
    }

    /// <summary>
    /// Sends every queued message, then closes the connection and stops the client for good, like
    /// <see cref="DisposeAsync"/>. Messages queued after this call are refused. Cancelling stops
    /// waiting on the queue and closes right away.
    /// </summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        // Completing the writer lets the send loop drain the queue and then end on its own.
        _channel.Writer.TryComplete();

        var messageLoop = _messageLoop;
        if (messageLoop is not null)
        {
            try
            {
#if NET6_0_OR_GREATER
                await messageLoop.WaitAsync(cancellationToken);
#else
                await Task.WhenAny(messageLoop, Task.Delay(Timeout.Infinite, cancellationToken));
#endif
            }
            catch (OperationCanceledException)
            {
                // Gave up waiting on the queue, close anyway.
            }
        }

        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_clientWebSocket is not null)
        {
            try
            {
                await ForceClose(_clientWebSocket, WebSocketCloseStatus.NormalClosure, "Normal close");
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "Error closing during dispose");
            }

            _clientWebSocket.Abort();
        }

        try
        {
#if NET7_0_OR_GREATER
            await _dispose.CancelAsync();
#else
            _dispose.Cancel();
#endif
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _state.Value = WebsocketConnectionState.Disconnected;
        _dispose.Dispose();
    }

    private async Task ForceClose(ClientWebSocket webSocket, WebSocketCloseStatus closeStatus,
        string? statusDescription)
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

        if (webSocket is { State: WebSocketState.CloseReceived or WebSocketState.Open })
        {
            await webSocket.CloseOutputAsync(closeStatus, statusDescription, _dispose.Token);
        }
    }

    private Task Run(Func<Task?> function, CancellationToken cancellationToken = default,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "", [CallerLineNumber] int line = -1)
    {
        var task = Task.Run(function, cancellationToken);
        task.ContinueWith(
            t =>
            {
                if (!t.IsFaulted) return;
                var index = file.LastIndexOf('\\');
                if (index == -1) index = file.LastIndexOf('/');
                _logger?.LogError(t.Exception,
                    "Error during task execution. {File}::{Member}:{Line} - Stack: {Stack}",
                    file.Substring(index + 1, file.Length - index - 1), member, line, t.Exception?.StackTrace);
            }, TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }

    private Task Run(Task? function, CancellationToken cancellationToken = default, [CallerFilePath] string file = "",
        [CallerMemberName] string member = "", [CallerLineNumber] int line = -1)
    {
        var task = Task.Run(() => function, cancellationToken);
        task.ContinueWith(
            t =>
            {
                if (!t.IsFaulted) return;
                var index = file.LastIndexOf('\\');
                if (index == -1) index = file.LastIndexOf('/');
                _logger?.LogError(t.Exception,
                    "Error during task execution. {File}::{Member}:{Line} - Stack: {Stack}",
                    file.Substring(index + 1, file.Length - index - 1), member, line, t.Exception?.StackTrace);
            }, TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }
}
