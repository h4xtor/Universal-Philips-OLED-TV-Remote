using System.Globalization;
using PhilipsRemote.Core.Epg;

namespace PhilipsRemote.Core.Reminders;

/// <summary>
/// En påmindelse om et kommende program på en kanal. Preset er kanalens
/// nummer på TV'et (kan være null, hvis ukendt), Ccid er TV'ets interne
/// kanal-id, som bruges til at skifte kanal, når påmindelsen udløses.
/// </summary>
public sealed record ProgrammeReminder(
    string Id,
    string ChannelName,
    int? Preset,
    int Ccid,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    string Category = "")
{
    /// <summary>
    /// Opret en påmindelse for et program, eller null hvis programmet
    /// allerede er startet (Start &lt;= now) — der gives ingen påmindelser
    /// for igangværende eller afsluttede programmer. Id er deterministisk
    /// ud fra kanal + starttid (UTC) + titel, så samme program på samme
    /// kanal altid får samme Id og dubletter kan afvises.
    /// </summary>
    public static ProgrammeReminder? TryCreate(
        string channelName, int? preset, int ccid, EpgProgramme programme, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(programme);
        if (programme.Start <= now) return null;

        var channel = (channelName ?? "").Trim();
        var title = (programme.Title ?? "").Trim();
        var id = string.Join('|',
            Uri.EscapeDataString(channel),
            programme.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Uri.EscapeDataString(title));
        return new ProgrammeReminder(
            id, channel, preset, ccid, title,
            programme.Start, programme.End, (programme.Category ?? "").Trim());
    }

    /// <summary>Programmet er startet, men ikke slut: påmindelsen er forfalden.</summary>
    public bool IsDue(DateTimeOffset now) => Start <= now && now < End;

    /// <summary>Programmet er slut: påmindelsen kan ryddes væk uden at blive vist.</summary>
    public bool IsExpired(DateTimeOffset now) => End <= now;
}
