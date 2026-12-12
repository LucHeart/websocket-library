using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace LucHeart.WebsocketLibrary.Tests;

public class MessageDispatchTests
{
    private const int Count = 200;

    /// <summary>
    /// Early messages get the slowest handlers. Dispatched one task per message they would finish
    /// last, the ordered mode has to hand them out in arrival order regardless.
    /// </summary>
    [Test]
    public async Task Ordered_HandlesMessagesInArrivalOrder()
    {
        var handled = new ConcurrentQueue<int>();

        await RunAgainstServer(MessageDispatchMode.Ordered, async message =>
        {
            if (message < 5) await Task.Delay(50 - message * 10);
            handled.Enqueue(message);
        }, () => handled.Count >= Count);

        await Assert.That(handled.ToArray()).IsEquivalentTo(Enumerable.Range(0, Count),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parallel_StillDeliversEveryMessage()
    {
        var handled = new ConcurrentQueue<int>();

        await RunAgainstServer(MessageDispatchMode.Parallel, message =>
        {
            handled.Enqueue(message);
            return Task.CompletedTask;
        }, () => handled.Count >= Count);

        await Assert.That(handled.OrderBy(x => x).ToArray()).IsEquivalentTo(Enumerable.Range(0, Count),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Ordered_HandlerThrowing_DoesNotStopDelivery()
    {
        var handled = new ConcurrentQueue<int>();

        await RunAgainstServer(MessageDispatchMode.Ordered, message =>
        {
            handled.Enqueue(message);
            if (message == 0) throw new InvalidOperationException("handler failure");
            return Task.CompletedTask;
        }, () => handled.Count >= Count);

        await Assert.That(handled.Count).IsEqualTo(Count);
    }

    /// <summary>
    /// The handler is held on the first message while the server sends the rest, so the bounded
    /// queue overflows. What survives depends on the full mode.
    /// </summary>
    [Test]
    [Arguments(ReceiveQueueFullMode.Wait, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
    [Arguments(ReceiveQueueFullMode.DropOldest, new[] { 0, 8, 9 })]
    [Arguments(ReceiveQueueFullMode.DropIncoming, new[] { 0, 1, 2 })]
    public async Task BoundedQueue_FollowsFullMode(ReceiveQueueFullMode fullMode, int[] expected)
    {
        const int count = 10;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new ConcurrentQueue<int>();

        await RunAgainstServer(MessageDispatchMode.Ordered, async message =>
            {
                await gate.Task;
                handled.Enqueue(message);
            }, () => false, count, async serverSentAll =>
            {
                // In Wait mode the client stops reading once the queue is full, so the server's
                // sends back up in the TCP buffers. Small messages, so they still all go out.
                await serverSentAll.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(300); // let the client read whatever it is going to read
                gate.SetResult();

                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (handled.Count < expected.Length && DateTime.UtcNow < deadline) await Task.Delay(10);
                await Task.Delay(100); // anything beyond the expected would show up now
            },
            new WebsocketClientOptions { ReceiveQueueCapacity = 2, ReceiveQueueFullMode = fullMode });

        await Assert.That(handled.ToArray()).IsEquivalentTo(expected,
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>
    /// Serves <see cref="Count"/> JSON ints 0..n, then waits until <paramref name="done"/> holds.
    /// </summary>
    private static Task RunAgainstServer(MessageDispatchMode mode, Func<int, Task> handler, Func<bool> done) =>
        RunAgainstServer(mode, handler, done, Count, null, null);

    private static async Task RunAgainstServer(MessageDispatchMode mode, Func<int, Task> handler, Func<bool> done,
        int count, Func<Task, Task>? drive, WebsocketClientOptions? options)
    {
        var sentAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = FreePort();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var serverDone = new TaskCompletionSource();
        var server = Task.Run(async () =>
        {
            var webSocket = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            for (var i = 0; i < count; i++)
            {
                await webSocket.SendAsync(Encoding.UTF8.GetBytes(i.ToString()), WebSocketMessageType.Text, true,
                    CancellationToken.None);

                // With a driver the test holds its handler on the first message, give the dispatch
                // loop time to pick it up before the rest arrives.
                if (i == 0 && drive is not null) await Task.Delay(200);
            }

            sentAll.TrySetResult();

            // Keep the connection up until the client is done with it.
            await serverDone.Task;
        });

        options ??= new WebsocketClientOptions();
        options.MessageDispatch = mode;
        var client = new JsonWebsocketClient<int, int>(new Uri($"ws://localhost:{port}/"), options);
        await client.OnMessage.SubscribeAsync(handler);

        try
        {
            client.Start();

            if (drive is not null)
            {
                await drive(sentAll.Task);
            }
            else
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (!done() && DateTime.UtcNow < deadline) await Task.Delay(10);
            }
        }
        finally
        {
            await client.DisposeAsync();
            serverDone.TrySetResult();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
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
