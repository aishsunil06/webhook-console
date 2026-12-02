namespace WebhookConsole.Core;

/// <summary>An event accepted from a producer, awaiting fan-out to subscribers.</summary>
public sealed record WebhookEvent(string Id, string Topic, string Payload, DateTimeOffset CreatedAt);

/// <summary>A subscriber endpoint. <paramref name="Secret"/> signs the body.</summary>
public sealed record Subscription(string Id, string Topic, string Url, string Secret);

public enum DeliveryStatus { Pending, Delivered, Failed, DeadLettered }

/// <summary>One attempt-tracked delivery of one event to one subscriber.</summary>
public sealed class Delivery
{
    public required string Id { get; init; }
    public required string EventId { get; init; }
    public required string SubscriptionId { get; init; }
    public required string Url { get; init; }
    public required string Payload { get; init; }
    public required string Secret { get; init; }

    /// <summary>When the event was accepted. End-to-end latency is measured from here,
    /// not from the start of the attempt, so queue wait is counted against the delivery.</summary>
    public required DateTimeOffset EnqueuedAt { get; init; }

    public int Attempts { get; set; }
    public DeliveryStatus Status { get; set; } = DeliveryStatus.Pending;
    public string? LastError { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>End-to-end latency: accepted to terminal state. Null while pending.</summary>
    public double? LatencyMs => CompletedAt is null
        ? null
        : (CompletedAt.Value - EnqueuedAt).TotalMilliseconds;
}

/// <summary>Outcome of a single HTTP attempt against a subscriber.</summary>
public readonly record struct AttemptResult(bool Success, string? Error, int? StatusCode);
