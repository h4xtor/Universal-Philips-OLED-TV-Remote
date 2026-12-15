using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.Models;
using PhilipsRemote.Core.Network;

namespace PhilipsRemote.Core.JointSpace;

/// <summary>
/// TV'et svarer, men app'en er ikke parret (ingen credentials, eller de
/// gemte credentials blev afvist med 401). Beskeden er venlig dansk tekst
/// til UI'et — TV'ets rå HTML-fejlside vises aldrig.
/// </summary>
public sealed class TvNotPairedException : Exception
{
    public TvNotPairedException(bool credentialsRejected)
        : base(credentialsRejected
            ? "TV'et afviste de gemte legitimationsoplysninger — par TV'et igen med PAR TV og indtast PIN-koden, der vises på TV-skærmen."
            : "TV fundet, men ikke parret endnu — tryk PAR TV og indtast PIN-koden, der vises på TV-skærmen.")
    {
        CredentialsRejected = credentialsRejected;
    }

    /// <summary>True hvis gemte credentials blev afvist; false hvis der ingen er endnu.</summary>
    public bool CredentialsRejected { get; }
}

/// <summary>
/// Klient til Philips JointSpace v6, porteret fra Android-appens PhilipsApi.
/// - GET /6/system går via HTTP port 1925 uden credentials.
/// - Alt andet går via HTTPS port 1926 med HTTP Digest (efter PIN-parring).
/// Et HttpMessageHandler kan injiceres — simulatoren bruger det til test uden TV.
/// </summary>
public sealed class JointSpaceClient : IDisposable
{
    private readonly TvConfig _config;
    private readonly HttpClient _http;
    private readonly Action<string>? _onFirstUse;
    private string? _pinnedFingerprint;

    // TV'et bryder sig ikke om parallelle kald eller meget hurtige
    // gentagelser (D-pad holdt nede): kald serialiseres og paces som i
    // referenceklienten (mindst 120 ms mellem requests).
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _minRequestInterval;
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;
    private int _apiVersion = 6;

    /// <summary>
    /// Sikre kald (HTTPS 1926) går gennem TOFU-pinning, medmindre en handler
    /// injiceres (simulatoren/test): TV'ets selvsignerede certifikat accepteres
    /// kun, hvis fingeraftrykket matcher den gemte pin — eller pinner ved
    /// første forbindelse, hvor fingeraftrykket gemmes via onFirstUse.
    /// </summary>
    public JointSpaceClient(TvConfig config, HttpMessageHandler? handler = null,
        TimeSpan? minRequestInterval = null)
        : this(config, onFirstUse: null, handler, minRequestInterval)
    {
    }

    public JointSpaceClient(TvConfig config, Action<string>? onFirstUse,
        HttpMessageHandler? handler = null, TimeSpan? minRequestInterval = null)
    {
        PrivateIp.EnsurePrivate(config.Host);
        _config = config;
        MacAddress = config.MacAddress;
        _onFirstUse = onFirstUse;
        _minRequestInterval = minRequestInterval ?? TimeSpan.FromMilliseconds(120);
        _http = new HttpClient(handler ?? TofuPinning.CreateHandler(
            () => PinnedFingerprint,
            fp => { _pinnedFingerprint = fp; _onFirstUse?.Invoke(fp); }))
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
    }

    /// <summary>
    /// Fingeraftrykket af TV'ets certifikat: det, der blev pinnet ved første
    /// forbindelse i denne klient, ellers det gemte fra konfigurationen.
    /// </summary>
    public string? PinnedFingerprint => _pinnedFingerprint ?? _config.PinnedFingerprint;

    public string Host => _config.Host;

    /// <summary>MAC til Wake-on-LAN; kan sættes efter ARP-opslag.</summary>
    public string? MacAddress { get; set; }

    /// <summary>JointSpace API-version (fra /system; 6 indtil andet er set).</summary>
    public int ApiVersion => _apiVersion;

    private string PlainBase => $"http://{_config.Host}:1925/{_apiVersion}/";
    private string SecureBase => $"https://{_config.Host}:1926/{_apiVersion}/";

