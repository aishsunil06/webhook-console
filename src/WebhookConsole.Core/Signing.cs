using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WebhookConsole.Core;

/// <summary>
/// HMAC-SHA256 request signing, in the shape most webhook providers use: the
/// signed string is "<timestamp>.<body>", so a captured body cannot be replayed
/// under a fresh timestamp.
/// </summary>
public static class Signing
{
    public const string SignatureHeader = "X-Webhook-Signature";
    public const string TimestampHeader = "X-Webhook-Timestamp";

    public static string Sign(string secret, string body, DateTimeOffset timestamp)
    {
        var ts = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{body}"));
        return Convert.ToHexStringLower(mac);
    }

    /// <summary>
    /// Fixed-time comparison, and a freshness window so an intercepted request
    /// stops verifying once it is stale.
    /// </summary>
    public static bool Verify(
        string secret, string body, DateTimeOffset timestamp, string signature, TimeSpan tolerance, DateTimeOffset now)
    {
        if ((now - timestamp).Duration() > tolerance) return false;
        var expected = Sign(secret, body, timestamp);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature));
    }
}
