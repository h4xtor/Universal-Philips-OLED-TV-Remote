using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PhilipsRemote.Core.Config;

namespace PhilipsRemote.Core.JointSpace;

/// <summary>
/// PIN-parring mod TV'et (pair/request + pair/grant), porteret fra Android-appen.
/// Signaturen er Base64 af hex-strengen af HMAC-SHA1 over "timestamp+PIN" med
/// JointSpace-fællessecret'en fra den eksisterende offentlige kodebase.
/// Efter grant bruges (device-id, auth_key) som Digest-credentials.
/// Parring kan kun verificeres mod et fysisk TV.
/// </summary>
public sealed class Pairing
{
    // JointSpace-fællessecret (Base64), overtaget uændret fra PhilipsApi.java i dette repo.
    private static readonly byte[] PairSecret = Convert.FromBase64String(
        "ZmVay1EQVFOaZhwQ4Kv81ypLAZNczV9sG4KkseXWn1NEk6cXmPKO/MCa9sryslvLCFMnNe4Z4CPXzToowvhHvA==");

    private readonly JointSpaceClient _client;
    private readonly Func<TvConfig, JointSpaceClient> _clientFactory;

    public Pairing(JointSpaceClient client, Func<TvConfig, JointSpaceClient>? clientFactory = null)
    {
        _client = client;
        _clientFactory = clientFactory ?? (cfg => new JointSpaceClient(cfg));
    }

    public sealed record PairSession(string DeviceId, string AuthKey, long Timestamp, int TimeoutSeconds, JsonObject Device);

    public async Task<PairSession> BeginAsync(CancellationToken ct = default)
    {
        var deviceId = NewDeviceId();
        var device = new JsonObject
        {
            ["device_name"] = "Philips Remote (Windows)",
            ["device_os"] = "Windows",
            ["app_id"] = "dk.h4xtor.philipsremote.windows",
            ["app_name"] = "H4XTOR OLED Remote",
            ["type"] = "native",
            ["id"] = deviceId
        };
        var body = new JsonObject
        {
            ["scope"] = new JsonArray("read", "write", "control"),
            ["device"] = device
        };

        JsonObject? result;
        try
        {
            result = await _client.SendRawAsync(HttpMethod.Post, secure: true,
                "pair/request", body, useDigest: false, ct);
        }
        catch (TvNotPairedException)
        {
            throw new IOException("TV'et afviste parringsanmodningen — tjek, at TV'et er tændt, og prøv igen.");
        }
        if (result is null)
            throw new IOException("TV'et svarede tomt på parringsanmodningen — prøv igen.");

        var errorId = Text(result, "error_id");
        var authKey = Text(result, "auth_key") ?? "";
        var timestamp = Number(result, "timestamp") ?? 0;
        if (authKey.Length == 0 || timestamp == 0)
            throw new IOException(
                "TV'et returnerede ingen parringsdata" +
                (errorId is not null ? $" ({errorId})" : "") +
                ". Tjek, at TV'et er tændt og ikke allerede viser en PIN, og prøv igen.");
        var timeout = (int)(Number(result, "timeout") ?? 60);
        return new PairSession(deviceId, authKey, timestamp, timeout, device);
    }

    /// <summary>Afslut parring med den 4-cifrede PIN, der vises på TV'et.</summary>
    public async Task<TvConfig> GrantAsync(PairSession session, string pin, CancellationToken ct = default)
    {
        pin = pin.Trim();
        if (pin.Length != 4 || !pin.All(char.IsDigit))
            throw new ArgumentException("PIN-koden skal bestå af præcis fire cifre.", nameof(pin));

        var signature = ComputeSignature(session.Timestamp, pin);
        var body = new JsonObject
        {
            ["auth"] = new JsonObject
            {
                ["auth_AppId"] = "1",
                ["pin"] = pin,
                ["auth_timestamp"] = session.Timestamp,
                ["auth_signature"] = signature
            },
            ["device"] = session.Device.DeepClone()
        };

        // Grant kaldes med de midlertidige credentials (device-id + auth_key).
        // Certifikatpinnen fra den anonyme klient bæres med, så grant-kaldet
        // bruger samme TOFU-handler som pair/request.
        var grantConfig = new TvConfig(_client.Host, null, session.DeviceId, session.AuthKey,
            _client.PinnedFingerprint);
        using var grantClient = _clientFactory(grantConfig);
        JsonObject? result;
        try
        {
            result = await grantClient.SendRawAsync(HttpMethod.Post, secure: true,
                "pair/grant", body, useDigest: true, ct);
        }
        catch (TvNotPairedException)
        {
            throw new IOException("TV afviste PIN-koden — tjek de 4 cifre på TV-skærmen og prøv igen.");
        }

        var error = Text(result, "error_id") ?? "SUCCESS";
        if (error is not ("SUCCESS" or "SUCCESS_PAIRING"))
            throw new IOException(
                $"TV'et afviste PIN-koden ({error}). Tjek de 4 cifre på TV-skærmen — " +
                "koden udløber hurtigt, så start parringen forfra, hvis den er gammel.");

        return new TvConfig(_client.Host, null, session.DeviceId, session.AuthKey,
            grantClient.PinnedFingerprint ?? grantConfig.PinnedFingerprint);
    }

    /// <summary>Signatur: Base64( hex( HMAC-SHA1(secret, "timestamp+PIN") ) ) — som i Android-appen.</summary>
    public static string ComputeSignature(long timestamp, string pin)
    {
        using var hmac = new HMACSHA1(PairSecret);
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}{pin}"));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(hex));
    }

    private static string NewDeviceId()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return new string(Enumerable.Range(0, 16)
            .Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)])
            .ToArray());
    }

    /// <summary>Tekstfelt, også hvis TV'et sender det som tal (og omvendt nedenfor).</summary>
    private static string? Text(JsonObject? o, string key) =>
        o?[key] is JsonValue v
            ? v.TryGetValue<string>(out var text) ? text : v.ToJsonString().Trim('"')
            : null;

    private static long? Number(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var number)) return number;
        if (v.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed))
            return parsed;
        return null;
    }
}
