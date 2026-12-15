using System.Security.Cryptography;
using System.Text;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// HTTP Digest-autentificering (MD5, qop=auth) som brugt af Philips JointSpace v6
/// over HTTPS port 1926. Genbrugt logik fra Android-appens PhilipsApi.
/// </summary>
public static class DigestAuth
{
    public sealed record Challenge(string Realm, string Nonce, string? Qop, string? Opaque, string Algorithm);

    public static Challenge ParseChallenge(string wwwAuthenticate)
    {
        if (string.IsNullOrWhiteSpace(wwwAuthenticate))
            throw new ArgumentException("Tom WWW-Authenticate-header.", nameof(wwwAuthenticate));

        var value = wwwAuthenticate.Trim();
        if (value.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
            value = value["Digest".Length..].Trim();

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in SplitPairs(value))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim().Trim('"');
            parts[key] = val;
        }

        if (!parts.TryGetValue("realm", out var realm) || !parts.TryGetValue("nonce", out var nonce))
            throw new FormatException("Digest-challenge mangler realm eller nonce.");

        parts.TryGetValue("qop", out var qop);
        parts.TryGetValue("opaque", out var opaque);
        var algorithm = parts.TryGetValue("algorithm", out var alg) ? alg : "MD5";
        return new Challenge(realm, nonce, qop, opaque, algorithm);
    }

    /// <summary>Beregn Authorization-header-værdien for én forespørgsel.</summary>
    public static string BuildAuthorizationHeader(
        Challenge challenge,
        string username,
        string password,
        string method,
        string uri,
        string nc = "00000001",
        string? cnonce = null)
    {
        cnonce ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

        var ha1 = Md5Hex($"{username}:{challenge.Realm}:{password}");
        var ha2 = Md5Hex($"{method.ToUpperInvariant()}:{uri}");

        string response;
        var useQop = !string.IsNullOrEmpty(challenge.Qop) &&
                     challenge.Qop.Split(',').Select(q => q.Trim()).Contains("auth");
        if (useQop)
            response = Md5Hex($"{ha1}:{challenge.Nonce}:{nc}:{cnonce}:auth:{ha2}");
        else
            response = Md5Hex($"{ha1}:{challenge.Nonce}:{ha2}");

        var sb = new StringBuilder();
        sb.Append($"Digest username=\"{username}\", realm=\"{challenge.Realm}\", nonce=\"{challenge.Nonce}\", uri=\"{uri}\", response=\"{response}\"");
        if (useQop) sb.Append($", qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
        if (!string.IsNullOrEmpty(challenge.Opaque)) sb.Append($", opaque=\"{challenge.Opaque}\"");
        sb.Append($", algorithm={challenge.Algorithm}");
        return sb.ToString();
    }

    public static string Md5Hex(string input) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static IEnumerable<string> SplitPairs(string value)
    {
        var inQuotes = false;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] == '"') inQuotes = !inQuotes;
            if (i == value.Length || (value[i] == ',' && !inQuotes))
            {
                yield return value[start..i];
                start = i + 1;
            }
        }
    }
}
