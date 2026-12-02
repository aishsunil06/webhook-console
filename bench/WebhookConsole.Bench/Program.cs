using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using WebhookConsole.Bench;
using WebhookConsole.Core;

// ---------------------------------------------------------------------------
// Does one unhealthy subscriber slow down the healthy ones?
//
// Both dispatchers get the same deliveries, the same endpoint behaviour, the
// same retry policy and the same total worker count. The only difference is
// whether those workers are pooled across subscribers or partitioned between
// them. Reported latency is the HEALTHY subscriber's, end to end from accept.
// ---------------------------------------------------------------------------

const int TotalWorkers = 8;
const int SubscriberCount = 4;          // 1 unhealthy + 3 healthy
var timeout = TimeSpan.FromMilliseconds(800);
var healthyLatency = TimeSpan.FromMilliseconds(20);

int eventsPerSubscriber = Args.Int(args, "--events", 150);
int repeats = Args.Int(args, "--repeats", 3);
var outPath = Args.Str(args, "--out", "../../out/bench.json") ?? "../../out/bench.json";

var timeoutRates = new[] { 0.0, 0.25, 0.50, 1.00 };
var results = new List<Cell>();

foreach (var rate in timeoutRates)
{
    foreach (var mode in new[] { "shared-pool", "per-subscription" })
    {
        var runs = new List<LatencySummary>();
        var unhealthyRuns = new List<LatencySummary>();
        for (var rep = 0; rep < repeats; rep++)
        {
            var (healthy, unhealthy) = await RunCell(mode, rate, eventsPerSubscriber, rep);
            runs.Add(healthy);
            unhealthyRuns.Add(unhealthy);
        }
        var cell = new Cell(
            Mode: mode,
            UnhealthyTimeoutRate: rate,
            Repeats: repeats,
            EventsPerSubscriber: eventsPerSubscriber,
            HealthyP50: Median(runs.Select(r => r.P50)),
            HealthyP95: Median(runs.Select(r => r.P95)),
            HealthyP99: Median(runs.Select(r => r.P99)),
            HealthyMax: Median(runs.Select(r => r.Max)),
            HealthyDelivered: (int)Median(runs.Select(r => (double)r.Delivered)),
            UnhealthyP50: Median(unhealthyRuns.Select(r => r.P50)),
            UnhealthyDeadLettered: (int)Median(unhealthyRuns.Select(r => (double)r.DeadLettered)));
        results.Add(cell);
        Console.WriteLine(
            $"{mode,-17} timeoutRate={rate:0.00}  healthy p50={cell.HealthyP50,8:0.0}ms " +
            $"p99={cell.HealthyP99,9:0.0}ms  delivered={cell.HealthyDelivered}");
    }
}

// Isolation-cost check: with no unhealthy subscriber at all and traffic
// concentrated on ONE subscriber, pooling can lend every worker to it while
// partitioning cannot. That is the price of the isolation above.
Console.WriteLine();
var skew = new List<Cell>();
foreach (var mode in new[] { "shared-pool", "per-subscription" })
{
    var runs = new List<LatencySummary>();
    for (var rep = 0; rep < repeats; rep++)
        runs.Add((await RunSkewCell(mode, eventsPerSubscriber * SubscriberCount, rep)).Item1);
    var cell = new Cell(mode, -1, repeats, eventsPerSubscriber * SubscriberCount,
        Median(runs.Select(r => r.P50)), Median(runs.Select(r => r.P95)),
        Median(runs.Select(r => r.P99)), Median(runs.Select(r => r.Max)),
        (int)Median(runs.Select(r => (double)r.Delivered)), 0, 0);
    skew.Add(cell);
    Console.WriteLine($"{mode,-17} all-traffic-one-subscriber  p50={cell.HealthyP50,8:0.0}ms " +
                      $"p99={cell.HealthyP99,9:0.0}ms");
}

var report = new Report(
    Generated: DateTimeOffset.UtcNow,
    TotalWorkers: TotalWorkers,
    SubscriberCount: SubscriberCount,
    TimeoutMs: timeout.TotalMilliseconds,
    HealthyLatencyMs: healthyLatency.TotalMilliseconds,
    Isolation: results,
    SkewCost: skew);

var json = JsonSerializer.Serialize(report, BenchJson.Options);
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
File.WriteAllText(outPath, json);
Console.WriteLine($"\nwrote {Path.GetFullPath(outPath)}");
return 0;

// ---------------------------------------------------------------------------

