using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// Et Philips-TV fundet på det lokale netværk via SSDP.
/// Kun værten (privat LAN-adresse) bruges videre — ingen andre oplysninger
/// fra svaret gemmes eller sendes nogen steder.
/// </summary>
public sealed record DiscoveredTv(string Host, string Location, string? Server);

/// <summary>
/// Automatisk søgning efter Philips-TV på det lokale netværk (SSDP / UPnP).
/// App'en sender M-SEARCH til multicast-adressen 239.255.255.250:1900 og
/// samler svar indtil timeout. Et svar tæller kun som et Philips-TV, hvis
/// SERVER- eller USN-headeren nævner Philips, og LOCATION peger på en
/// privat LAN-adresse (RFC1918) — offentlige adresser afvises altid.
/// Verifikation mod TV'et sker bagefter via JointSpace (GET /6/system),
/// som er uden credentials; selve discovery'en sender kun M-SEARCH.
/// Uden et fysisk TV kan multicast-svaret fra et rigtigt TV ikke verificeres
/// her — parsing og match er testet; netværksdelen (UDP send/modtag) kan ikke
/// testes på denne VM, da UDP-afsendelse er blokeret på OS-niveau.
/// </summary>
public static class TvDiscovery
{
    public const string MulticastAddress = "239.255.255.250";
    public const int MulticastPort = 1900;

    /// <summary>UPnP-device-typer, der søges efter (Philips-TV svarer som MediaRenderer).</summary>
    public static readonly IReadOnlyList<string> SearchTargets = new[]
    {
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:dial-multiscreen-org:service:dial:1",
    };

    /// <summary>Byg en M-SEARCH-forespørgsel for den givne device-type.</summary>
    public static string BuildSearchRequest(string searchTarget, int mx = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchTarget);
        return "M-SEARCH * HTTP/1.1\r\n" +
               $"HOST: {MulticastAddress}:{MulticastPort}\r\n" +
               "MAN: \"ns=01\"\r\n" +
               $"MX: {mx}\r\n" +
               $"ST: {searchTarget}\r\n" +
               "\r\n";
    }

    /// <summary>
    /// Parse ét SSDP-svar. Returnerer TV'et, hvis svaret er fra et Philips-TV
    /// med en privat LAN-adresse — ellers null (ikke-Philips, manglende eller
    /// ugyldig LOCATION, offentlig adresse eller uparsbart svar).
    /// </summary>
    public static DiscoveredTv? ParseResponse(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in response.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        if (!headers.TryGetValue("LOCATION", out var location) ||
            string.IsNullOrWhiteSpace(location)) return null;
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host)) return null;
        if (!PrivateIp.IsPrivate(uri.Host)) return null;

        headers.TryGetValue("SERVER", out var server);
        headers.TryGetValue("USN", out var usn);
        var mentionsPhilips =
            (server is not null && server.Contains("philips", StringComparison.OrdinalIgnoreCase)) ||
            (usn is not null && usn.Contains("philips", StringComparison.OrdinalIgnoreCase));
        if (!mentionsPhilips) return null;

        return new DiscoveredTv(uri.Host, location, server);
    }

    /// <summary>
    /// Søg efter Philips-TV på netværket i op til <paramref name="timeout"/>.
    /// Sender én M-SEARCH pr. device-type og samler unikke svar (pr. vært).
    /// <paramref name="target"/> er kun til test: sendes M-SEARCH i stedet
    /// direkte til det angivne endpoint (fx en test-svarer på loopback).
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredTv>> DiscoverAsync(
        TimeSpan timeout,
        IPEndPoint? target = null,
        CancellationToken ct = default)
    {
        var found = new Dictionary<string, DiscoveredTv>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var client = new UdpClient(0);
        client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
        var destination = target ?? new IPEndPoint(IPAddress.Parse(MulticastAddress), MulticastPort);

        try
        {
            foreach (var searchTarget in SearchTargets)
            {
                var request = Encoding.UTF8.GetBytes(BuildSearchRequest(searchTarget));
                try
                {
                    await client.SendAsync(request, destination, cts.Token);
                }
                catch (SocketException)
                {
                    // UDP er blokeret på denne maskine (fx sandbox/egress-proxy):
                    // så kan der ikke søges — returnér de TV, der er fundet indtil nu.
                    return found.Values.ToList();
                }
            }

            while (!cts.Token.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Fx ICMP "port unreachable" fra en lukket port — ignorer og fortsæt til timeout.
                    continue;
                }

                var text = Encoding.UTF8.GetString(result.Buffer);
                if (ParseResponse(text) is { } tv)
                    found[tv.Host] = tv;
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout eller annullering — de TV, der er fundet indtil nu, returneres.
        }

        return found.Values.ToList();
    }
}
