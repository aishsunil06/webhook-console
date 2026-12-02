namespace WebhookConsole.Core;

/// <summary>Latency percentiles over completed deliveries.</summary>
public static class Stats
{
    /// <summary>Nearest-rank percentile. p must be in [0, 1].</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return double.NaN;
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    public static LatencySummary Summarise(IEnumerable<Delivery> deliveries)
    {
        var all = deliveries.ToList();
        var latencies = all.Where(d => d.LatencyMs is not null)
                           .Select(d => d.LatencyMs!.Value)
                           .OrderBy(x => x)
                           .ToList();
        return new LatencySummary(
            Count: all.Count,
            Delivered: all.Count(d => d.Status == DeliveryStatus.Delivered),
            DeadLettered: all.Count(d => d.Status == DeliveryStatus.DeadLettered),
            Failed: all.Count(d => d.Status == DeliveryStatus.Failed),
            Attempts: all.Sum(d => d.Attempts),
            P50: Math.Round(Percentile(latencies, 0.50), 1),
            P95: Math.Round(Percentile(latencies, 0.95), 1),
            P99: Math.Round(Percentile(latencies, 0.99), 1),
            Max: latencies.Count == 0 ? double.NaN : Math.Round(latencies[^1], 1));
    }
}

public sealed record LatencySummary(
    int Count, int Delivered, int DeadLettered, int Failed, int Attempts,
    double P50, double P95, double P99, double Max);
