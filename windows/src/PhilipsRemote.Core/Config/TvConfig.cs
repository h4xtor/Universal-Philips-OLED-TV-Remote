using System.Text.Json;

namespace PhilipsRemote.Core.Config;

/// <summary>
/// Lokal konfiguration for TV-forbindelsen.
/// Værdier kommer ALDRIG fra repoet: de læses fra miljøvariabler eller fra
/// appsettings.local.json (dækket af .gitignore). Kun eksempel-filen med
/// pladsholdere (appsettings.example.json) committes.
/// PinnedFingerprint er SHA-256-fingeraftrykket af TV'ets selvsignerede
/// certifikat (TOFU-pinning): gemmes ved første forbindelse og kræves ved
/// senere forbindelser, indtil det nulstilles eksplicit.
/// </summary>
public sealed record TvConfig(string Host, string? MacAddress, string? Username, string? AuthKey, string? PinnedFingerprint = null)
{
    public const string EnvHost = "PHILIPS_TV_HOST";
    public const string EnvMac = "PHILIPS_TV_MAC";
    public const string EnvUser = "PHILIPS_TV_USER";
    public const string EnvAuthKey = "PHILIPS_TV_AUTHKEY";
    public const string EnvPinnedFingerprint = "PHILIPS_TV_PINNED_FINGERPRINT";

    public bool HasCredentials => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(AuthKey);

    /// <summary>Indlæs konfiguration: miljøvariabler vinder over appsettings.local.json.</summary>
    public static TvConfig Load(string? baseDirectory = null)
    {
        string? host = Environment.GetEnvironmentVariable(EnvHost);
        string? mac = Environment.GetEnvironmentVariable(EnvMac);
        string? user = Environment.GetEnvironmentVariable(EnvUser);
        string? key = Environment.GetEnvironmentVariable(EnvAuthKey);
        string? fingerprint = Environment.GetEnvironmentVariable(EnvPinnedFingerprint);

        // Læs ved siden af app'en først, derefter i LocalApplicationData
        // (derhen gemmes der, hvis app-mappen ikke er skrivbar).
        var dirs = baseDirectory is not null
            ? new[] { baseDirectory }
            : new[] { AppContext.BaseDirectory, LocalAppDataDir };
        foreach (var dir in dirs)
        {
            var file = Path.Combine(dir, "appsettings.local.json");
            if (!File.Exists(file)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            host ??= Get(root, "TvHost");
            mac ??= Get(root, "TvMac");
            user ??= Get(root, "TvUser");
            key ??= Get(root, "TvAuthKey");
            fingerprint ??= Get(root, "TvPinnedFingerprint");
        }

        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException(
                $"TV-adresse mangler. Sæt {EnvHost} eller udfyld appsettings.local.json (se appsettings.example.json).");

        Network.PrivateIp.EnsurePrivate(host);
        return new TvConfig(host, mac, user, key, fingerprint);
    }

    private static string LocalAppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhilipsRemote");

    /// <summary>
    /// Gem konfigurationen i appsettings.local.json ved siden af app'en.
    /// Er app-mappen ikke skrivbar (fx EXE i en beskyttet mappe), gemmes i
    /// LocalApplicationData i stedet, så et fundet TV ikke går tabt.
    /// Filen er lokal og dækket af windows/.gitignore — den committes aldrig.
    /// </summary>
    public void Save(string? baseDirectory = null)
    {
        if (baseDirectory is not null)
        {
            SaveTo(baseDirectory);
            return;
        }
        try
        {
            SaveTo(AppContext.BaseDirectory);
        }
        catch (Exception)
        {
            SaveTo(LocalAppDataDir);
        }
    }

    private void SaveTo(string dir)
    {
        var file = Path.Combine(dir, "appsettings.local.json");
        var values = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(Host)) values["TvHost"] = Host;
        if (!string.IsNullOrWhiteSpace(MacAddress)) values["TvMac"] = MacAddress;
        if (!string.IsNullOrWhiteSpace(Username)) values["TvUser"] = Username;
        if (!string.IsNullOrWhiteSpace(AuthKey)) values["TvAuthKey"] = AuthKey;
        if (!string.IsNullOrWhiteSpace(PinnedFingerprint)) values["TvPinnedFingerprint"] = PinnedFingerprint;
        Directory.CreateDirectory(dir);
        File.WriteAllText(file, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Ny konfiguration med et andet (eller nulstillet) pinned fingeraftryk.</summary>
    public TvConfig WithPinnedFingerprint(string? fingerprint) => this with { PinnedFingerprint = fingerprint };

    private static string? Get(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
