using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verifactu;

/// <summary>Webhook signature verification (<c>Verifactu-Signature: t=&lt;unix&gt;,v1=&lt;hex&gt;</c>).</summary>
public static class Webhook
{
    /// <summary>Verifies the signature of the raw body and returns the parsed event.</summary>
    /// <exception cref="SignatureException">The signature does not verify.</exception>
    public static JsonObject Verify(string body, string header, string secret, int tolerance = 300, DateTimeOffset? now = null)
        => Verify(Encoding.UTF8.GetBytes(body), header, secret, tolerance, now);

    /// <summary>Same as the string overload, over the raw request bytes.</summary>
    public static JsonObject Verify(byte[] body, string header, string secret, int tolerance = 300, DateTimeOffset? now = null)
    {
        if (string.IsNullOrEmpty(secret)) throw new SignatureException("Webhook secret is missing.");
        long t = 0;
        bool haveT = false;
        var sigs = new List<string>();
        foreach (var part in (header ?? "").Split(','))
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t" && long.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) { t = parsed; haveT = true; }
            else if (kv[0] == "v1") sigs.Add(kv[1]);
        }
        if (!haveT || sigs.Count == 0) throw new SignatureException("Malformed Verifactu-Signature header.");

        var prefix = Encoding.UTF8.GetBytes(t.ToString(CultureInfo.InvariantCulture) + ".");
        var payload = new byte[prefix.Length + body.Length];
        prefix.CopyTo(payload, 0);
        body.CopyTo(payload, prefix.Length);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);

        bool match = false;
        foreach (var s in sigs)
        {
            byte[] given;
            try { given = Convert.FromHexString(s); } catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(given, expected)) match = true; // no early exit
        }
        if (!match) throw new SignatureException("Signature mismatch.");

        var nowUnix = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - t) > tolerance) throw new SignatureException("Timestamp outside the tolerance.");

        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new SignatureException("Event is not a JSON object.");
        }
        catch (JsonException e) { throw new SignatureException("Event is not valid JSON: " + e.Message); }
    }
}
