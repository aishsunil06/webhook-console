using System.Net.Http.Headers;
using System.Text;

namespace WebhookConsole.Core;

/// <summary>
/// The one outbound call a dispatcher makes. Behind an interface so the bench
/// can substitute endpoints with controlled latency and failure rates: the
/// head-of-line question is about scheduling, and a real network would add
/// variance that hides the effect being measured.
/// </summary>
public interface IWebhookClient
{
    Task<AttemptResult> PostAsync(Delivery delivery, CancellationToken ct);
}

/// <summary>Real HTTP delivery: signed body, per-request timeout.</summary>
public sealed class HttpWebhookClient(HttpClient http, TimeSpan timeout, TimeProvider? clock = null) : IWebhookClient
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AttemptResult> PostAsync(Delivery delivery, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var now = _clock.GetUtcNow();
        using var req = new HttpRequestMessage(HttpMethod.Post, delivery.Url)
        {
            Content = new StringContent(delivery.Payload, Encoding.UTF8),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation(Signing.TimestampHeader, now.ToUnixTimeSeconds().ToString());
        req.Headers.TryAddWithoutValidation(
            Signing.SignatureHeader, Signing.Sign(delivery.Secret, delivery.Payload, now));
        req.Headers.TryAddWithoutValidation("X-Webhook-Delivery", delivery.Id);
        req.Headers.TryAddWithoutValidation("X-Webhook-Attempt", (delivery.Attempts + 1).ToString());

        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var code = (int)res.StatusCode;
            // 2xx is success. 4xx other than 408/429 will never succeed on retry,
            // so it is reported as a permanent failure and skips the backoff ladder.
            if (res.IsSuccessStatusCode) return new AttemptResult(true, null, code);
            return new AttemptResult(false, $"HTTP {code}", code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AttemptResult(false, "timeout", null);
        }
        catch (HttpRequestException ex)
        {
            return new AttemptResult(false, ex.Message, null);
        }
    }
}

public static class AttemptResultExtensions
{
    /// <summary>A 4xx that is not 408 or 429 will not become a 2xx by waiting.</summary>
    public static bool IsPermanent(this AttemptResult r) =>
        r.StatusCode is int c && c >= 400 && c < 500 && c != 408 && c != 429;
}
