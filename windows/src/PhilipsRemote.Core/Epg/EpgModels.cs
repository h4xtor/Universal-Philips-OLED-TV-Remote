namespace PhilipsRemote.Core.Epg;

/// <summary>Én udsendelse fra EPG-feedet. Tider er UTC (DateTimeOffset).</summary>
public sealed record EpgProgramme(
    DateTimeOffset Start,
    DateTimeOffset End,
    string Title,
    string Description,
    string Category,
    string SubTitle)
{
    public bool IsOnAt(DateTimeOffset time) => Start <= time && time < End;
}

/// <summary>Nu/næste for én kanal. Begge kan være null (ingen data).</summary>
public sealed record EpgNowNext(EpgProgramme? Current, EpgProgramme? Next);

/// <summary>
/// En hentet TV-guide: programmer pr. preset (1–17), sorteret efter starttid.
/// Kanaler uden data i feedet (DK4, Ekstrakanalen) mangler i ordbogen —
/// der opfindes aldrig programmer til dem.
/// </summary>
public sealed class EpgGuide
{
    public EpgGuide(DateTimeOffset fetchedAt,
                    IReadOnlyDictionary<int, IReadOnlyList<EpgProgramme>> byPreset)
    {
        FetchedAt = fetchedAt;
        ByPreset = byPreset;
    }

    /// <summary>Hvornår guiden blev hentet fra feedet (UTC).</summary>
    public DateTimeOffset FetchedAt { get; }

    /// <summary>Programmer pr. preset. Kun kanaler med data er med.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<EpgProgramme>> ByPreset { get; }

    /// <summary>Antal kanaler med guide-data.</summary>
    public int ChannelCount => ByPreset.Count;

    /// <summary>Samlet antal programmer i guiden.</summary>
    public int ProgrammeCount => ByPreset.Values.Sum(list => list.Count);

    /// <summary>Seneste sluttid i guiden, eller null hvis den er tom.</summary>
    public DateTimeOffset? CoversUntil =>
        ByPreset.Values.SelectMany(list => list).Select(p => (DateTimeOffset?)p.End).Max();

    /// <summary>Programmer for en preset (tom liste, hvis kanalen ingen data har).</summary>
    public IReadOnlyList<EpgProgramme> ForPreset(int preset) =>
        ByPreset.TryGetValue(preset, out var list) ? list : Array.Empty<EpgProgramme>();

    /// <summary>Udsendelsen på et givet tidspunkt, eller null.</summary>
    public EpgProgramme? ProgrammeAt(int preset, DateTimeOffset time) =>
        ForPreset(preset).FirstOrDefault(p => p.IsOnAt(time));

    /// <summary>Aktuel og næste udsendelse for en preset på et givet tidspunkt.</summary>
    public EpgNowNext NowNext(int preset, DateTimeOffset now)
    {
        EpgProgramme? current = null;
        EpgProgramme? next = null;
        foreach (var programme in ForPreset(preset))
        {
            if (programme.IsOnAt(now))
                current = programme;
            else if (programme.Start > now)
            {
                next = programme;
                break;
            }
        }
        return new EpgNowNext(current, next);
    }
}
