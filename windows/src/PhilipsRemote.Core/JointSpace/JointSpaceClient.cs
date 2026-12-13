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

    /// <summary>
    /// Sikre kald (HTTPS 1926) går gennem TOFU-pinning, medmindre en handler
    /// injiceres (simulatoren/test): TV'ets selvsignerede certifikat accepteres
    /// kun, hvis fingeraftrykket matcher den gemte pin — eller pinner ved
    /// første forbindelse, hvor fingeraftrykket gemmes via onFirstUse.
    /// </summary>
    public JointSpaceClient(TvConfig config, HttpMessageHandler? handler = null)
        : this(config, onFirstUse: null, handler)
    {
    }

    public JointSpaceClient(TvConfig config, Action<string>? onFirstUse, HttpMessageHandler? handler = null)
    {
        PrivateIp.EnsurePrivate(config.Host);
        _config = config;
        _onFirstUse = onFirstUse;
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
    private string PlainBase => $"http://{_config.Host}:1925/6/";
    private string SecureBase => $"https://{_config.Host}:1926/6/";

    // ---------- System / probe ----------

    public async Task<SystemInfo> GetSystemAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, PlainBase, "system", null, useDigest: false, ct);
        return new SystemInfo(
            Str(json, "name"), Str(json, "model"), Str(json, "serialnumber"), Str(json, "softwareversion"));
    }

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
            catch (HttpRequestException) { /* TV ikke vågent endnu */ }
            catch (TaskCanceledException) { /* timeout — prøv igen */ }
            await Task.Delay(800, ct);
        }
        return false;
    }

    // ---------- Taster / lyd / kanal ----------

    public Task SendKeyAsync(string key, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "input/key",
            new JsonObject { ["key"] = key }, useDigest: true, ct);

    public async Task<VolumeState> GetVolumeAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "audio/volume", null, useDigest: true, ct);
        return new VolumeState(
            Int(json, "current") ?? 0,
            Bool(json, "muted") ?? false,
            Int(json, "min"), Int(json, "max"));
    }

    public Task SetVolumeAsync(int current, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "audio/volume",
            new JsonObject { ["current"] = Math.Clamp(current, 0, 100) }, useDigest: true, ct);

    public Task SetMutedAsync(bool muted, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "audio/volume",
            new JsonObject { ["muted"] = muted }, useDigest: true, ct);

    public async Task<Channel?> GetCurrentChannelAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SecureBase, "activities/tv", null, useDigest: true, ct);
        var channel = json?["channel"] as JsonObject;
        if (channel is null) return null;
        var listId = (json?["channelList"] as JsonObject)?["id"]?.GetValue<string>() ?? "all";
        return new Channel(
            Int(channel, "ccid") ?? 0,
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
                result.Add(new Channel(
                    Int(o, "ccid") ?? 0,
                    Int(o, "preset") ?? 0,
                    Str(o, "name") ?? "",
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

    public Task TuneChannelAsync(Channel channel, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, SecureBase, "activities/tv",
            new JsonObject
            {
                ["channelList"] = new JsonObject { ["id"] = channel.ListId },
                ["channel"] = new JsonObject { ["ccid"] = channel.Ccid }
            }, useDigest: true, ct);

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
                if (node is not JsonObject o || o["intent"] is null) continue;
                result.Add(new TvApplication(
                    Str(o, "id") ?? $"app{i}",
                    Str(o, "label") ?? $"App {i}",
                    o["intent"]?.ToJsonString()));
            }
        }
        return result.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public Task LaunchApplicationAsync(TvApplication app, CancellationToken ct = default)
    {
        var intent = app.IntentJson is null ? new JsonObject() : JsonNode.Parse(app.IntentJson) as JsonObject ?? new JsonObject();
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

    // ---------- Wake-on-LAN ----------

    /// <summary>Send WOL og prob derefter, om TV'et vågnede. Kræver MAC i lokal konfiguration.</summary>
    public async Task<bool> WakeAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_config.MacAddress))
            throw new InvalidOperationException("MAC-adresse mangler i lokal konfiguration — Wake-on-LAN kan ikke sendes.");
        await WakeOnLan.SendAsync(_config.MacAddress, _config.Host, ct);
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

        using var first = Build(null);
        using var response = await _http.SendAsync(first, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized && useDigest && _config.HasCredentials)
        {
            var challengeHeader = response.Headers.WwwAuthenticate.FirstOrDefault()?.ToString();
            if (challengeHeader is null)
                throw new TvNotPairedException(credentialsRejected: true);
            var challenge = DigestAuth.ParseChallenge(challengeHeader);
            var authorization = DigestAuth.BuildAuthorizationHeader(
                challenge, _config.Username!, _config.AuthKey!,
                method.Method, uri.AbsolutePath);
            using var second = Build(authorization);
            using var retry = await _http.SendAsync(second, ct);
            return await ReadJsonAsync(retry, path, ct);
        }

        return await ReadJsonAsync(response, path, ct);
    }

    private async Task<JsonObject?> ReadJsonAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new TvNotPairedException(credentialsRejected: _config.HasCredentials);
        if (!response.IsSuccessStatusCode)
        {
            var detail = SanitizeErrorBody(text);
            throw new HttpRequestException(
                $"JointSpace '{path}' fejlede: {(int)response.StatusCode} {response.ReasonPhrase}" +
                (detail.Length > 0 ? $" — {detail}" : ""));
        }
        if (string.IsNullOrWhiteSpace(text)) return null;
        return JsonNode.Parse(text) as JsonObject;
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

    public void Dispose() => _http.Dispose();
}
