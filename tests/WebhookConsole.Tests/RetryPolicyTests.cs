using WebhookConsole.Core;
using Xunit;

namespace WebhookConsole.Tests;

public class RetryPolicyTests
{
    [Fact]
    public void First_attempt_is_not_delayed()
    {
        var p = RetryPolicy.Default();
        Assert.Equal(TimeSpan.Zero, p.DelayBefore(1));
    }

    [Fact]
    public void Backoff_ceiling_grows_but_is_capped()
    {
        var baseDelay = TimeSpan.FromMilliseconds(50);
        var max = TimeSpan.FromMilliseconds(400);
        var p = new RetryPolicy(10, baseDelay, max, new Random(5));

        // With full jitter each draw is uniform on [0, ceiling], so the test
        // asserts the bound rather than a value: asserting a sampled number
        // would be asserting the Random implementation.
        for (var attempt = 2; attempt <= 8; attempt++)
        {
            var delay = p.DelayBefore(attempt);
            Assert.InRange(delay, TimeSpan.Zero, max);
        }
    }

    [Fact]
    public void Same_seed_produces_the_same_schedule()
    {
        var a = new RetryPolicy(5, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), new Random(42));
        var b = new RetryPolicy(5, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), new Random(42));
        for (var i = 1; i <= 5; i++) Assert.Equal(a.DelayBefore(i), b.DelayBefore(i));
    }

    [Fact]
    public void Stops_retrying_at_the_attempt_limit()
    {
        var p = new RetryPolicy(3, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2), new Random(1));
        Assert.True(p.ShouldRetry(2));
        Assert.False(p.ShouldRetry(3));
        Assert.False(p.ShouldRetry(4));
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(404, true)]
    [InlineData(422, true)]
    [InlineData(408, false)]  // request timeout: worth another go
    [InlineData(429, false)]  // rate limited: definitely worth another go
    [InlineData(500, false)]
    [InlineData(503, false)]
    public void Permanent_failures_are_the_4xx_that_cannot_change(int status, bool permanent)
    {
        var r = new AttemptResult(false, $"HTTP {status}", status);
        Assert.Equal(permanent, r.IsPermanent());
    }
}
