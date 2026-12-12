using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace LucHeart.WebsocketLibrary.Tests;

public class CloseAsyncTests
{
    /// <summary>
    /// Queues a burst of messages and closes right after. The server has to receive every one of
    /// them before the connection goes away.
    /// </summary>
    [Test]
    public async Task CloseAsync_SendsEveryQueuedMessageFirst()
    {
        const int count = 500;
        var port = FreePort();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var received = 0;
        WebSocketCloseStatus? closeStatus = null;
        var accept = listener.GetContextAsync();
        var server = Task.Run(async () =>
        {
            var context = await accept;
            var webSocket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    var result = await webSocket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeStatus = result.CloseStatus;
                        return;
                    }

                    if (result.EndOfMessage) received++;
                }
            }
            catch (WebSocketException)
            {
                // No close frame arrived, the client just dropped the connection. Asserted below.
            }
        });

        var client = new JsonWebsocketClient<int, int>(new Uri($"ws://localhost:{port}/"));
        client.Start();

        var connectTimeout = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (client.State.Value != WebsocketConnectionState.Connected && DateTime.UtcNow < connectTimeout)
            await Task.Delay(10);

        for (var i = 0; i < count; i++) await client.QueueMessage(i);
        await client.CloseAsync();

        await server.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received).IsEqualTo(count);
        // A graceful close has to end with a close frame, not a dropped connection.
        await Assert.That(closeStatus).IsEqualTo(WebSocketCloseStatus.NormalClosure);
    }

    /// <summary>
    /// Asks the OS for a port nothing is listening on right now.
    /// </summary>
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
