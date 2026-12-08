using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// TOFU-certifikatpinning (Trust On First Use) som i Android-appen:
/// SHA-256-fingeraftrykket af TV'ets selvsignerede certifikat gemmes ved første
/// forbindelse og afvises ved senere ændringer, indtil pinnen nulstilles eksplicit.
/// Første forbindelse skal ske på et betroet hjemmenetværk.
/// </summary>
public static class TofuPinning
{
    public static string Fingerprint(X509Certificate2 cert) =>
        Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    public static bool Matches(string? pinnedFingerprint, X509Certificate2 presented) =>
        pinnedFingerprint is not null &&
        string.Equals(pinnedFingerprint, Fingerprint(presented), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Byg en handler, der accepterer TV'ets certifikat, hvis fingeraftrykket
    /// matcher pinnen (eller pinnen endnu ikke findes — så kaldes onFirstUse,
    /// og certifikatet accepteres denne ene gang).
    /// </summary>
    public static HttpClientHandler CreateHandler(
        Func<string?> getPinnedFingerprint,
        Action<string> onFirstUse)
    {
        var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (cert is null) return false;
            using var cert2 = new X509Certificate2(cert);
            var fp = Fingerprint(cert2);
            var pinned = getPinnedFingerprint();
            if (pinned is null)
            {
                onFirstUse(fp);
                return true;
            }
            return string.Equals(pinned, fp, StringComparison.OrdinalIgnoreCase);
        };
        return handler;
    }
}
