using System.Text.Json;
using WebhookConsole.Api;
using WebhookConsole.Core;

var builder = WebApplication.CreateBuilder(args);

var dbPath = builder.Configuration["Db"] ?? "webhook-console.db";
var store = new DeliveryStore($"Data Source={dbPath}");
store.Initialise();
builder.Services.AddSingleton(store);

builder.Services.AddHttpClient("webhooks");
builder.Services.AddSingleton<IWebhookClient>(sp => new HttpWebhookClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("webhooks"),
    TimeSpan.FromSeconds(5)));

// Per-subscription by default. The benchmark in bench/ is what settled that
// choice, and docs/findings.md records the latency it costs when traffic is
// concentrated on one subscriber.
builder.Services.AddSingleton<IDispatcher>(sp => new PerSubscriptionDispatcher(
    sp.GetRequiredService<IWebhookClient>(), RetryPolicy.Default(), workersPerSubscription: 4));

builder.Services.AddHostedService<DeliveryRecorder>();

var app = builder.Build();

// ------------------------------------------------------------------ ingest

app.MapPost("/api/events", async (EventRequest req, DeliveryStore db, IDispatcher dispatcher) =>
{
    if (string.IsNullOrWhiteSpace(req.Topic))
        return Results.BadRequest(new { error = "topic is required" });

    var subs = db.Subscriptions(req.Topic);
    if (subs.Count == 0)
        return Results.Ok(new { accepted = true, fanout = 0, note = "no subscribers for topic" });

    var payload = JsonSerializer.Serialize(new { topic = req.Topic, data = req.Data });
    var now = DateTimeOffset.UtcNow;
    var eventId = Guid.NewGuid().ToString("n");

    foreach (var s in subs)
    {
        var d = new Delivery
        {
            Id = Guid.NewGuid().ToString("n"),
            EventId = eventId,
            SubscriptionId = s.Id,
            Url = s.Url,
            Payload = payload,
            Secret = s.Secret,
            EnqueuedAt = now,
        };
        db.Record(d, req.Topic);
        await dispatcher.EnqueueAsync(d);
    }
    return Results.Ok(new { accepted = true, eventId, fanout = subs.Count });
});

// ----------------------------------------------------------- subscriptions

app.MapPost("/api/subscriptions", (Subscription s, DeliveryStore db) =>
{
    if (!Uri.TryCreate(s.Url, UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "url must be absolute" });
    db.UpsertSubscription(s);
    return Results.Created($"/api/subscriptions/{s.Id}", s);
});

app.MapGet("/api/subscriptions", (DeliveryStore db) => Results.Ok(db.Subscriptions()));

// ------------------------------------------------------------- observation

app.MapGet("/api/deliveries", (DeliveryStore db, string? status, int limit = 100) =>
    Results.Ok(db.Recent(Math.Clamp(limit, 1, 1000), status)));

app.MapGet("/api/health/subscribers", (DeliveryStore db) => Results.Ok(db.Health()));

app.MapGet("/healthz", () => Results.Ok(new { ok = true }));

// A receiver, so the service can be demonstrated end to end without a public
// endpoint: it verifies the signature it was sent and says what it decided.
app.MapPost("/sink/{secret}", async (string secret, HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    var body = await reader.ReadToEndAsync();
    var sig = req.Headers[Signing.SignatureHeader].ToString();
    var tsHeader = req.Headers[Signing.TimestampHeader].ToString();

    if (!long.TryParse(tsHeader, out var unix))
        return Results.BadRequest(new { error = "missing timestamp" });

    var ok = Signing.Verify(secret, body, DateTimeOffset.FromUnixTimeSeconds(unix), sig,
                            TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow);
    return ok ? Results.Ok(new { verified = true })
              : Results.Unauthorized();
});

app.MapGet("/", (DeliveryStore db) => Results.Content(Dashboard.Render(db), "text/html"));

app.Run();

public sealed record EventRequest(string Topic, JsonElement Data);

/// <summary>Drains completed deliveries from the dispatcher into the log.</summary>
public sealed class DeliveryRecorder(IDispatcher dispatcher, DeliveryStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var seen = new HashSet<string>();
        while (!ct.IsCancellationRequested)
        {
            foreach (var d in dispatcher.Completed.ToList())
            {
                if (seen.Add(d.Id)) store.Record(d, topic: "");
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
