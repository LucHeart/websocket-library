using LucHeart.WebsocketLibrary.Reconnection;
using OneOf;
using OneOf.Types;

namespace LucHeart.WebsocketLibrary.Tests;

/// <summary>
/// A misbehaving reconnect policy used to fault the reconnect loop, leaving the client stuck in
/// WaitingForReconnect without ever trying again.
/// </summary>
public class ReconnectionLoopTests
{
    [Test]
    public async Task NegativeDelay_KeepsReconnecting()
    {
        var attempts = await CountConnectAttempts(new DelegatePolicy(_ => TimeSpan.FromSeconds(-5)),
            target: 3, timeout: TimeSpan.FromSeconds(5));

        await Assert.That(attempts).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task ThrowingPolicy_KeepsReconnecting()
    {
        // Falls back to the default policy, whose first delay is 3s +/- 20%.
        var attempts = await CountConnectAttempts(
            new DelegatePolicy(_ => throw new InvalidOperationException("broken policy")),
            target: 2, timeout: TimeSpan.FromSeconds(8));

        await Assert.That(attempts).IsGreaterThanOrEqualTo(2);
    }

    private static async Task<int> CountConnectAttempts(IReconnectPolicy policy, int target, TimeSpan timeout)
    {
        var attempts = 0;

        // Refusing in the hook fails the attempt instantly, no network involved.
        var client = new JsonWebsocketClient<int, int>(() =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult<OneOf<WebsocketConnectOptions, Error>>(new Error());
        }, new WebsocketClientOptions { ReconnectPolicy = policy });

        await using (client)
        {
            client.Start();

            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref attempts) < target && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        return Volatile.Read(ref attempts);
    }

    private sealed class DelegatePolicy(Func<ReconnectionContext, TimeSpan> next) : IReconnectPolicy
    {
        public TimeSpan NextReconnectionDelay(ReconnectionContext reconnectionContext) => next(reconnectionContext);
    }
}
