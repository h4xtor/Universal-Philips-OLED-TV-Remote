using System.Net;
using System.Net.Sockets;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// Wake-on-LAN: magic packet på 102 bytes (6×0xFF + MAC gentaget 16 gange),
/// sendt via UDP port 9. Genbrugt fra Android-appens WakeOnLan.
/// Bemærk: afsendelse beviser ikke vækning — kald bagefter et system-probe.
/// </summary>
public static class WakeOnLan
{
    public const int PacketLength = 102;
    public const int WolPort = 9;

    /// <summary>Normalisér en MAC-adresse til 12 hex-tegn (små bogstaver).</summary>
    public static string NormalizeMac(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            throw new ArgumentException("MAC-adresse mangler.", nameof(mac));
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 12)
            throw new ArgumentException($"Ugyldig MAC-adresse: '{mac}'.", nameof(mac));
        return hex;
    }

    public static byte[] BuildMagicPacket(string mac)
    {
        var hex = NormalizeMac(mac);
        var macBytes = Convert.FromHexString(hex);
        var packet = new byte[PacketLength];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var repeat = 0; repeat < 16; repeat++)
            Array.Copy(macBytes, 0, packet, 6 + repeat * 6, 6);
        return packet;
    }

    /// <summary>Udled broadcast-adressen for et /24-subnet ud fra TV'ets adresse.</summary>
    public static IPAddress SubnetBroadcast(string hostIp)
    {
        PrivateIp.EnsurePrivate(hostIp);
        var parts = hostIp.Split('.');
        return IPAddress.Parse($"{parts[0]}.{parts[1]}.{parts[2]}.255");
    }

    /// <summary>Send magic packet 3 gange til broadcast (subnet + generel broadcast).</summary>
    public static async Task SendAsync(string mac, string hostIp, CancellationToken ct = default)
    {
        var packet = BuildMagicPacket(mac);
        var targets = new[] { SubnetBroadcast(hostIp), IPAddress.Broadcast };
        using var udp = new UdpClient { EnableBroadcast = true };
        foreach (var target in targets)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await udp.SendAsync(packet.AsMemory(), new IPEndPoint(target, WolPort), ct);
                await Task.Delay(60, ct);
            }
        }
    }
}
