using System.Security.Cryptography;
using System.Text;

namespace Manteq;

public static class ManteqWebhooks
{
    public static bool Verify(string rawBody, string webhookId, string timestamp, string signatureHeader, string secret, long? nowUnixSeconds = null, long toleranceSeconds = 300)
    {
        if (toleranceSeconds <= 0 || string.IsNullOrEmpty(webhookId) || string.IsNullOrEmpty(timestamp) || timestamp.Length > 12 || string.IsNullOrEmpty(signatureHeader) || string.IsNullOrEmpty(secret))
            return false;
        foreach (var ch in timestamp) if (ch < '0' || ch > '9') return false;
        if (!long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ts)) return false;
        var now = nowUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - ts > toleranceSeconds || ts - now > toleranceSeconds) return false;
        var rawKey = secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret;
        byte[] key;
        try { key = Convert.FromBase64String(rawKey); } catch { return false; }
        if (key.Length == 0) return false;
        using var hmac = new HMACSHA256(key);
        var expected = Encoding.UTF8.GetBytes(Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.{rawBody}"))));
        var parts = signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var limit = Math.Min(parts.Length, 20);
        for (var i = 0; i < limit; i++)
        {
            var pieces = parts[i].Split(',');
            if (pieces.Length == 2 && pieces[0] == "v1" && !string.IsNullOrEmpty(pieces[1]))
            {
                var sig = Encoding.UTF8.GetBytes(pieces[1]);
                if (sig.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, sig))
                    return true;
            }
        }
        return false;
    }
}
