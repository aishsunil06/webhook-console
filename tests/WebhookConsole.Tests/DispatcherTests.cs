using System.Collections.Concurrent;
using WebhookConsole.Core;
using Xunit;

namespace WebhookConsole.Tests;

/// <summary>A client whose behaviour each test states explicitly.</summary>
internal sealed class ScriptedClient(Func<Delivery, int, AttemptResult> script, TimeSpan? delay = null)
    : IWebhookClient
{
    private readonly ConcurrentDictionary<string, int> _calls = new();
    public ConcurrentBag<string> Order { get; } = [];

    public int CallsFor(string deliveryId) => _calls.GetValueOrDefault(deliveryId);

    public async Task<AttemptResult> PostAsync(Delivery delivery, CancellationToken ct)
    {
        var n = _calls.AddOrUpdate(delivery.Id, 1, (_, v) => v + 1);
        Order.Add(delivery.SubscriptionId);
        if (delay is { } d) await Task.Delay(d, ct);
        return script(delivery, n);
    }
}

public class DispatcherTests
{
    private static Delivery Make(string sub = "sub-1", string id = "") => new()
    {
        Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("n") : id,
        EventId = "evt-1",
        SubscriptionId = sub,
        Url = "https://example.invalid/hook",
        Payload = """{"ok":true}""",
        Secret = "s",
        EnqueuedAt = DateTimeOffset.UtcNow,
    };

    private static RetryPolicy Fast(int maxAttempts = 3) =>
        new(maxAttempts, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2), new Random(1));

    [Fact]
    public async Task Delivers_on_the_first_success()
    {
        var client = new ScriptedClient((_, _) => new AttemptResult(true, null, 200));
        await using var d = new SharedPoolDispatcher(client, Fast(), workers: 2);
        var delivery = Make();
        await d.EnqueueAsync(delivery);
        await d.DrainAsync();

        Assert.Equal(DeliveryStatus.Delivered, delivery.Status);
        Assert.Equal(1, delivery.Attempts);
        Assert.NotNull(delivery.LatencyMs);
    }

    [Fact]
    public async Task Retries_a_retryable_failure_then_succeeds()
    {
        var client = new ScriptedClient((_, n) =>
            n < 3 ? new AttemptResult(false, "HTTP 503", 503) : new AttemptResult(true, null, 200));
        await using var d = new SharedPoolDispatcher(client, Fast(5), workers: 2);
        var delivery = Make();
        await d.EnqueueAsync(delivery);
        await d.DrainAsync();

        Assert.Equal(DeliveryStatus.Delivered, delivery.Status);
        Assert.Equal(3, delivery.Attempts);
        Assert.Null(delivery.LastError);
    }

    [Fact]
    public async Task Dead_letters_after_the_attempt_limit()
    {
        var client = new ScriptedClient((_, _) => new AttemptResult(false, "HTTP 503", 503));
        await using var d = new SharedPoolDispatcher(client, Fast(3), workers: 2);
        var delivery = Make();
        await d.EnqueueAsync(delivery);
        await d.DrainAsync();

        Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        Assert.Equal(3, delivery.Attempts);
    }

    [Fact]
    public async Task Does_not_retry_a_permanent_failure()
    {
        // A 410 from a subscriber that has deleted its endpoint will be a 410
        // on every retry; spending the ladder on it only delays everything else.
        var client = new ScriptedClient((_, _) => new AttemptResult(false, "HTTP 410", 410));
        await using var d = new SharedPoolDispatcher(client, Fast(5), workers: 2);
        var delivery = Make();
        await d.EnqueueAsync(delivery);
        await d.DrainAsync();

        Assert.Equal(DeliveryStatus.Failed, delivery.Status);
        Assert.Equal(1, delivery.Attempts);
    }

    [Fact]
    public async Task Per_subscription_dispatcher_keeps_a_slow_subscriber_off_the_others()
    {
        // One subscriber takes 300ms per call, three others are instant, and
        // there is one worker each. If the queues were shared, the fast
        // deliveries would queue behind the slow one; partitioned, they do not.
        var slow = TimeSpan.FromMilliseconds(300);
        var client = new ScriptedClient((d, _) => new AttemptResult(true, null, 200));
        var slowClient = new DelayBySubscriber(slow, "sub-slow");

        await using var d = new PerSubscriptionDispatcher(slowClient, Fast(), workersPerSubscription: 1);
        var fast = new List<Delivery>();
        for (var i = 0; i < 5; i++)
        {
            await d.EnqueueAsync(Make("sub-slow"));
            var f = Make("sub-fast");
            fast.Add(f);
            await d.EnqueueAsync(f);
        }
        await d.DrainAsync();

        Assert.All(fast, f => Assert.Equal(DeliveryStatus.Delivered, f.Status));
        // Five slow deliveries at 300ms serialise to ~1.5s on their own queue.
        // The fast ones must not have waited for them.
        Assert.All(fast, f => Assert.True(f.LatencyMs < 1000,
            $"fast delivery waited {f.LatencyMs}ms behind the slow subscriber"));
    }

    [Fact]
    public async Task Every_enqueued_delivery_reaches_a_terminal_state()
    {
        var client = new ScriptedClient((_, n) =>
            n % 2 == 0 ? new AttemptResult(true, null, 200) : new AttemptResult(false, "HTTP 500", 500));
        await using var d = new PerSubscriptionDispatcher(client, Fast(4), workersPerSubscription: 2);

        var all = new List<Delivery>();
        for (var i = 0; i < 40; i++)
        {
            var delivery = Make($"sub-{i % 4}");
            all.Add(delivery);
            await d.EnqueueAsync(delivery);
        }
        await d.DrainAsync();

        Assert.Equal(40, d.Completed.Count);
        Assert.All(all, x => Assert.NotEqual(DeliveryStatus.Pending, x.Status));
        Assert.All(all, x => Assert.NotNull(x.CompletedAt));
    }

    private sealed class DelayBySubscriber(TimeSpan delay, string slowSubscriber) : IWebhookClient
    {
        public async Task<AttemptResult> PostAsync(Delivery delivery, CancellationToken ct)
        {
            if (delivery.SubscriptionId == slowSubscriber) await Task.Delay(delay, ct);
            return new AttemptResult(true, null, 200);
        }
    }
}
