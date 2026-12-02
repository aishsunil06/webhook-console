using System.Collections.Concurrent;
using WebhookConsole.Core;

namespace WebhookConsole.Bench;

/// <summary>How one subscriber's endpoint behaves under test.</summary>
/// <param name="Id">Subscription id this profile applies to.</param>
/// <param name="Latency">Service time for a call that answers.</param>
/// <param name="FailureRate">Share of calls that answer with a retryable 503.</param>
/// <param name="TimeoutRate">Share of calls that never answer, costing a full timeout.</param>
public sealed record EndpointProfile(
    string Id, TimeSpan Latency, double FailureRate = 0.0, double TimeoutRate = 0.0);

/// <summary>
/// Stands in for the subscribers' HTTP endpoints. Simulated rather than real,
/// so service time is the independent variable instead of a source of noise:
/// the question is how the dispatcher schedules around a slow endpoint, not
/// how fast a loopback socket is.
/// </summary>
public sealed class SimulatedEndpoints(
    IReadOnlyDictionary<string, EndpointProfile> profiles, TimeSpan timeout, int seed)
    : IWebhookClient
{
    private readonly ConcurrentDictionary<string, int> _calls = new();
    private readonly ThreadLocal<Random> _rng =
        new(() => new Random(Interlocked.Increment(ref _seedCounter) + seed));
    private static int _seedCounter;

    public IReadOnlyDictionary<string, int> CallCounts => _calls;

    public async Task<AttemptResult> PostAsync(Delivery delivery, CancellationToken ct)
    {
        _calls.AddOrUpdate(delivery.SubscriptionId, 1, (_, v) => v + 1);
        var p = profiles[delivery.SubscriptionId];
        var roll = _rng.Value!.NextDouble();

        if (roll < p.TimeoutRate)
        {
            // The expensive failure: the caller learns nothing until the timeout
            // expires, and whatever is waiting behind it waits too.
            await Task.Delay(timeout, ct);
            return new AttemptResult(false, "timeout", null);
        }

        await Task.Delay(p.Latency, ct);

        if (roll < p.TimeoutRate + p.FailureRate)
            return new AttemptResult(false, "HTTP 503", 503);

        return new AttemptResult(true, null, 200);
    }
}
