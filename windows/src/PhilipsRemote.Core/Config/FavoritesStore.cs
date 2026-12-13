using System.Text.Json;

namespace PhilipsRemote.Core.Config;

/// <summary>
/// Lokale kanalfavoritter: et sæt af ccid'er gemt i en JSON-fil på brugerens
/// egen maskine (aldrig i repoet med reelle data — kun strukturen deles).
/// </summary>
public sealed class FavoritesStore
{
    private readonly string _file;
    private readonly HashSet<int> _favorites;

    public FavoritesStore(string file)
    {
        _file = file;
        _favorites = Load(file);
    }

    public IReadOnlySet<int> Favorites => _favorites;
    public bool IsFavorite(int ccid) => _favorites.Contains(ccid);

    public void Toggle(int ccid)
    {
        if (!_favorites.Add(ccid)) _favorites.Remove(ccid);
        Save();
    }

    public void Set(int ccid, bool favorite)
    {
        if (favorite) _favorites.Add(ccid); else _favorites.Remove(ccid);
        Save();
    }

    private static HashSet<int> Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return new HashSet<int>();
            return JsonSerializer.Deserialize<List<int>>(File.ReadAllText(file)) is { } list
                ? new HashSet<int>(list)
                : new HashSet<int>();
        }
        catch (Exception ex) when (ex is JsonException or IOException
                                   or UnauthorizedAccessException)
        {
            return new HashSet<int>();
        }
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_favorites.OrderBy(x => x)));
        File.Move(temp, _file, overwrite: true);
    }
}