async Task<(LatencySummary healthy, LatencySummary unhealthy)> RunCell(
    string mode, double timeoutRate, int perSubscriber, int rep)
{
    var profiles = new Dictionary<string, EndpointProfile>
    {
        ["sub-bad"] = new("sub-bad", healthyLatency, TimeoutRate: timeoutRate),
    };
    for (var i = 1; i < SubscriberCount; i++)
        profiles[$"sub-{i}"] = new($"sub-{i}", healthyLatency);

    var client = new SimulatedEndpoints(profiles, timeout, seed: 1000 * rep + 7);
    // Same retry ladder and same total concurrency for both modes: 8 pooled
    // workers, or 2 workers each across 4 subscribers.
    var policy = new RetryPolicy(maxAttempts: 3, TimeSpan.FromMilliseconds(40),
                                 TimeSpan.FromMilliseconds(400), new Random(rep + 1));
    IDispatcher dispatcher = mode == "shared-pool"
        ? new SharedPoolDispatcher(client, policy, TotalWorkers)
        : new PerSubscriptionDispatcher(client, policy, TotalWorkers / SubscriberCount);

    await using (dispatcher)
    {
        var ids = profiles.Keys.ToArray();
        var deliveries = new List<Delivery>();
        // Round-robin so the queue interleaves subscribers, which is the
        // arrival pattern head-of-line blocking actually shows up under.
        for (var n = 0; n < perSubscriber; n++)
            foreach (var id in ids)
                deliveries.Add(NewDelivery(id, n));

        var sw = Stopwatch.StartNew();
        foreach (var d in deliveries) await dispatcher.EnqueueAsync(d);
        await dispatcher.DrainAsync();
        sw.Stop();

        var done = dispatcher.Completed.ToList();
        return (Stats.Summarise(done.Where(d => d.SubscriptionId != "sub-bad")),
                Stats.Summarise(done.Where(d => d.SubscriptionId == "sub-bad")));
    }
}

async Task<(LatencySummary, long)> RunSkewCell(string mode, int total, int rep)
{
    var profiles = new Dictionary<string, EndpointProfile>();
    for (var i = 0; i < SubscriberCount; i++)
        profiles[$"sub-{i}"] = new($"sub-{i}", healthyLatency);

    var client = new SimulatedEndpoints(profiles, timeout, seed: 2000 * rep + 7);
    var policy = new RetryPolicy(3, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(400),
                                 new Random(rep + 1));
    IDispatcher dispatcher = mode == "shared-pool"
        ? new SharedPoolDispatcher(client, policy, TotalWorkers)
        : new PerSubscriptionDispatcher(client, policy, TotalWorkers / SubscriberCount);

    await using (dispatcher)
    {
        var sw = Stopwatch.StartNew();
        for (var n = 0; n < total; n++) await dispatcher.EnqueueAsync(NewDelivery("sub-0", n));
        await dispatcher.DrainAsync();
        sw.Stop();
        return (Stats.Summarise(dispatcher.Completed), sw.ElapsedMilliseconds);
    }
}

Delivery NewDelivery(string subscriptionId, int n) => new()
{
    Id = Guid.NewGuid().ToString("n"),
    EventId = $"evt-{subscriptionId}-{n}",
    SubscriptionId = subscriptionId,
    Url = $"https://example.invalid/{subscriptionId}",
    Payload = $$"""{"event":"demand.updated","seq":{{n}}}""",
    Secret = "bench-secret",
    EnqueuedAt = DateTimeOffset.UtcNow,
};

static double Median(IEnumerable<double> xs)
{
    var s = xs.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
    if (s.Length == 0) return double.NaN;
    return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
}

namespace WebhookConsole.Bench
{
    internal static class Args
    {
        public static int Int(string[] a, string name, int fallback) =>
            Str(a, name, null) is { } s && int.TryParse(s, out var v) ? v : fallback;

        public static string? Str(string[] a, string name, string? fallback)
        {
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback;
        }
    }

    internal static class BenchJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
    }

    public sealed record Cell(
        string Mode, double UnhealthyTimeoutRate, int Repeats, int EventsPerSubscriber,
        double HealthyP50, double HealthyP95, double HealthyP99, double HealthyMax,
        int HealthyDelivered, double UnhealthyP50, int UnhealthyDeadLettered);

    public sealed record Report(
        DateTimeOffset Generated, int TotalWorkers, int SubscriberCount,
        double TimeoutMs, double HealthyLatencyMs,
        List<Cell> Isolation, List<Cell> SkewCost);
}
