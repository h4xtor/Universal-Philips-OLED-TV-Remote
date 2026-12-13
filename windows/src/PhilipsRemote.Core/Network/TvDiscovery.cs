using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PhilipsRemote.Core.Network;

/// <summary>
/// Et Philips-TV fundet på det lokale netværk. Kun værten (privat
/// LAN-adresse) bruges videre — ingen andre oplysninger gemmes eller
/// sendes nogen steder. Name/Model er sat, når TV'et er verificeret via
/// JointSpace /system; ellers er det kun set via SSDP.
/// </summary>
public sealed record DiscoveredTv(string Host, string Location, string? Server,
                                  string? Name = null, string? Model = null)
{
    /// <summary>True, når TV'et har svaret på JointSpace /system som Philips.</summary>
    public bool Verified => Name is not null || Model is not null;
}

/// <summary>
/// Automatisk søgning efter Philips-TV på det lokale netværk, i tre trin:
/// 1) SSDP M-SEARCH til multicast 239.255.255.250:1900 med flere søgemål,
///    sendt fra hver aktiv netværksgrænseflade i flere bursts.
/// 2) Verifikation af kandidater via JointSpace GET /6/system (og /1/system)
///    på port 1925 uden credentials — svaret skal ligne et Philips-TV.
/// 3) Fallback uden multicast: unicast-scan af det lokale subnet på port
///    1925, så TV'et også findes, hvis SSDP er blokeret af firewall/router.
/// Kun private LAN-adresser (RFC1918) accepteres — offentlige afvises altid.
/// Uden et fysisk TV kan den rigtige netværksdel ikke verificeres her;
/// parsing, match, subnet-beregning og /system-identifikation er testet
/// mod fixtures.
/// </summary>
public static class TvDiscovery
{
    private static readonly HttpClient SharedProbeClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public const string MulticastAddress = "239.255.255.250";
    public const int MulticastPort = 1900;
    public const int JointSpacePort = 1925;

    /// <summary>Søgemål til M-SEARCH. Philips-TV svarer typisk som MediaRenderer/DIAL.</summary>
    public static readonly IReadOnlyList<string> SearchTargets = new[]
    {
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:dial-multiscreen-org:device:dial:1",
        "urn:dial-multiscreen-org:service:dial:1",
        "upnp:rootdevice",
        "ssdp:all",
    };

