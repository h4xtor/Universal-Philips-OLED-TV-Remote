using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// Find TV'ets MAC-adresse i computerens ARP-tabel, så Wake-on-LAN virker
/// uden manuel indtastning: når TV'et har svaret på netværket én gang,
/// kender Windows dets MAC. Resultatet gemmes i den lokale konfiguration.
/// </summary>
public static class MacLookup
{
    /// <summary>
    /// Parse output fra `arp -a` (Windows- og Linux-format) og find
    /// MAC-adressen for en given IPv4-adresse. Null, hvis den ikke kendes.
    /// </summary>
    public static string? ParseArpTable(string arpOutput, string hostIp)
    {
        if (string.IsNullOrWhiteSpace(arpOutput) || !PrivateIp.IsPrivate(hostIp))
            return null;
        foreach (var line in arpOutput.Split('\n'))
        {
            // Windows: "  192.168.1.50          00-11-22-33-44-55     dynamisk"
            // Linux:   "tv (192.168.1.50) at 00:11:22:33:44:55 [ether] on eth0"
            if (!line.Contains(hostIp, StringComparison.Ordinal))
                continue;
            // Undgå at matche en længere adresse, der blot indeholder IP'en.
            var ipIndex = line.IndexOf(hostIp, StringComparison.Ordinal);
            var before = ipIndex > 0 ? line[ipIndex - 1] : ' ';
            var afterIndex = ipIndex + hostIp.Length;
            var after = afterIndex < line.Length ? line[afterIndex] : ' ';
            if (char.IsDigit(before) || char.IsDigit(after) || after == '.')
                continue;

            var match = Regex.Match(line,
                @"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b");
            if (!match.Success)
                continue;
            var mac = match.Value.Replace('-', ':').ToLowerInvariant();
            if (mac is "ff:ff:ff:ff:ff:ff" or "00:00:00:00:00:00")
                continue;
            return mac;
        }
        return null;
    }

    /// <summary>Slå MAC op via systemets arp-kommando. Null ved enhver fejl.</summary>
    public static async Task<string?> LookupAsync(string hostIp,
        CancellationToken ct = default)
    {
        if (!PrivateIp.IsPrivate(hostIp))
            return null;
        try
        {
            var psi = new ProcessStartInfo("arp", "-a")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null)
                return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return ParseArpTable(output, hostIp);
        }
        catch (Exception)
        {
            // MAC-opslag er bedst-muligt; WOL uden MAC melder selv fra på dansk.
            return null;
        }
    }
}
