using System.Text.Json;

namespace PhilipsRemote.Core.Config;

/// <summary>
/// Brugerens UI-valg: mini-mode (kompakt vindue) og om TV-guiden vises
/// som tidslinje-gitter (true) eller liste (false).
/// </summary>
public sealed record UiPreferences(bool MiniMode = false, bool GuideGridView = true);

/// <summary>
/// UI-præferencer gemt i en JSON-fil på brugerens egen maskine.
/// Indlæsning er robust: manglende eller beskadiget fil giver defaults
/// og vælter aldrig opstarten; ukendte eller halve felter ignoreres, så
/// en fil fra en nyere/ældre version stadig kan læses. Gemning er
/// atomisk via temp-fil (som FavoritesStore).
/// </summary>
public sealed class UiPreferencesStore
{
    private readonly string _file;
    private readonly object _lock = new();
    private UiPreferences _current;

    public UiPreferencesStore(string file)
    {
        _file = file;
        _current = Load(file);
    }

    /// <summary>De aktuelle præferencer (indlæst ved opstart, opdateret ved Set*).</summary>
    public UiPreferences Current
    {
        get { lock (_lock) return _current; }
    }

    public void SetMiniMode(bool miniMode)
    {
        lock (_lock)
        {
            var previous = _current;
            _current = _current with { MiniMode = miniMode };
            try { Save(); }
            catch { _current = previous; throw; }
        }
    }

    public void SetGuideGridView(bool guideGridView)
    {
        lock (_lock)
        {
            var previous = _current;
            _current = _current with { GuideGridView = guideGridView };
            try { Save(); }
            catch { _current = previous; throw; }
        }
    }

    private static UiPreferences Load(string file)
    {
        var defaults = new UiPreferences();
        try
        {
            if (!File.Exists(file)) return defaults;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return defaults;
            return new UiPreferences(
                MiniMode: GetBool(root, nameof(UiPreferences.MiniMode)) ?? defaults.MiniMode,
                GuideGridView: GetBool(root, nameof(UiPreferences.GuideGridView)) ?? defaults.GuideGridView);
        }
        catch (Exception ex) when (ex is JsonException or IOException
                                   or UnauthorizedAccessException)
        {
            return defaults;
        }
    }

    private static bool? GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) &&
        el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private void Save()
    {
        var dir = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_current,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, _file, overwrite: true);
    }
}
