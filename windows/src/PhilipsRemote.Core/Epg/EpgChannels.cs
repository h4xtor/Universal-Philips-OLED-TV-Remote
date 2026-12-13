namespace PhilipsRemote.Core.Epg;

/// <summary>
/// Én kanal i TV-guiden: YouSee-kanalnummer (fuldpakken), TV'ets eget
/// preset-nummer hvis kanalen er en af de 17 faste preset-kanaler
/// (ellers null), navn og id i EPG-feedet (null = ingen data i feedet).
/// </summary>
public sealed record EpgChannel(int Number, int? Preset, string Name, string? FeedId)
{
    public bool HasGuideData => FeedId is not null;
}

/// <summary>
/// Alle kanaler i YouSees fuldpakke med kanalnumre, mappet til det gratis
/// danske EPGShare01-feed. Kanalliste: YouSees faste tv-pakker
/// (thechannellist.com/yousee-channel-list/danmark, opdateret nov. 2026, i
/// overensstemmelse med YouSees officielle kanaloversigt pr. 1. jan. 2026).
/// Mapping verificeret mod feedet 13. dec. 2026: 59 af 61 kanaler har
/// programmer; TV 2 Regionerne og nabo-kanalen findes som id'er i feedet,
/// men uden programmer, og vises ærligt uden data. Ekstrakanalen (preset 17)
/// er ikke en del af fuldpakken, men beholdes som ekstra række uden data.
/// TV'ets 17 preset-kanaler og deres numre er uændrede til kanalvalg.
/// Samme liste som demoen (windows/demo/index.html, GUIDE_CHANNELS).
/// </summary>
public static class EpgChannels
{
    /// <summary>Det gratis danske XMLTV-feed (opdateres dagligt).</summary>
    public const string FeedUrl = "https://epgshare01.online/epgshare01/epg_ripper_DK1.xml.gz";

    public static readonly IReadOnlyList<EpgChannel> All = new EpgChannel[]
    {
        new(1, 1, "DR1", "DR1.dk"),
        new(2, 2, "TV 2", "TV.2.dk"),
        new(3, 3, "TV 3", "TV3.dk"),
        new(4, null, "See", "See.dk"),
        new(5, null, "DR2", "DR2.dk"),
        new(6, 10, "TV 2 Echo", "TV.2.Echo.dk"),
        new(7, 9, "TV 2 Charlie", "TV.2.Charlie.dk"),
        new(8, 11, "TV 2 News", "TV.2.News.dk"),
        new(9, 4, "TV3+", "TV3+.dk"),
        new(10, 8, "TV3 Puls", "TV3.Puls.dk"),
        new(11, 5, "Kanal 5", "Kanal.5.dk"),
        new(12, 13, "TV 2 Fri", "TV.2.Fri.dk"),
        new(13, null, "Infokanalen", "Infokanalen.dk"),
        new(14, 14, "TV3 SPORT", "TV3.SPORT.dk"),
        new(15, 15, "TV3 MAX", "TV3.MAX.dk"),
        new(16, 12, "TV 2 Sport", "TV.2.Sport.dk"),
        new(17, null, "Viaplay Sport News", "Viaplay.Sport.News.dk"),
        new(18, null, "V sport golf", "V.sport.golf.dk"),
        new(20, null, "BBC Nordic", "BBC.Nordic.dk"),
        new(21, 7, "Kanal 4", "Kanal.4.dk"),
        new(22, null, "V sport ultra hd", "V.sport.ultra.HD.dk"),
        new(23, 16, "dk4", "dk4.dk"),
        new(24, null, "MTV Danmark", "MTV.dk"),
        new(25, null, "TV 2 Regionerne", "TV.2.Region.dk"),
        new(26, null, "National Geographic", "National.Geographic.dk"),
        new(27, null, "DR Ramasjang", "DR.Ramasjang.dk"),
        new(28, null, "Disney Channel", "Disney.Channel.dk"),
        new(29, null, "Nicktoons", "Nicktoons.dk"),
        new(30, null, "Cartoon Network", "Cartoon.Network.dk"),
        new(31, null, "Nickelodeon", "Nickelodeon.dk"),
        new(32, null, "Eurosport 1", "Eurosport.1.dk"),
        new(34, null, "Cartoonito", "Cartoonito.dk"),
        new(35, null, "Nick Jr.", "Nick.Jr..dk"),
        new(37, 6, "6'eren", "6'eren.dk"),
        new(38, null, "SkyShowtime 2", "SkyShowtime.2.dk"),
        new(39, null, "SkyShowtime 1", "SkyShowtime.1.dk"),
        new(41, null, "Viaplay Sport 1", "Viaplay.Sport.1.dk"),
        new(42, null, "Viaplay Sport 2", "Viaplay.Sport.2.dk"),
        new(43, null, "Viaplay Sport 3", "Viaplay.Sport.3.dk"),
        new(44, null, "V series", "V.series.dk"),
        new(45, null, "V film premiere", "V.film.premiere.dk"),
        new(46, null, "V film family", "V.film.family.dk"),
        new(47, null, "V film action", "V.film.action.dk"),
        new(48, null, "V film hits", "V.film.hits.dk"),
        new(50, null, "Nat Geo Wild", "National.Geographic.Wild.dk"),
        new(51, null, "TV 2 Sport X", "TV.2.Sport.X.dk"),
        new(52, null, "BBC News", "BBC.News.dk"),
        new(53, null, "CNN", "CNN.dk"),
        new(81, null, "TV 2 Regionerne, nabo", "TV.2.Nabo.dk"),
        new(87, null, "SVT1", "SVT1.dk"),
        new(88, null, "SVT2", "SVT2.dk"),
        new(89, null, "TV4", "TV4.dk"),
        new(90, null, "NRK1", "NRK1.dk"),
        new(91, null, "ARD", "ARD.dk"),
        new(92, null, "ZDF", "ZDF.dk"),
        new(93, null, "NDR", "NDR.dk"),
        new(94, null, "RTL", "RTL.dk"),
        new(95, null, "Folketinget", "FOLKETINGET.dk"),
        new(100, null, "Eventkanalen", "Eventkanalen.dk"),
        new(890, null, "DR1 Synstolkning", "DR1.Synstolkning.dk"),
        new(891, null, "DR2 Synstolkning", "DR2.Synstolkning.dk"),
        new(0, 17, "Ekstrakanalen", null),
    };

    /// <summary>Feed-id → YouSee-kanalnummer, kun for kanaler med data.</summary>
    public static readonly IReadOnlyDictionary<string, int> NumberByFeedId =
        All.Where(c => c.FeedId is not null)
           .ToDictionary(c => c.FeedId!, c => c.Number);

    public static EpgChannel? ByPreset(int preset) =>
        All.FirstOrDefault(c => c.Preset == preset);

    public static EpgChannel? ByNumber(int number) =>
        All.FirstOrDefault(c => c.Number == number);
}
