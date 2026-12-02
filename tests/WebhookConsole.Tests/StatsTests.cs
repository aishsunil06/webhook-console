using WebhookConsole.Core;
using Xunit;

namespace WebhookConsole.Tests;

public class StatsTests
{
    [Fact]
    public void Nearest_rank_percentiles_land_on_real_observations()
    {
        var sorted = new List<double> { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        Assert.Equal(5, Stats.Percentile(sorted, 0.50));
        Assert.Equal(10, Stats.Percentile(sorted, 0.99));
        Assert.Equal(1, Stats.Percentile(sorted, 0.01));
    }

    [Fact]
    public void Empty_input_is_not_an_exception()
    {
        Assert.True(double.IsNaN(Stats.Percentile([], 0.5)));
        var s = Stats.Summarise([]);
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void Summary_counts_each_terminal_state()
    {
        var now = DateTimeOffset.UtcNow;
        Delivery D(DeliveryStatus status, double ms) => new()
        {
            Id = Guid.NewGuid().ToString("n"), EventId = "e", SubscriptionId = "s",
            Url = "https://x.invalid", Payload = "{}", Secret = "k",
            EnqueuedAt = now, Status = status, Attempts = 1,
            CompletedAt = now.AddMilliseconds(ms),
        };

        var s = Stats.Summarise([
            D(DeliveryStatus.Delivered, 10), D(DeliveryStatus.Delivered, 20),
            D(DeliveryStatus.DeadLettered, 500), D(DeliveryStatus.Failed, 5),
        ]);

        Assert.Equal(4, s.Count);
        Assert.Equal(2, s.Delivered);
        Assert.Equal(1, s.DeadLettered);
        Assert.Equal(1, s.Failed);
        Assert.Equal(4, s.Attempts);
        Assert.Equal(500, s.Max);
    }
}
