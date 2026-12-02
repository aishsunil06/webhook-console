using System.Net;
using System.Text;

namespace WebhookConsole.Api;

/// <summary>
/// The operator's view, rendered server-side as one self-contained page.
///
/// No framework and no build step on purpose: the page is read during an
/// incident, so it should load from a single request with no client-side
/// fetch to fail, and it should still be readable in a terminal browser.
/// </summary>
public static class Dashboard
{
    public static string Render(DeliveryStore db)
    {
        var health = db.Health();
        var recent = db.Recent(50);
        var sb = new StringBuilder();

        sb.Append("""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Webhook Console</title>
            <style>
              :root {
                --bg: #0f1115; --panel: #171a21; --line: #272b35;
                --text: #e6e8ee; --muted: #9aa1b0;
                --ok: #3fb950; --warn: #d29922; --bad: #f85149;
              }
              @media (prefers-color-scheme: light) {
                :root {
                  --bg: #f6f7f9; --panel: #ffffff; --line: #e2e5ea;
                  --text: #1b1f27; --muted: #5a6474;
                  --ok: #1a7f37; --warn: #9a6700; --bad: #cf222e;
                }
              }
              * { box-sizing: border-box; }
              body {
                margin: 0; padding: 2rem 1.5rem; background: var(--bg); color: var(--text);
                font: 15px/1.5 ui-sans-serif, system-ui, -apple-system, "Segoe UI", sans-serif;
              }
              main { max-width: 68rem; margin: 0 auto; }
              h1 { font-size: 1.25rem; margin: 0 0 0.25rem; letter-spacing: -0.01em; }
              p.sub { color: var(--muted); margin: 0 0 1.75rem; font-size: 0.875rem; }
              h2 { font-size: 0.8125rem; text-transform: uppercase; letter-spacing: 0.08em;
                   color: var(--muted); margin: 2rem 0 0.75rem; font-weight: 600; }
              .panel { background: var(--panel); border: 1px solid var(--line);
                       border-radius: 10px; overflow: hidden; }
              table { width: 100%; border-collapse: collapse; font-variant-numeric: tabular-nums; }
              th { text-align: left; font-size: 0.75rem; text-transform: uppercase;
                   letter-spacing: 0.05em; color: var(--muted); font-weight: 600;
                   padding: 0.625rem 0.875rem; border-bottom: 1px solid var(--line); }
              td { padding: 0.5rem 0.875rem; border-bottom: 1px solid var(--line); }
              tr:last-child td { border-bottom: 0; }
              td.num, th.num { text-align: right; }
              .tag { display: inline-block; padding: 0.0625rem 0.5rem; border-radius: 999px;
                     font-size: 0.75rem; font-weight: 600; border: 1px solid currentColor; }
              .Delivered { color: var(--ok); }
              .Pending { color: var(--muted); }
              .Failed, .DeadLettered { color: var(--bad); }
              .err { color: var(--muted); font-size: 0.8125rem;
                     max-width: 18rem; overflow: hidden; text-overflow: ellipsis;
                     white-space: nowrap; }
              code { font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
                     font-size: 0.8125rem; }
              .empty { padding: 1.5rem 0.875rem; color: var(--muted); }
            </style>
            </head>
            <body><main>
            <h1>Webhook Console</h1>
            <p class="sub">Delivery health per subscriber, then the most recent attempts.</p>
            """);

        sb.Append("<h2>Subscribers</h2><div class=\"panel\"><table>");
        sb.Append("""
            <thead><tr>
              <th>Subscriber</th><th class="num">Total</th><th class="num">Delivered</th>
              <th class="num">Dead-lettered</th><th class="num">Avg attempts</th>
              <th class="num">Avg latency</th><th class="num">Max latency</th>
            </tr></thead><tbody>
            """);
        if (health.Count == 0)
            sb.Append("<tr><td colspan=\"7\" class=\"empty\">No deliveries yet.</td></tr>");
        foreach (var h in health)
        {
            sb.Append("<tr>")
              .Append($"<td><code>{E(h.SubscriptionId)}</code></td>")
              .Append($"<td class=\"num\">{h.Total}</td>")
              .Append($"<td class=\"num\">{h.Delivered}</td>")
              .Append($"<td class=\"num\">{h.DeadLettered}</td>")
              .Append($"<td class=\"num\">{h.AvgAttempts:0.00}</td>")
              .Append($"<td class=\"num\">{h.AvgLatencyMs:0.0} ms</td>")
              .Append($"<td class=\"num\">{h.MaxLatencyMs:0.0} ms</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div>");

        sb.Append("<h2>Recent deliveries</h2><div class=\"panel\"><table>");
        sb.Append("""
            <thead><tr>
              <th>Delivery</th><th>Subscriber</th><th>Status</th>
              <th class="num">Attempts</th><th class="num">Latency</th><th>Last error</th>
            </tr></thead><tbody>
            """);
        if (recent.Count == 0)
            sb.Append("<tr><td colspan=\"6\" class=\"empty\">No deliveries yet.</td></tr>");
        foreach (var d in recent)
        {
            var latency = d.LatencyMs is null ? "&mdash;" : $"{d.LatencyMs:0.0} ms";
            sb.Append("<tr>")
              .Append($"<td><code>{E(d.Id[..8])}</code></td>")
              .Append($"<td><code>{E(d.SubscriptionId)}</code></td>")
              .Append($"<td><span class=\"tag {E(d.Status)}\">{E(d.Status)}</span></td>")
              .Append($"<td class=\"num\">{d.Attempts}</td>")
              .Append($"<td class=\"num\">{latency}</td>")
              .Append($"<td class=\"err\">{E(d.LastError ?? "")}</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div></main></body></html>");
        return sb.ToString();
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
