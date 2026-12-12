using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace LucHeart.WebsocketLibrary.Tests;

public class ClientLifecycleTests
{
    /// <summary>
    /// Full close handshake: after the client's close frame the server still gets to send a last
    /// message and then its own close frame. The client has to keep receiving until then instead of
    /// dropping the connection.
    /// </summary>
    [Test]
    public async Task CloseAsync_CompletesTheHandshake()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        WebSocketCloseStatus? clientCloseStatus = null;
        Exception? serverError = null;
        var server = Task.Run(async () =>
        {
            var webSocket = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    var result = await webSocket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType != WebSocketMessageType.Close) continue;

                    clientCloseStatus = result.CloseStatus;
                    // Messages the server still had in flight, then the close answer. The gap makes
                    // sure the second one only arrives if the client keeps receiving after its
                    // own close frame, rather than sitting in an already pending receive.
                    await webSocket.SendAsync(Encoding.UTF8.GetBytes("42"), WebSocketMessageType.Text, true,
                        CancellationToken.None);
                    await Task.Delay(100);
                    await webSocket.SendAsync(Encoding.UTF8.GetBytes("43"), WebSocketMessageType.Text, true,
                        CancellationToken.None);
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye",
                        CancellationToken.None);
                    return;
                }
            }
            catch (Exception e)
            {
                serverError = e;
            }
        });

        var received = new ConcurrentQueue<int>();
        var client = new JsonWebsocketClient<int, int>(new Uri($"ws://localhost:{port}/"));
        await client.OnMessage.SubscribeAsync(message =>
        {
            received.Enqueue(message);
            return Task.CompletedTask;
        });
        client.Start();
        await WaitFor(() => client.State.Value == WebsocketConnectionState.Connected);

        await client.CloseAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitFor(() => received.Count >= 2, TimeSpan.FromSeconds(2));

        await Assert.That(serverError).IsNull();
        await Assert.That(clientCloseStatus).IsEqualTo(WebSocketCloseStatus.NormalClosure);
        await Assert.That(received.ToArray()).IsEquivalentTo(new[] { 42, 43 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task QueueMessage_AfterCloseAsync_IsRefused()
    {
        var client = new JsonWebsocketClient<int, int>(new Uri("ws://localhost:1/"));
        await client.CloseAsync();

        await Assert.ThrowsAsync<ChannelClosedException>(async () => await client.QueueMessage(1));
    }

    /// <summary>
    /// The server accepts the TCP connection but never answers the websocket handshake, so the
    /// client is stuck in ConnectAsync when it gets disposed. That is a shutdown, not a connect
    /// failure, and must not be reported as one.
    /// </summary>
    [Test]
    public async Task DisposeDuringConnect_DoesNotRaiseConnectError()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;

        try
        {
            var accepted = tcp.AcceptTcpClientAsync();

            var connectErrors = 0;
            var client = new JsonWebsocketClient<int, int>(new Uri($"ws://127.0.0.1:{port}/"));
            await client.OnConnectError.SubscribeAsync(_ =>
            {
                Interlocked.Increment(ref connectErrors);
                return Task.CompletedTask;
            });
            client.Start();

            using var hanging = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100); // let ConnectAsync settle into waiting for the handshake

            await client.DisposeAsync();
            await Task.Delay(300);

            await Assert.That(Volatile.Read(ref connectErrors)).IsEqualTo(0);
        }
        finally
        {
            tcp.Stop();
        }
    }

    [Test]
    public async Task ConcurrentDispose_IsSafe()
    {
        var client = new JsonWebsocketClient<int, int>(new Uri("ws://localhost:1/"));
        client.Start();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await client.DisposeAsync())));

        // The reconnect loop winds down on its own, it must end Disconnected rather than die on a
        // disposed token and stay stuck in WaitingForReconnect.
        await WaitFor(() => client.State.Value == WebsocketConnectionState.Disconnected, TimeSpan.FromSeconds(2));
        await Assert.That(client.State.Value).IsEqualTo(WebsocketConnectionState.Disconnected);
    }

    /// <summary>
    /// Messages already received but still waiting for a slow handler have to be handled before
    /// CloseAsync returns, not dropped by the dispose at its end.
    /// </summary>
    [Test]
    public async Task CloseAsync_LetsSlowHandlersFinish()
    {
        const int count = 5;
        using var server = new EchoCloseServer(count);

        var handled = new ConcurrentQueue<int>();
        var client = new JsonWebsocketClient<int, int>(server.Uri);
        await client.OnMessage.SubscribeAsync(async message =>
        {
            await Task.Delay(200);
            handled.Enqueue(message);
        });
        client.Start();

        // All sent, and the client through its connect. The server can finish sending before the
        // client has finished connecting, and closing mid connect just stops without receiving.
        // Messages the client has not read yet are fine, the handshake keeps receiving until the
        // server's close frame.
        await WaitFor(() => server.SentAll && client.State.Value == WebsocketConnectionState.Connected);
        await client.CloseAsync();

        await Assert.That(handled.ToArray()).IsEquivalentTo(Enumerable.Range(0, count),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>
    /// "Server said X, so close" from inside a handler. CloseAsync waits for the handlers to finish,
    /// which includes the one calling it, so without care it waits for itself until the timeout.
    /// </summary>
    [Test]
    [Arguments(MessageDispatchMode.Ordered)]
    [Arguments(MessageDispatchMode.Parallel)]
    public async Task CloseAsync_FromInsideAHandler_DoesNotWaitForItself(MessageDispatchMode mode)
    {
        using var server = new EchoCloseServer(1);

        var client = new JsonWebsocketClient<int, int>(server.Uri,
            new WebsocketClientOptions { MessageDispatch = mode });
        var closed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        await client.OnMessage.SubscribeAsync(async _ =>
        {
            var started = DateTime.UtcNow;
            await client.CloseAsync();
            closed.TrySetResult(DateTime.UtcNow - started);
        });
        client.Start();

        var took = await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await server.Done.WaitAsync(TimeSpan.FromSeconds(5));

        // The timeout is 5 seconds per step, a clean close on localhost takes milliseconds.
        await Assert.That(took).IsLessThan(TimeSpan.FromSeconds(2));
        await Assert.That(server.ClientCloseStatus).IsEqualTo(WebSocketCloseStatus.NormalClosure);
    }

    [Test]
    public async Task StopAsync_ClosesCleanly()
    {
        using var server = new EchoCloseServer(0);

        var client = new JsonWebsocketClient<int, int>(server.Uri);
        client.Start();
        await WaitFor(() => client.State.Value == WebsocketConnectionState.Connected);

#pragma warning disable CS0618 // Deprecated, but has to keep working until 2.0.
        await client.StopAsync();
#pragma warning restore CS0618

        await server.Done.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(server.ClientCloseStatus).IsEqualTo(WebSocketCloseStatus.NormalClosure);
        await Assert.That(client.State.Value).IsEqualTo(WebsocketConnectionState.Disconnected);
    }

    /// <summary>
    /// The reconnect loop winds down on its own after a dispose. It used to be able to flip the
    /// state back to WaitingForReconnect or Connecting on its way out, after Disconnected had
    /// already been set. The window is a few instructions wide, so this spins the loop as fast as
    /// it goes and disposes many times over.
    /// </summary>
    [Test]
    public async Task State_StaysDisconnectedAfterDispose()
    {
        for (var round = 0; round < 300; round++)
        {
            // Fails every attempt instantly and retries without delay, so the loop is always mid
            // transition when the dispose lands.
            var client = new JsonWebsocketClient<int, int>(
                () => Task.FromResult<OneOf.OneOf<WebsocketConnectOptions, OneOf.Types.Error>>(new OneOf.Types.Error()),
                new WebsocketClientOptions { ReconnectPolicy = new FixedDelayPolicy(TimeSpan.Zero) });
            var seen = new ConcurrentQueue<WebsocketConnectionState>();
            await client.State.Updated.SubscribeAsync(state =>
            {
                seen.Enqueue(state);
                return Task.CompletedTask;
            });

            client.Start();
            await Task.Yield();
            await client.DisposeAsync();

            // Notifications are delivered in order on the thread pool, give the last ones a moment.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            while (seen.LastOrDefault() != WebsocketConnectionState.Disconnected && DateTime.UtcNow < deadline)
                await Task.Delay(1);
            await Task.Delay(5);

            var states = seen.ToArray();
            await Assert.That(client.State.Value).IsEqualTo(WebsocketConnectionState.Disconnected);
            // Disconnected exactly once, as the very last state. A flicker shows up as
            // Disconnected, WaitingForReconnect, Disconnected.
            await Assert.That(states.Count(s => s == WebsocketConnectionState.Disconnected)).IsEqualTo(1);
            await Assert.That(states.Last()).IsEqualTo(WebsocketConnectionState.Disconnected);
        }
    }

    /// <summary>
    /// A server that never answers the close frame. CloseAsync waits for the configured timeout,
    /// not the 5 second default.
    /// </summary>
    [Test]
    public async Task CloseAsync_HonoursCloseTimeout()
    {
        // Not HttpListener: its websocket answers the close frame on its own on Linux, so it
        // cannot play a server that never does.
        using var server = new SilentServer();

        var client = new JsonWebsocketClient<int, int>(server.Uri,
            new WebsocketClientOptions { CloseTimeout = TimeSpan.FromMilliseconds(300) });
        client.Start();
        await WaitFor(() => client.State.Value == WebsocketConnectionState.Connected);

        var started = DateTime.UtcNow;
        await client.CloseAsync();
        var took = DateTime.UtcNow - started;

        await Assert.That(took).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        await Assert.That(took).IsLessThan(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Options_RejectInvalidValues()
    {
        var uri = new Uri("ws://localhost:1/");

        await Assert.That(() => new JsonWebsocketClient<int, int>(uri,
                new WebsocketClientOptions { CloseTimeout = TimeSpan.FromSeconds(-2) }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new JsonWebsocketClient<int, int>(uri,
                new WebsocketClientOptions { ReceiveQueueCapacity = 0 }))
            .Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Bare TCP server that performs the websocket upgrade by hand, then only ever reads. It never
    /// sends a single frame, so a close frame from the client is never answered, on any platform.
    /// </summary>
    private sealed class SilentServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        // Held in a field so nothing about the connection is left for the GC to reclaim while the
        // test runs, which would close it behind the test's back.
        private TcpClient? _connection;

        public SilentServer()
        {
            _listener.Start();
            Uri = new Uri($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _ = Task.Run(ServeAsync);
        }

        public Uri Uri { get; }

        private async Task ServeAsync()
        {
            try
            {
                _connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = _connection.GetStream();

                // Read the upgrade request up to the blank line ending its headers.
                var request = new StringBuilder();
                var buffer = new byte[1024];
                while (!request.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0) return;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var key = request.ToString().Split("\r\n")
                    .First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    .Split(':', 2)[1].Trim();
                var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
                    Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);

                // Swallow whatever the client sends, the close frame included, and never answer.
                while (await stream.ReadAsync(buffer, _stop.Token) > 0)
                {
                }
            }
            catch (Exception)
            {
                // Stopped, or the client dropped the connection. Either way the test is over.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _connection?.Dispose();
            _listener.Stop();
        }
    }

    private sealed class FixedDelayPolicy(TimeSpan delay) : LucHeart.WebsocketLibrary.Reconnection.IReconnectPolicy
    {
        public TimeSpan NextReconnectionDelay(LucHeart.WebsocketLibrary.Reconnection.ReconnectionContext context) =>
            delay;
    }

    /// <summary>
    /// Sends the JSON ints 0..count, then waits for the client's close frame and answers it.
    /// </summary>
    private sealed class EchoCloseServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private volatile bool _sentAll;

        public EchoCloseServer(int count)
        {
            var port = FreePort();
            Uri = new Uri($"ws://localhost:{port}/");
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();

            Done = Task.Run(async () =>
            {
                var webSocket = (await (await _listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
                for (var i = 0; i < count; i++)
                    await webSocket.SendAsync(Encoding.UTF8.GetBytes(i.ToString()), WebSocketMessageType.Text,
                        true, CancellationToken.None);
                _sentAll = true;

                var buffer = new byte[4096];
                while (true)
                {
                    var result = await webSocket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType != WebSocketMessageType.Close) continue;

                    ClientCloseStatus = result.CloseStatus;
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye",
                        CancellationToken.None);
                    return;
                }
            });
        }

        public Uri Uri { get; }
        public Task Done { get; }
        public bool SentAll => _sentAll;
        public WebSocketCloseStatus? ClientCloseStatus { get; private set; }

        public void Dispose() => _listener.Close();
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
