namespace PhilipsRemote.Core.Epg;

/// <summary>Én af TV'ets 17 kanaler og dens id i EPG-feedet (null = ingen data).</summary>
public sealed record EpgChannel(int Preset, string Name, string? FeedId)
{
    public bool HasGuideData => FeedId is not null;
}

/// <summary>
/// Kanalmapping mellem TV'ets presets (1–17) og det gratis danske
/// EPGShare01-feed. Verificeret mod feedet: 15 af 17 kanaler findes;
/// DK4 og Ekstrakanalen findes ikke i feedet og vises ærligt uden data.
/// Samme mapping som demoen (windows/demo/index.html, EPG_MAP).
/// </summary>
public static class EpgChannels
{
    /// <summary>Det gratis danske XMLTV-feed (opdateres dagligt).</summary>
    public const string FeedUrl = "https://epgshare01.online/epgshare01/epg_ripper_DK1.xml.gz";

    public static readonly IReadOnlyList<EpgChannel> All = new[]
    {
        new EpgChannel(1,  "DR 1",                 "DR1.dk"),
        new EpgChannel(2,  "TV 2 | Danmark HD (Syd)", "TV.2.dk"),
        new EpgChannel(3,  "TV3 HD Danmark",       "TV3.dk"),
        new EpgChannel(4,  "TV3+ HD",              "TV3+.dk"),
        new EpgChannel(5,  "Kanal 5",              "Kanal.5.dk"),
        new EpgChannel(6,  "6'eren HD",            "6'eren.dk"),
        new EpgChannel(7,  "Kanal 4",              "Kanal.4.dk"),
        new EpgChannel(8,  "TV3 Puls HD",          "TV3.Puls.dk"),
        new EpgChannel(9,  "TV 2 Charlie",         "TV.2.Charlie.dk"),
        new EpgChannel(10, "TV 2 Echo",            "TV.2.Echo.dk"),
        new EpgChannel(11, "TV 2 News",            "TV.2.News.dk"),
        new EpgChannel(12, "TV 2 Sport",           "TV.2.Sport.dk"),
        new EpgChannel(13, "TV 2 Fri",             "TV.2.Fri.dk"),
        new EpgChannel(14, "TV3 SPORT",            "TV3.SPORT.dk"),
        new EpgChannel(15, "TV3 MAX",              "TV3.MAX.dk"),
        new EpgChannel(16, "DK4",                  null),
        new EpgChannel(17, "Ekstrakanalen",        null),
    };

    /// <summary>Feed-id → preset, kun for kanaler med data.</summary>
    public static readonly IReadOnlyDictionary<string, int> PresetByFeedId =
        All.Where(c => c.FeedId is not null)
           .ToDictionary(c => c.FeedId!, c => c.Preset);

    public static EpgChannel? ByPreset(int preset) =>
        All.FirstOrDefault(c => c.Preset == preset);
}
