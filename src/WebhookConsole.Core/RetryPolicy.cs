namespace WebhookConsole.Core;

/// <summary>
/// Exponential backoff with full jitter. Jitter is drawn from an injected
/// <see cref="Random"/> so the bench and the tests can seed it and get the same
/// schedule twice.
/// </summary>
public sealed class RetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay, Random random)
{
    public int MaxAttempts { get; } = maxAttempts;

    public static RetryPolicy Default(int seed = 1) =>
        new(maxAttempts: 5, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5), new Random(seed));

    /// <summary>Delay before attempt number <paramref name="attempt"/> (1-based retry count).</summary>
    public TimeSpan DelayBefore(int attempt)
    {
        if (attempt <= 1) return TimeSpan.Zero;
        var exp = baseDelay.TotalMilliseconds * Math.Pow(2, attempt - 2);
        var capped = Math.Min(exp, maxDelay.TotalMilliseconds);
        lock (random) return TimeSpan.FromMilliseconds(random.NextDouble() * capped);
    }

    public bool ShouldRetry(int attemptsSoFar) => attemptsSoFar < MaxAttempts;
}
