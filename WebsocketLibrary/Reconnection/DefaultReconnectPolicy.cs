namespace LucHeart.WebsocketLibrary.Reconnection;

/// <summary>
/// Exponential backoff with jitter. The jitter matters when many clients share a backend, a
/// restart otherwise has all of them reconnecting in lockstep.
/// </summary>
public sealed class DefaultReconnectPolicy : IReconnectPolicy
{
    /// <summary>
    /// Delay used for the first reconnect attempt, doubled on every further attempt.
    /// </summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Upper bound for the delay.
    /// </summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Fraction the delay is randomly varied by, 0.2 meaning the delay lands within +/- 20%.
    /// </summary>
    public double Jitter { get; init; } = 0.2;

    public TimeSpan NextReconnectionDelay(ReconnectionContext reconnectionContext)
    {
        var exponent = reconnectionContext.Attempt - 1;
        if (exponent < 0) exponent = 0;
        if (exponent > 16) exponent = 16;

        var seconds = BaseDelay.TotalSeconds * Math.Pow(2, exponent);
        if (seconds > MaxDelay.TotalSeconds) seconds = MaxDelay.TotalSeconds;

        if (Jitter > 0) seconds *= 1 + (NextDouble() * 2 - 1) * Jitter;

        return TimeSpan.FromSeconds(seconds);
    }

#if NET6_0_OR_GREATER
    private static double NextDouble() => Random.Shared.NextDouble();
#else
    [ThreadStatic] private static Random? _random;
    private static double NextDouble() => (_random ??= new Random()).NextDouble();
#endif
}