    /// <summary>Byg en M-SEARCH-forespørgsel for det givne søgemål.</summary>
    public static string BuildSearchRequest(string searchTarget, int mx = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchTarget);
        // MAN skal være "ssdp:discover" — en forkert værdi (fx "ns=01") får
        // mange enheder til at ignorere søgningen helt.
        return "M-SEARCH * HTTP/1.1\r\n" +
               $"HOST: {MulticastAddress}:{MulticastPort}\r\n" +
               "MAN: \"ssdp:discover\"\r\n" +
               $"MX: {mx}\r\n" +
               $"ST: {searchTarget}\r\n" +
               "\r\n";
    }

    /// <summary>
    /// Parse ét SSDP-svar. Returnerer TV'et, hvis svaret nævner Philips
    /// (SERVER, USN, ST eller LOCATION-vært) og LOCATION peger på en privat
    /// LAN-adresse — ellers null.
    /// </summary>
    public static DiscoveredTv? ParseResponse(string response) =>
        ParseCandidate(response) is { MentionsPhilips: true } candidate ? candidate.Tv : null;

    /// <summary>En SSDP-kandidat: et svar med privat LOCATION, Philips eller ej.</summary>
    public sealed record SsdpCandidate(DiscoveredTv Tv, bool MentionsPhilips);

    /// <summary>
    /// Parse ét SSDP-svar til en kandidat, også uden Philips-nævnelse —
    /// kandidaten kan bagefter verificeres via JointSpace /system, for
    /// mange Philips-TV nævner ikke "Philips" i SERVER/USN.
    /// </summary>
    public static SsdpCandidate? ParseCandidate(string response)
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
        headers.TryGetValue("ST", out var st);
        var mentionsPhilips = new[] { server, usn, st, uri.Host, location }
            .Any(v => v is not null && v.Contains("philips", StringComparison.OrdinalIgnoreCase));

        return new SsdpCandidate(new DiscoveredTv(uri.Host, location, server), mentionsPhilips);
    }

    /// <summary>
    /// Afgør ud fra et JointSpace /system-svar (JSON), om det er et Philips-TV.
    /// Philips-svaret har name/model plus softwareversion/serialnumber.
    /// Returnerer navn og model, når det er et Philips-TV, ellers (false, …).
    /// </summary>
    public static (bool IsPhilips, string? Name, string? Model) IdentifySystemJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (false, null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, null, null);
            string? Get(string key) =>
                root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
                    ? el.GetString() : null;
            var name = Get("name");
            var model = Get("model");
            var hasIdentity = !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(model);
            // Et Philips /system-svar har model + softwareversion (+ typisk
            // serialnumber). En tilfældig enhed med name+serialnumber alene
            // er ikke nok — den skal enten nævne Philips eller have hele
            // Philips-feltsættet.
            var mentionsPhilips = json.Contains("philips", StringComparison.OrdinalIgnoreCase);
            var hasPhilipsFields =
                Get("model") is not null && Get("softwareversion") is not null &&
                (Get("serialnumber") is not null || name is not null);
            return (hasIdentity && (mentionsPhilips || hasPhilipsFields), name, model);
        }
        catch (JsonException)
        {
            return (false, null, null);
        }
    }

    /// <summary>
    /// Alle brugbare værtsadresser i subnettet omkring <paramref name="ip"/>.
    /// Bredere net end /24 begrænses til /24-blokken omkring egen adresse,
    /// så et scan højst rammer 254 værter. Egen adresse udelades.
    /// </summary>
    public static IReadOnlyList<IPAddress> SubnetHosts(IPAddress ip, IPAddress mask)
    {
        var ipBytes = ip.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4)
            return Array.Empty<IPAddress>();

        // Mindst /24: sæt de sidste 8 bit i masken til 0, hvis nettet er bredere.
        var prefix = maskBytes.Sum(b => System.Numerics.BitOperations.PopCount((uint)b));
        if (prefix < 24)
            maskBytes = new byte[] { 255, 255, 255, 0 };

        uint ToUInt(byte[] b) => ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        var network = ToUInt(ipBytes) & ToUInt(maskBytes);
        var broadcast = network | ~ToUInt(maskBytes);
        var own = ToUInt(ipBytes);

        var hosts = new List<IPAddress>();
        for (var addr = network + 1; addr < broadcast && hosts.Count < 1024; addr++)
        {
            if (addr == own) continue;
            hosts.Add(new IPAddress(new[]
            {
                (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr,
            }));
        }
        return hosts;
    }

    /// <summary>
    /// Maskinens egne private IPv4-subnets (adresse + maske) på aktive
    /// grænseflader — grundlaget for både SSDP-afsendelse og subnet-scan.
    /// </summary>
    public static IReadOnlyList<(IPAddress Address, IPAddress Mask)> LocalSubnets()
    {
        var subnets = new List<(IPAddress Address, IPAddress Mask, bool HasGateway)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var properties = nic.GetIPProperties();
            // Grænseflader med gateway er det rigtige hjemmenetværk;
            // virtuelle kort (Hyper-V/VPN) uden gateway scannes sidst.
            var hasGateway = properties.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (!PrivateIp.IsPrivate(unicast.Address.ToString())) continue;
                if (unicast.IPv4Mask is null) continue;
                subnets.Add((unicast.Address, unicast.IPv4Mask, hasGateway));
            }
        }
        return subnets
            .OrderByDescending(s => s.HasGateway)
            .Select(s => (s.Address, s.Mask))
            .ToList();
    }

    /// <summary>
    /// Søg efter Philips-TV på netværket: SSDP først, så verifikation via
    /// JointSpace, og til sidst subnet-scan som fallback. Verificerede TV
    /// returneres først. <paramref name="progress"/> får danske
    /// statusbeskeder undervejs. <paramref name="target"/> er kun til test:
    /// M-SEARCH sendes direkte til det endpoint, og subnet-scan springes over.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredTv>> DiscoverAsync(
        TimeSpan timeout,
        IProgress<string>? progress = null,
        IPEndPoint? target = null,
        CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var token = cts.Token;

        progress?.Report("Søger efter TV på netværket (SSDP) …");
        var candidates = await SsdpSearchAsync(
            TimeSpan.FromSeconds(Math.Clamp(timeout.TotalSeconds * 0.35, 2, 6)),
            target, token).ConfigureAwait(false);

        // Philips-nævnende kandidater først, derefter resten.
        var ordered = candidates.OrderByDescending(c => c.MentionsPhilips).ToList();
        var verified = new List<DiscoveredTv>();
        var unverifiedPhilips = new List<DiscoveredTv>();

        if (ordered.Count > 0)
            progress?.Report($"Fandt {ordered.Count} enhed(er) via SSDP — verificerer mod TV'et …");
        foreach (var candidate in ordered)
        {
            // Alle Philips-nævnende kandidater verificeres (der kan være
            // flere TV på netværket — UI'et vælger det gemte først).
            // Øvrige enheder probes kun, indtil ét TV er verificeret.
            if (verified.Count > 0 && !candidate.MentionsPhilips)
                continue;
            var probe = await ProbeSystemAsync(candidate.Tv.Host, null, token).ConfigureAwait(false);
            if (probe.IsPhilips)
                verified.Add(candidate.Tv with { Name = probe.Name, Model = probe.Model });
            else if (candidate.MentionsPhilips)
                unverifiedPhilips.Add(candidate.Tv);
        }
        if (verified.Count > 0) return verified;

        // Fallback: unicast-scan af subnettet. Virker også, når multicast
        // er blokeret af firewall eller router.
        if (target is null && !token.IsCancellationRequested)
        {
            progress?.Report("Intet svar via SSDP — scanner det lokale netværk …");
            var scanned = await SubnetScanAsync(progress, token).ConfigureAwait(false);
            if (scanned.Count > 0) return scanned;
        }

        // SSDP så et Philips-TV, men det svarede ikke på /system (fx dyb
        // standby): returnér det alligevel, så app'en kan prøve at forbinde.
        return unverifiedPhilips;
    }

    /// <summary>
    /// Spørg en vært, om den er et Philips-TV, via JointSpace /6/system og
    /// /1/system på port 1925 (uden credentials). Handler kan injiceres i test.
    /// </summary>
    public static async Task<(bool IsPhilips, string? Name, string? Model)> ProbeSystemAsync(
        string host, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (!PrivateIp.IsPrivate(host)) return (false, null, null);
        // Delt klient til subnet-scan (hundreder af værter): én HttpClient
        // pr. vært udtømmer sockets. Timeout sættes pr. request i stedet.
        using var owned = handler is null ? null : new HttpClient(handler);
        var http = owned ?? SharedProbeClient;
        foreach (var path in new[] { "/6/system", "/1/system" })
        {
            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestTimeout.CancelAfter(TimeSpan.FromMilliseconds(900));
                using var response = await http.GetAsync(
                    $"http://{host}:{JointSpacePort}{path}", requestTimeout.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var json = await response.Content.ReadAsStringAsync(requestTimeout.Token)
                    .ConfigureAwait(false);
                var identified = IdentifySystemJson(json);
                if (identified.IsPhilips) return identified;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Lukket port, timeout eller ikke-HTTP: ikke et Philips-TV her.
            }
        }
        return (false, null, null);
    }

    // SSDP: send M-SEARCH fra hver lokal grænseflade i flere bursts og saml
    // unikke kandidater (pr. vært) indtil timeout.
    private static async Task<IReadOnlyList<SsdpCandidate>> SsdpSearchAsync(
        TimeSpan timeout, IPEndPoint? target, CancellationToken ct)
    {
        var found = new Dictionary<string, SsdpCandidate>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var token = cts.Token;

        var localAddresses = target is not null
            ? new List<IPAddress> { IPAddress.Any }
            : LocalSubnets().Select(s => s.Address).Distinct().ToList();
        if (localAddresses.Count == 0)
            localAddresses.Add(IPAddress.Any);

        var destination = target ?? new IPEndPoint(IPAddress.Parse(MulticastAddress), MulticastPort);
        var clients = new List<UdpClient>();
        try
        {
            foreach (var local in localAddresses)
            {
                try
                {
                    var client = new UdpClient(new IPEndPoint(local, 0));
                    client.Client.SetSocketOption(
                        SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    if (target is null && !local.Equals(IPAddress.Any))
                    {
                        // Send multicast ud ad netop denne grænseflade — ellers
                        // vælger Windows selv, og det kan være den forkerte
                        // (fx VPN eller virtuelt netkort).
                        client.Client.SetSocketOption(
                            SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                            local.GetAddressBytes());
                    }
                    DisableUdpConnReset(client);
                    clients.Add(client);
                }
                catch (SocketException)
                {
                    // Grænsefladen kan ikke bruges — prøv de øvrige.
                }
            }
            if (clients.Count == 0) return found.Values.ToList();

            // Afsendelse: 3 bursts med alle søgemål, så et enkelt tabt
            // UDP-pakke ikke afgør resultatet.
            var sendTask = Task.Run(async () =>
            {
                for (var burst = 0; burst < 3 && !token.IsCancellationRequested; burst++)
                {
                    foreach (var client in clients)
                    foreach (var searchTarget in SearchTargets)
                    {
                        try
                        {
                            var request = Encoding.UTF8.GetBytes(
                                BuildSearchRequest(searchTarget, mx: 1));
                            await client.SendAsync(request, destination, token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception) when (!token.IsCancellationRequested)
                        {
                            // UDP blokeret på denne grænseflade — fortsæt med resten.
                        }
                    }
                    try { await Task.Delay(700, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }, token);

            var receiveTasks = clients.Select(async client =>
            {
                while (!token.IsCancellationRequested)
                {
                    UdpReceiveResult result;
                    try
                    {
                        result = await client.ReceiveAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (SocketException)
                    {
                        // ICMP "port unreachable" og lignende — fortsæt til timeout.
                        await Task.Delay(50).ConfigureAwait(false);
                        continue;
                    }
                    var text = Encoding.UTF8.GetString(result.Buffer);
                    if (ParseCandidate(text) is { } candidate)
                    {
                        lock (found)
                        {
                            if (!found.TryGetValue(candidate.Tv.Host, out var existing) ||
                                (candidate.MentionsPhilips && !existing.MentionsPhilips))
                                found[candidate.Tv.Host] = candidate;
                        }
                    }
                }
            }).ToList();

            try { await Task.WhenAll(receiveTasks.Append(sendTask)).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* timeout — returnér det fundne */ }
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }

        return found.Values.ToList();
    }

    // Unicast-scan: spørg hver vært i subnettet på port 1925, om den er et
    // Philips-TV. Parallel med loft, så et /24 er gennemgået på få sekunder.
    private static async Task<IReadOnlyList<DiscoveredTv>> SubnetScanAsync(
        IProgress<string>? progress, CancellationToken ct)
    {
        var hosts = LocalSubnets()
            .Take(2)
            .SelectMany(s => SubnetHosts(s.Address, s.Mask))
            .Distinct()
            .ToList();
        if (hosts.Count == 0) return Array.Empty<DiscoveredTv>();

        var found = new List<DiscoveredTv>();
        using var gate = new SemaphoreSlim(64);
        var scanned = 0;
        var tasks = hosts.Select(async host =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var probe = await ProbeSystemAsync(host.ToString(), null, ct)
                    .ConfigureAwait(false);
                if (probe.IsPhilips)
                {
                    lock (found)
                        found.Add(new DiscoveredTv(
                            host.ToString(),
                            $"http://{host}:{JointSpacePort}/6/system",
                            null, probe.Name, probe.Model));
                }
            }
            catch (OperationCanceledException) { /* timeout udefra */ }
            finally
            {
                gate.Release();
                var done = Interlocked.Increment(ref scanned);
                if (done % 64 == 0)
                    progress?.Report($"Scanner det lokale netværk … ({done}/{hosts.Count})");
            }
        }).ToList();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* returnér det fundne indtil nu */ }
        return found;
    }

    // På Windows får en UDP-socket ellers en SocketException ved næste
    // modtagelse, når en tidligere afsendelse gav ICMP "port unreachable".
    private static void DisableUdpConnReset(UdpClient client)
    {
        try
        {
            const int SioUdpConnReset = -1744830452; // SIO_UDP_CONNRESET
            client.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch (Exception)
        {
            // Kun Windows; ignorér på andre platforme.
        }
    }
}
