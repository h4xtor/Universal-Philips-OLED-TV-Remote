using System.Text.Json;

namespace PhilipsRemote.Core.Config;

/// <summary>
/// Lokal konfiguration for TV-forbindelsen.
/// Værdier kommer ALDRIG fra repoet: de læses fra miljøvariabler eller fra
/// appsettings.local.json (dækket af .gitignore). Kun eksempel-filen med
/// pladsholdere (appsettings.example.json) committes.
/// </summary>
public sealed record TvConfig(string Host, string? MacAddress, string? Username, string? AuthKey)
{
    public const string EnvHost = "PHILIPS_TV_HOST";
    public const string EnvMac = "PHILIPS_TV_MAC";
    public const string EnvUser = "PHILIPS_TV_USER";
    public const string EnvAuthKey = "PHILIPS_TV_AUTHKEY";

    public bool HasCredentials => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(AuthKey);

    /// <summary>Indlæs konfiguration: miljøvariabler vinder over appsettings.local.json.</summary>
    public static TvConfig Load(string? baseDirectory = null)
    {
        string? host = Environment.GetEnvironmentVariable(EnvHost);
        string? mac = Environment.GetEnvironmentVariable(EnvMac);
        string? user = Environment.GetEnvironmentVariable(EnvUser);
        string? key = Environment.GetEnvironmentVariable(EnvAuthKey);

        var dir = baseDirectory ?? AppContext.BaseDirectory;
        var file = Path.Combine(dir, "appsettings.local.json");
        if (File.Exists(file))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            host ??= Get(root, "TvHost");
            mac ??= Get(root, "TvMac");
            user ??= Get(root, "TvUser");
            key ??= Get(root, "TvAuthKey");
        }

        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException(
                $"TV-adresse mangler. Sæt {EnvHost} eller udfyld appsettings.local.json (se appsettings.example.json).");

        Network.PrivateIp.EnsurePrivate(host);
        return new TvConfig(host, mac, user, key);
    }

    private static string? Get(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
