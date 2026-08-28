using LucHeart.WebsocketLibrary.Reconnection;

namespace LucHeart.WebsocketLibrary.Tests;

public class DefaultReconnectPolicyTests
{
    /// <summary>
    /// ReconnectionContext.Attempt is internal-set, so tests reach it the same way the client does.
    /// </summary>
    private static ReconnectionContext Context(int attempt)
    {
        var context = new ReconnectionContext();
        for (var i = 0; i < attempt; i++) context.Attempt += 1;
        return context;
    }

    [Test]
    [Arguments(1, 3d)]
    [Arguments(2, 6d)]
    [Arguments(3, 12d)]
    [Arguments(4, 24d)]
    [Arguments(5, 48d)]
    public async Task Backoff_DoublesPerAttempt(int attempt, double expectedSeconds)
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0 };

        var delay = policy.NextReconnectionDelay(Context(attempt));

        await Assert.That(delay.TotalSeconds).IsEqualTo(expectedSeconds);
    }

    [Test]
    public async Task Backoff_IsCappedAtMaxDelay()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0, MaxDelay = TimeSpan.FromSeconds(60) };

        // 2^20 * 3s would be days without the cap.
        var delay = policy.NextReconnectionDelay(Context(20));

        await Assert.That(delay.TotalSeconds).IsEqualTo(60d);
    }

    [Test]
    public async Task FirstAttempt_UsesTheBaseDelay()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0, BaseDelay = TimeSpan.FromSeconds(5) };

        await Assert.That(policy.NextReconnectionDelay(Context(1)).TotalSeconds).IsEqualTo(5d);
    }

    /// <summary>A context that was never incremented must not produce a negative exponent.</summary>
    [Test]
    public async Task AttemptZero_StillUsesTheBaseDelay()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0 };

        await Assert.That(policy.NextReconnectionDelay(Context(0)).TotalSeconds).IsEqualTo(3d);
    }

    [Test]
    public async Task Jitter_KeepsDelaysWithinTheConfiguredBand()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0.2, BaseDelay = TimeSpan.FromSeconds(10) };

        for (var i = 0; i < 200; i++)
        {
            var seconds = policy.NextReconnectionDelay(Context(1)).TotalSeconds;

            await Assert.That(seconds).IsGreaterThanOrEqualTo(8d);
            await Assert.That(seconds).IsLessThanOrEqualTo(12d);
        }
    }

    /// <summary>
    /// The whole point of jitter: a fleet reconnecting after a backend restart must not land in
    /// lockstep. Identical values every time would mean it is not being applied.
    /// </summary>
    [Test]
    public async Task Jitter_ProducesVaryingDelays()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0.2 };

        var seen = Enumerable.Range(0, 50)
            .Select(_ => policy.NextReconnectionDelay(Context(3)).TotalSeconds)
            .Distinct()
            .Count();

        await Assert.That(seen).IsGreaterThan(1);
    }

    [Test]
    public async Task Jitter_IsAppliedAfterTheCap_SoItNeverRunsAwayFromMaxDelay()
    {
        var policy = new DefaultReconnectPolicy { Jitter = 0.2, MaxDelay = TimeSpan.FromSeconds(60) };

        for (var i = 0; i < 100; i++)
        {
            await Assert.That(policy.NextReconnectionDelay(Context(30)).TotalSeconds).IsLessThanOrEqualTo(72d);
        }
    }
}
