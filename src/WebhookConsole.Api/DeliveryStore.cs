using Microsoft.Data.Sqlite;
using WebhookConsole.Core;

namespace WebhookConsole.Api;

/// <summary>
/// The delivery log, in SQLite. Deliveries outlive the process that attempted
/// them: an on-call engineer asking why a subscriber missed an event needs
/// yesterday's attempts, not the ones still in memory.
/// </summary>
public sealed class DeliveryStore(string connectionString)
{
    public void Initialise()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            create table if not exists subscriptions (
                id      text primary key,
                topic   text not null,
                url     text not null,
                secret  text not null
            );

            create table if not exists deliveries (
                id              text primary key,
                event_id        text not null,
                subscription_id text not null references subscriptions (id),
                url             text not null,
                topic           text not null,
                status          text not null,
                attempts        integer not null default 0,
                last_error      text,
                enqueued_at     text not null,
                completed_at    text,
                latency_ms      real
            );

            -- The dashboard's two questions are "what is failing now" and
            -- "what has this subscriber been doing", so both get an index
            -- rather than a scan of the whole log.
            create index if not exists ix_deliveries_status
                on deliveries (status, enqueued_at desc);
            create index if not exists ix_deliveries_subscription
                on deliveries (subscription_id, enqueued_at desc);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        // WAL so the dashboard can read while the dispatcher writes.
        pragma.CommandText = "pragma journal_mode=wal; pragma busy_timeout=3000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void UpsertSubscription(Subscription s)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into subscriptions (id, topic, url, secret) values ($id, $topic, $url, $secret)
            on conflict (id) do update set topic = $topic, url = $url, secret = $secret;
            """;
        cmd.Parameters.AddWithValue("$id", s.Id);
        cmd.Parameters.AddWithValue("$topic", s.Topic);
        cmd.Parameters.AddWithValue("$url", s.Url);
        cmd.Parameters.AddWithValue("$secret", s.Secret);
        cmd.ExecuteNonQuery();
    }

    public List<Subscription> Subscriptions(string? topic = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = topic is null
            ? "select id, topic, url, secret from subscriptions order by id"
            : "select id, topic, url, secret from subscriptions where topic = $topic order by id";
        if (topic is not null) cmd.Parameters.AddWithValue("$topic", topic);

        var list = new List<Subscription>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new Subscription(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return list;
    }

    public void Record(Delivery d, string topic)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into deliveries
                (id, event_id, subscription_id, url, topic, status, attempts,
                 last_error, enqueued_at, completed_at, latency_ms)
            values ($id, $event, $sub, $url, $topic, $status, $attempts,
                    $error, $enqueued, $completed, $latency)
            on conflict (id) do update set
                status = $status, attempts = $attempts, last_error = $error,
                completed_at = $completed, latency_ms = $latency;
            """;
        cmd.Parameters.AddWithValue("$id", d.Id);
        cmd.Parameters.AddWithValue("$event", d.EventId);
        cmd.Parameters.AddWithValue("$sub", d.SubscriptionId);
        cmd.Parameters.AddWithValue("$url", d.Url);
        cmd.Parameters.AddWithValue("$topic", topic);
        cmd.Parameters.AddWithValue("$status", d.Status.ToString());
        cmd.Parameters.AddWithValue("$attempts", d.Attempts);
        cmd.Parameters.AddWithValue("$error", (object?)d.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$enqueued", d.EnqueuedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$completed", (object?)d.CompletedAt?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$latency", (object?)d.LatencyMs ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public List<DeliveryRow> Recent(int limit = 100, string? status = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id, event_id, subscription_id, topic, status, attempts,
                   last_error, enqueued_at, latency_ms
            from deliveries
            where ($status is null or status = $status)
            order by enqueued_at desc
            limit $limit;
            """;
        cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);

        var rows = new List<DeliveryRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new DeliveryRow(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7),
                r.IsDBNull(8) ? null : r.GetDouble(8)));
        return rows;
    }

    /// <summary>Per-subscriber health, which is what the dashboard leads with.</summary>
    public List<SubscriberHealth> Health()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select subscription_id,
                   count(*),
                   sum(case when status = 'Delivered' then 1 else 0 end),
                   sum(case when status = 'DeadLettered' then 1 else 0 end),
                   sum(case when status = 'Failed' then 1 else 0 end),
                   avg(latency_ms),
                   max(latency_ms),
                   avg(attempts)
            from deliveries
            group by subscription_id
            order by subscription_id;
            """;
        var rows = new List<SubscriberHealth>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new SubscriberHealth(
                r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4),
                r.IsDBNull(5) ? 0 : Math.Round(r.GetDouble(5), 1),
                r.IsDBNull(6) ? 0 : Math.Round(r.GetDouble(6), 1),
                r.IsDBNull(7) ? 0 : Math.Round(r.GetDouble(7), 2)));
        return rows;
    }
}

public sealed record DeliveryRow(
    string Id, string EventId, string SubscriptionId, string Topic, string Status,
    int Attempts, string? LastError, string EnqueuedAt, double? LatencyMs);

public sealed record SubscriberHealth(
    string SubscriptionId, int Total, int Delivered, int DeadLettered, int Failed,
    double AvgLatencyMs, double MaxLatencyMs, double AvgAttempts);
