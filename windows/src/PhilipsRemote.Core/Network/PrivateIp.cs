using System.Net;
using System.Net.Sockets;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// Validerer at en vært er en privat LAN-adresse (RFC1918).
/// JointSpace må kun bruges på det lokale netværk — offentlige adresser afvises,
/// præcis som i den eksisterende Android-app.
/// </summary>
public static class PrivateIp
{
    public static bool IsPrivate(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;

        var b = ip.GetAddressBytes();
        if (b[0] == 10) return true;                                   // 10.0.0.0/8
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;       // 172.16.0.0/12
        if (b[0] == 192 && b[1] == 168) return true;                    // 192.168.0.0/16
        return false;
    }

    public static void EnsurePrivate(string? host)
    {
        if (!IsPrivate(host))
            throw new ArgumentException(
                $"'{host}' er ikke en privat LAN-adresse (RFC1918). TV-adressen skal være på det lokale netværk.",
                nameof(host));
    }
}