    // ---------- System / probe ----------

    public async Task<SystemInfo> GetSystemAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, PlainBase, "system", null, useDigest: false, ct);
        // TV'et oplyser selv sin API-version; brug den til efterfølgende kald.
        var major = Int(json?["api_version"] as JsonObject, "Major");
        if (major is > 0) _apiVersion = major.Value;
        return new SystemInfo(
            Str(json, "name"), Str(json, "model"), Str(json, "serialnumber"),
            Str(json, "softwareversion"), major);
    }

    // ---------- Strøm ----------

    /// <summary>true = tændt, false = standby, null = TV'et oplyste det ikke.</summary>
    public async Task<bool?> GetPowerStateAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "powerstate", null, useDigest: true, ct);
        return Str(json, "powerstate") switch
        {
            "On" => true,
            "Standby" => false,
            _ => null
        };
    }

    /// <summary>Tænd eller sæt i standby via powerstate (ikke Standby-tasten).</summary>
    public Task SetPowerStateAsync(bool on, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "powerstate",
            new JsonObject { ["powerstate"] = on ? "On" : "Standby" }, useDigest: true, ct);

    /// <summary>Probe til efter Wake-on-LAN: true hvis TV'et svarer på system.</summary>
    public async Task<bool> ProbeAsync(int attempts = 4, CancellationToken ct = default)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                var info = await GetSystemAsync(ct);
                if (info.IsReachable) return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // TV ikke vågent endnu — prøv igen.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timeout på ét forsøg — prøv igen.
            }
            if (i < attempts - 1)
                await Task.Delay(800, ct);
        }
        return false;
    }

    // ---------- Taster / lyd / kanal ----------

    public Task SendKeyAsync(string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            !key.All(c => char.IsLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("Ugyldig fjernbetjeningskommando.", nameof(key));
        return SendAsync(HttpMethod.Post, SecureBase, "input/key",
            new JsonObject { ["key"] = key }, useDigest: true, ct);
    }

    public async Task<VolumeState> GetVolumeAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "audio/volume", null, useDigest: true, ct);
        return new VolumeState(
            Int(json, "current") ?? 0,
            Bool(json, "muted") ?? false,
            Int(json, "min"), Int(json, "max"));
    }

    /// <summary>
    /// Sæt lydstyrke som referenceklienten: hent aktuel tilstand først,
    /// klem til TV'ets eget min/max (typisk 0–60, ikke 0–100), og send
    /// altid både current og muted — TV'et afviser/ignorerer ellers.
    /// </summary>
    public async Task<VolumeState> SetVolumeAsync(int current, bool? muted = null,
        CancellationToken ct = default)
    {
        var state = await GetVolumeAsync(ct);
        var target = Math.Clamp(current, state.Min ?? 0, state.Max ?? 100);
        var targetMuted = muted ?? state.Muted;
        await SendAsync(HttpMethod.Post, SecureBase, "audio/volume",
            new JsonObject { ["current"] = target, ["muted"] = targetMuted },
            useDigest: true, ct);
        return state with { Current = target, Muted = targetMuted };
    }

    public async Task<VolumeState> SetMutedAsync(bool muted, CancellationToken ct = default)
    {
        var state = await GetVolumeAsync(ct);
        await SendAsync(HttpMethod.Post, SecureBase, "audio/volume",
            new JsonObject { ["current"] = state.Current, ["muted"] = muted },
            useDigest: true, ct);
        return state with { Muted = muted };
    }

    public async Task<Channel?> GetCurrentChannelAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "activities/tv", null, useDigest: true, ct);
        var channel = json?["channel"] as JsonObject;
        // Ved HDMI/app-kilde er channel tom eller uden ccid: ingen live-kanal.
        if (channel is null || Int(channel, "ccid") is not > 0) return null;
        var listId = Str(json?["channelList"] as JsonObject, "id") ?? "all";
        return new Channel(
            Int(channel, "ccid")!.Value,
            Int(channel, "preset") ?? 0,
            Str(channel, "name") ?? "",
            listId);
    }

    public async Task<IReadOnlyList<Channel>> GetChannelsAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase,
            "channeldb/tv/channelLists/all", null, useDigest: true, ct);
        var result = new List<Channel>();

        void AddFrom(JsonArray? channels, string listId)
        {
            if (channels is null) return;
            foreach (var node in channels)
            {
                if (node is not JsonObject o) continue;
                if (Int(o, "ccid") is not > 0) continue;
                var name = Str(o, "name")?.Trim();
                result.Add(new Channel(
                    Int(o, "ccid")!.Value,
                    Int(o, "preset") ?? 0,
                    string.IsNullOrEmpty(name) ? $"Kanal {Int(o, "ccid")}" : name,
                    Str(o, "listId") ?? listId));
            }
        }

        if (json?["channelLists"] is JsonArray lists)
        {
            foreach (var node in lists)
            {
                if (node is not JsonObject list) continue;
                AddFrom(list["channels"] as JsonArray, Str(list, "id") ?? "all");
                AddFrom(list["Channel"] as JsonArray, Str(list, "id") ?? "all");
            }
        }
        AddFrom(json?["channels"] as JsonArray, "all");
        // Det rigtige TV svarer med en top-level "Channel"-liste (stort C)
        // og list-id i "id" — verificeret mod Lennarts egen app-logik.
        AddFrom(json?["Channel"] as JsonArray, Str(json, "id") ?? "all");

        return result
            .GroupBy(c => c.Ccid)
            .Select(g => g.First())
            .OrderBy(c => c.Preset <= 0 ? int.MaxValue : c.Preset)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public Task TuneChannelAsync(Channel channel, CancellationToken ct = default)
    {
        if (channel.Ccid <= 0)
            throw new ArgumentException(
                "Kanalen har ingen TV-ccid og kan ikke stilles ind direkte.", nameof(channel));
        return SendAsync(HttpMethod.Post, SecureBase, "activities/tv",
            new JsonObject
            {
                ["channelList"] = new JsonObject { ["id"] = channel.ListId },
                ["channel"] = new JsonObject { ["ccid"] = channel.Ccid }
            }, useDigest: true, ct);
    }

    // ---------- Apps / kilder ----------

    public async Task<IReadOnlyList<TvApplication>> GetApplicationsAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "applications", null, useDigest: true, ct);
        var result = new List<TvApplication>();
        if (json?["applications"] is JsonArray apps)
        {
            var i = 0;
            foreach (var node in apps)
            {
                i++;
                if (node is not JsonObject o || o["intent"] is not JsonObject) continue;
                var label = Str(o, "label")?.Trim();
                result.Add(new TvApplication(
                    Str(o, "id") ?? $"app{i}",
                    string.IsNullOrEmpty(label) ? $"App {i}" : label,
                    o["intent"]?.ToJsonString()));
            }
        }
        return result.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public Task LaunchApplicationAsync(TvApplication app, CancellationToken ct = default)
    {
        JsonObject? intent = null;
        if (!string.IsNullOrWhiteSpace(app.IntentJson))
        {
            try { intent = JsonNode.Parse(app.IntentJson) as JsonObject; }
            catch (System.Text.Json.JsonException) { intent = null; }
        }
        if (intent is null)
            throw new InvalidOperationException(
                $"{app.Label} har ingen startkommando på TV'et og kan ikke startes herfra.");
        return SendAsync(HttpMethod.Post, SecureBase, "activities/launch",
            new JsonObject { ["intent"] = intent }, useDigest: true, ct);
    }

    /// <summary>Vælg en passthrough-kilde (HDMI 1–4 = HW5–HW8) via SELECTURI-intent.</summary>
    public Task SelectHdmiAsync(int hdmi, CancellationToken ct = default)
    {
        if (hdmi is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(hdmi), "HDMI skal være 1–4.");
        return SelectSourceAsync($"HW{hdmi + 4}", ct);
    }

    /// <summary>Skift til Live TV (kanal-URI).</summary>
    public Task SelectLiveTvAsync(CancellationToken ct = default) =>
        SelectSourceUriAsync("content://android.media.tv/channel", ct);

    private Task SelectSourceAsync(string source, CancellationToken ct) =>
        SelectSourceUriAsync($"content://android.media.tv/passthrough/{source}", ct);

    private Task SelectSourceUriAsync(string uri, CancellationToken ct)
    {
        var intent = new JsonObject
        {
            ["extras"] = new JsonObject { ["uri"] = uri },
            ["action"] = "org.droidtv.playtv.SELECTURI",
            ["component"] = new JsonObject
            {
                ["packageName"] = "org.droidtv.playtv",
                ["className"] = "org.droidtv.playtv.PlayTvActivity"
            }
        };
        return SendAsync(HttpMethod.Post, SecureBase, "activities/launch",
            new JsonObject { ["intent"] = intent }, useDigest: true, ct);
    }

    // ---------- Ambilight ----------

    public async Task<IReadOnlyList<AmbilightStyle>> GetAmbilightStylesAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "ambilight/supportedstyles", null, useDigest: true, ct);
        var result = new List<AmbilightStyle>();
        if (json?["supportedStyles"] is JsonArray styles)
        {
            foreach (var node in styles)
            {
                if (node is not JsonObject o) continue;
                var algorithms = (o["algorithms"] as JsonArray)?
                    .Select(a => a?.GetValue<string>() ?? "")
                    .Where(a => a.Length > 0).ToList() ?? new List<string>();
                result.Add(new AmbilightStyle(Str(o, "styleName") ?? "", algorithms));
            }
        }
        return result;
    }

    public async Task<AmbilightConfiguration> GetAmbilightConfigurationAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "ambilight/currentconfiguration", null, useDigest: true, ct);
        return new AmbilightConfiguration(Str(json, "styleName"), Str(json, "menuSetting"), Bool(json, "isExpert") ?? false);
    }

    public Task SetAmbilightStyleAsync(string styleName, string menuSetting, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "ambilight/currentconfiguration",
            new JsonObject { ["styleName"] = styleName, ["isExpert"] = false, ["menuSetting"] = menuSetting },
            useDigest: true, ct);

    public Task SetAmbilightPowerAsync(bool on, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "ambilight/power",
            new JsonObject { ["power"] = on ? "On" : "Off" }, useDigest: true, ct);

    /// <summary>true = Ambilight tændt, false = slukket, null = ikke oplyst.</summary>
    public async Task<bool?> GetAmbilightPowerAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "ambilight/power", null,
            useDigest: true, ct);
        return Str(json, "power") switch
        {
            "On" => true,
            "Off" => false,
            _ => null
        };
    }

    // ---------- Wake-on-LAN ----------

    /// <summary>Send WOL og prob derefter, om TV'et vågnede. Kræver MAC i lokal konfiguration.</summary>
    public async Task<bool> WakeAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(MacAddress))
            throw new InvalidOperationException(
                "TV'ets MAC-adresse kendes ikke endnu, så Wake-on-LAN kan ikke sendes. " +
                "Forbind til TV'et, mens det er tændt, så findes MAC-adressen automatisk.");
        await WakeOnLan.SendAsync(MacAddress, _config.Host, ct);
        return await ProbeAsync(ct: ct);
    }

    // ---------- Transport ----------

    internal async Task<JsonObject?> SendRawAsync(
        HttpMethod method, bool secure, string path, JsonObject? body, bool useDigest, CancellationToken ct) =>
        await SendAsync(method, secure ? SecureBase : PlainBase, path, body, useDigest, ct);

    private async Task<JsonObject?> SendAsync(
        HttpMethod method, string baseUrl, string path, JsonObject? body, bool useDigest, CancellationToken ct)
    {
        // Autentificerede kald uden credentials kan kun give 401 fra TV'et.
        // Sig det venligt med det samme i stedet for at vise TV'ets fejlside.
        if (useDigest && !_config.HasCredentials)
            throw new TvNotPairedException(credentialsRejected: false);

        var uri = new Uri(baseUrl + path);

        HttpRequestMessage Build(string? authorization)
        {
            var req = new HttpRequestMessage(method, uri);
            if (body is not null)
                req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            if (authorization is not null)
                req.Headers.TryAddWithoutValidation("Authorization", authorization);
            return req;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var wait = _lastRequestAt + _minRequestInterval - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);

            using var first = Build(null);
            using var response = await SendHttpAsync(first, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized && useDigest && _config.HasCredentials)
            {
                var challengeHeader = response.Headers.WwwAuthenticate.FirstOrDefault()?.ToString();
                if (challengeHeader is null)
                    throw new TvNotPairedException(credentialsRejected: true);
                DigestAuth.Challenge challenge;
                try
                {
                    challenge = DigestAuth.ParseChallenge(challengeHeader);
                }
                catch (FormatException)
                {
                    throw new TvNotPairedException(credentialsRejected: true);
                }
                var authorization = DigestAuth.BuildAuthorizationHeader(
                    challenge, _config.Username!, _config.AuthKey!,
                    method.Method, uri.AbsolutePath);
                using var second = Build(authorization);
                using var retry = await SendHttpAsync(second, ct);
                return await ReadJsonAsync(retry, path, ct);
            }

            return await ReadJsonAsync(response, path, ct);
        }
        finally
        {
            _lastRequestAt = DateTimeOffset.UtcNow;
            _gate.Release();
        }
    }

    /// <summary>
    /// Send med dansk fejlbesked: netværksfejl og timeout må aldrig nå
    /// UI'et som engelske undtagelser.
    /// </summary>
    private async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage request,
        CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(
                $"TV'et på {_config.Host} svarede ikke i tide. " +
                "Kontrollér, at TV'et er tændt og på samme netværk som computeren.");
        }
        catch (HttpRequestException)
        {
            throw new IOException(
                $"Ingen kontakt til TV'et på {_config.Host}. " +
                "Kontrollér strøm, netværk (samme LAN/Wi-Fi) og IP-adresse.");
        }
    }

    private async Task<JsonObject?> ReadJsonAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new TvNotPairedException(credentialsRejected: _config.HasCredentials);
        if (!response.IsSuccessStatusCode)
        {
            // TV'ets fejlside (HTML, engelsk) vises aldrig råt i UI'et.
            throw new IOException(response.StatusCode == HttpStatusCode.ServiceUnavailable
                ? "TV'et er på standby eller optaget og afviste kommandoen. " +
                  "Tænd TV'et (TÆND eller VÆK (WOL)) og prøv igen."
                : $"TV'et afviste kommandoen ({path}, HTTP {(int)response.StatusCode}). " +
                  "Prøv igen, eller genstart TV'et, hvis det fortsætter.");
        }
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonNode.Parse(text) as JsonObject
                ?? throw new IOException($"TV'et sendte et uventet svarformat fra {path}.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new IOException($"TV'et sendte et ugyldigt svar fra {path}.");
        }
    }

    /// <summary>
    /// TV'et svarer med en hel HTML-fejlside ved fejl. Den må aldrig vises
    /// råt i UI'et: tags fjernes, whitespace samles, og teksten klippes.
    /// </summary>
    internal static string SanitizeErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var noTags = System.Text.RegularExpressions.Regex.Replace(body, "<[^>]*>", " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        var collapsed = System.Text.RegularExpressions.Regex.Replace(decoded, @"\s+", " ").Trim();
        return collapsed.Length <= 180 ? collapsed : collapsed[..180].TrimEnd() + "…";
    }

    private static string? Str(JsonObject? o, string key) =>
        o is not null && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonObject? o, string key)
    {
        if (o is null || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        // TV'et sender preset/ccid som tekst i nogle svar (fx "1").
        if (v.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return parsed;
        return null;
    }

    private static bool? Bool(JsonObject? o, string key) =>
        o is not null && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
