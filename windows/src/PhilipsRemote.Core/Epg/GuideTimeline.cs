namespace PhilipsRemote.Core.Epg;

/// <summary>Hvilket tidsvindue TV-guidens tidslinje-gitter viser.</summary>
public enum GuideWindowKind
{
    /// <summary>Omkring nu: fra en time før forrige halve time, 6 timer frem.</summary>
    Now,

    /// <summary>I aften: i dag kl. 18 lokal tid, 6 timer frem.</summary>
    Evening,

    /// <summary>I morgen aften: i morgen kl. 18 lokal tid, 6 timer frem.</summary>
    TomorrowEvening,
}

/// <summary>Et tidsvindue i guide-gitteret. End er eksklusiv.</summary>
public sealed record GuideTimeWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public TimeSpan Duration => End - Start;
}

/// <summary>
/// Ren geometri- og filterlogik til TV-guidens tidslinje-gitter: hvilke
/// vinduer der vises, hvor program-blokke og nu-linjen placeres i pixels,
/// og søgning/genre-filtrering. Ingen UI-afhængigheder, så det hele kan
/// testes uden WPF.
/// </summary>
public static class GuideTimeline
{
    /// <summary>Længden af alle standardvinduer.</summary>
    public static readonly TimeSpan WindowLength = TimeSpan.FromHours(6);

    /// <summary>
    /// Vinduet for en given slags. "Lokal tid" er vægtiden i
    /// <paramref name="now"/> (dets offset), så resultatet er
    /// deterministisk og uafhængigt af maskinens tidszone.
    /// </summary>
    public static GuideTimeWindow WindowFor(GuideWindowKind kind, DateTimeOffset now)
    {
        var start = kind switch
        {
            // Forrige halve time minus 60 minutter (som demoen), så det
            // igangværende program og lidt historik er synligt.
            GuideWindowKind.Now => FloorToHalfHour(now) - TimeSpan.FromMinutes(60),
            GuideWindowKind.Evening => At18(now, dayOffset: 0),
            GuideWindowKind.TomorrowEvening => At18(now, dayOffset: 1),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Ukendt guide-vindue."),
        };
        return new GuideTimeWindow(start, start + WindowLength);
    }

    /// <summary>Flyt et vindue med <paramref name="delta"/> (kan være negativ).</summary>
    public static GuideTimeWindow Shift(GuideTimeWindow window, TimeSpan delta) =>
        new(window.Start + delta, window.End + delta);

    /// <summary>
    /// X-position i pixels for et tidspunkt. Ingen clamp: tider før
    /// vinduet giver negativ x, tider efter giver x over vinduets bredde.
    /// </summary>
    public static double XForTime(GuideTimeWindow window, DateTimeOffset time, double pixelsPerMinute) =>
        (time - window.Start).TotalMinutes * pixelsPerMinute;

    /// <summary>Bredde i pixels for en varighed.</summary>
    public static double WidthForDuration(TimeSpan duration, double pixelsPerMinute) =>
        duration.TotalMinutes * pixelsPerMinute;

    /// <summary>
    /// Venstre kant og bredde i pixels for en program-blok, klippet til
    /// vinduet i begge ender. Null, hvis programmet ikke overlapper
    /// vinduet (eller har nul/negativ varighed).
    /// </summary>
    public static (double Left, double Width)? BlockBounds(
        GuideTimeWindow window, EpgProgramme programme, double pixelsPerMinute)
    {
        if (programme.End <= programme.Start) return null;
        if (programme.End <= window.Start || programme.Start >= window.End) return null;

        var clippedStart = programme.Start < window.Start ? window.Start : programme.Start;
        var clippedEnd = programme.End > window.End ? window.End : programme.End;
        return (XForTime(window, clippedStart, pixelsPerMinute),
                WidthForDuration(clippedEnd - clippedStart, pixelsPerMinute));
    }

    /// <summary>
    /// X-position i pixels for nu-linjen, eller null hvis nu ligger uden
    /// for vinduet (Start er med, End er ikke).
    /// </summary>
    public static double? NowLineX(GuideTimeWindow window, DateTimeOffset now, double pixelsPerMinute) =>
        now >= window.Start && now < window.End
            ? XForTime(window, now, pixelsPerMinute)
            : null;

    /// <summary>
    /// Hvor langt programmet er nået i procent: 0 før start, 100 efter
    /// slut, ellers den forløbne andel.
    /// </summary>
    public static double ProgressPercent(EpgProgramme programme, DateTimeOffset now)
    {
        if (now <= programme.Start) return 0;
        if (now >= programme.End) return 100;
        var total = (programme.End - programme.Start).TotalMinutes;
        if (total <= 0) return 100;
        return (now - programme.Start).TotalMinutes / total * 100;
    }

    /// <summary>
    /// Matcher programmet en søgning og/eller genre? Tom søgning og genre
    /// null/tom/"Alle" matcher alt. Søgningen er case-insensitiv i titel,
    /// undertitel og beskrivelse; genre matcher kategori case-insensitivt
    /// (præcist, ikke delstreng).
    /// </summary>
    public static bool Matches(EpgProgramme programme, string? query, string? genre)
    {
        var trimmedGenre = genre?.Trim();
        if (!string.IsNullOrEmpty(trimmedGenre) &&
            !string.Equals(trimmedGenre, "Alle", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals((programme.Category ?? "").Trim(), trimmedGenre,
                           StringComparison.OrdinalIgnoreCase))
            return false;

        var trimmedQuery = query?.Trim();
        if (string.IsNullOrEmpty(trimmedQuery)) return true;

        return Contains(programme.Title, trimmedQuery)
            || Contains(programme.SubTitle, trimmedQuery)
            || Contains(programme.Description, trimmedQuery);

        static bool Contains(string? text, string needle) =>
            (text ?? "").Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Unikke, ikke-tomme kategorier i programmerne, sorteret efter
    /// hyppighed faldende og derefter navn. Case-varianter af samme
    /// kategori tæller som én (første sete skrivemåde beholdes).
    /// </summary>
    public static IReadOnlyList<string> Genres(IEnumerable<EpgProgramme> programmes)
    {
        var counts = new Dictionary<string, (string Display, int Count)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var programme in programmes)
        {
            var category = (programme.Category ?? "").Trim();
            if (category.Length == 0) continue;
            counts[category] = counts.TryGetValue(category, out var existing)
                ? (existing.Display, existing.Count + 1)
                : (category, 1);
        }
        return counts.Values
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Display, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Display, StringComparer.Ordinal)
            .Select(entry => entry.Display)
            .ToList();
    }

    private static DateTimeOffset FloorToHalfHour(DateTimeOffset time) =>
        new(time.Year, time.Month, time.Day, time.Hour, time.Minute - time.Minute % 30, 0, time.Offset);

    private static DateTimeOffset At18(DateTimeOffset now, int dayOffset)
    {
        var date = now.Date.AddDays(dayOffset);
        return new DateTimeOffset(date.Year, date.Month, date.Day, 18, 0, 0, now.Offset);
    }
}
