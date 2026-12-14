using System.Text.Json;

namespace PhilipsRemote.Core.Reminders;

/// <summary>
/// Program-påmindelser gemt i en JSON-fil på brugerens egen maskine.
/// Indlæsning er robust: manglende eller beskadiget fil giver en tom
/// liste og vælter aldrig opstarten. Gemning er atomisk via temp-fil
/// (som FavoritesStore), så et nedbrud midt i skrivningen ikke
/// beskadiger lageret. Alle operationer er trådsikre (UI + timer).
/// </summary>
public sealed class ReminderStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _file;
    private readonly object _lock = new();
    private List<ProgrammeReminder> _reminders;

    public ReminderStore(string file)
    {
        _file = file;
        _reminders = Load(file);
    }

    /// <summary>Alle påmindelser, sorteret efter starttid.</summary>
    public IReadOnlyList<ProgrammeReminder> Reminders
    {
        get { lock (_lock) return Sorted(_reminders); }
    }

    /// <summary>
    /// Tilføj en påmindelse og gem. False ved dublet (samme Id) — så
    /// gemmes der ikke, og den eksisterende påmindelse beholdes.
    /// </summary>
    public bool Add(ProgrammeReminder reminder)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        lock (_lock)
        {
            if (_reminders.Any(r => string.Equals(r.Id, reminder.Id, StringComparison.Ordinal)))
                return false;
            _reminders.Add(reminder);
            try { Save(); }
            catch { _reminders.Remove(reminder); throw; }
            return true;
        }
    }

    /// <summary>Fjern påmindelsen med det givne Id og gem. False, hvis den ikke findes.</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            var existing = _reminders.FirstOrDefault(
                r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (existing is null) return false;
            _reminders.Remove(existing);
            try { Save(); }
            catch { _reminders.Add(existing); throw; }
            return true;
        }
    }

    /// <summary>
    /// Hent forfaldne påmindelser (programmet er startet, men ikke slut).
    /// Både forfaldne og udløbne fjernes fra lageret og ændringen gemmes;
    /// udløbne returneres ikke — de vises aldrig, kun ryddes væk.
    /// </summary>
    public IReadOnlyList<ProgrammeReminder> TakeDue(DateTimeOffset now)
    {
        lock (_lock)
        {
            var due = Sorted(_reminders.Where(r => r.IsDue(now)));
            var removed = _reminders.Where(r => r.IsDue(now) || r.IsExpired(now)).ToList();
            if (removed.Count == 0) return due;
            var backup = _reminders;
            _reminders = _reminders.Except(removed).ToList();
            try { Save(); }
            catch { _reminders = backup; throw; }
            return due;
        }
    }

    /// <summary>
    /// Fjern udløbne påmindelser (programmet er slut), gem, og returnér
    /// de fjernede sorteret efter starttid.
    /// </summary>
    public IReadOnlyList<ProgrammeReminder> PruneExpired(DateTimeOffset now)
    {
        lock (_lock)
        {
            var expired = Sorted(_reminders.Where(r => r.IsExpired(now)));
            if (expired.Count == 0) return expired;
            var backup = _reminders;
            _reminders = _reminders.Except(expired).ToList();
            try { Save(); }
            catch { _reminders = backup; throw; }
            return expired;
        }
    }

    private static List<ProgrammeReminder> Sorted(IEnumerable<ProgrammeReminder> reminders) =>
        reminders.OrderBy(r => r.Start)
                 .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
                 .ThenBy(r => r.Id, StringComparer.Ordinal)
                 .ToList();

    private static List<ProgrammeReminder> Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return new List<ProgrammeReminder>();
            var loaded = JsonSerializer.Deserialize<List<ProgrammeReminder?>>(
                File.ReadAllText(file), JsonOptions);
            if (loaded is null) return new List<ProgrammeReminder>();

            // Rens op i håndredigerede/halve poster: uden Id kan en
            // påmindelse hverken deduplikeres eller fjernes, og dubletter
            // på Id beholdes kun én gang (den første).
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<ProgrammeReminder>();
            foreach (var reminder in loaded)
            {
                if (reminder is null || string.IsNullOrWhiteSpace(reminder.Id)) continue;
                if (!seen.Add(reminder.Id)) continue;
                result.Add(reminder with
                {
                    ChannelName = reminder.ChannelName ?? "",
                    Title = reminder.Title ?? "",
                    Category = reminder.Category ?? "",
                });
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException
                                   or UnauthorizedAccessException)
        {
            return new List<ProgrammeReminder>();
        }
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Sorted(_reminders), JsonOptions));
        File.Move(temp, _file, overwrite: true);
    }
}
