using System.Globalization;
using System.Xml;

namespace PhilipsRemote.Core.Epg;

/// <summary>
/// Parser til XMLTV-formatet fra EPGShare01-feedet. Læser strømmende med
/// XmlReader (feedet er stort: 200+ kanaler) og beholder kun fuldpakkens
/// kanaler fra <see cref="EpgChannels"/>. Ren funktion uden netværk — testes mod
/// et lille fixture-XMLTV i testsuiten.
/// </summary>
public static class XmlTvParser
{
    /// <summary>
    /// Parser et XMLTV-dokument (allerede udpakket, ikke gzip) til en guide.
    /// Programmer, der slutter før <paramref name="keepFrom"/>, springes over,
    /// så cachen ikke fyldes med gamle udsendelser.
    /// </summary>
    public static EpgGuide Parse(Stream xml, DateTimeOffset fetchedAt, DateTimeOffset? keepFrom = null)
    {
        var byChannel = new Dictionary<int, List<EpgProgramme>>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        using var reader = XmlReader.Create(xml, settings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme")
                continue;

            var channelId = reader.GetAttribute("channel");
            if (channelId is null || !EpgChannels.NumberByFeedId.TryGetValue(channelId, out var number))
            {
                ConsumeSubtree(reader);
                continue;
            }

            var start = ParseTimestamp(reader.GetAttribute("start"));
            var end = ParseTimestamp(reader.GetAttribute("stop"));
            if (start is null || end is null || end <= start ||
                (keepFrom is not null && end <= keepFrom))
            {
                ConsumeSubtree(reader);
                continue;
            }

            // Læs hele programme-elementet som XElement: XmlReader.Skip()
            // ville ellers overskyde det næste programme-element.
            string title = "", description = "", category = "", subTitle = "";
            using (var subtree = reader.ReadSubtree())
            {
                var element = System.Xml.Linq.XElement.Load(subtree);
                title = element.Element("title")?.Value.Trim() ?? "";
                subTitle = element.Element("sub-title")?.Value.Trim() ?? "";
                description = element.Element("desc")?.Value ?? "";
                category = element.Element("category")?.Value.Trim() ?? "";
            }

            var programme = new EpgProgramme(
                start.Value, end.Value,
                title.Length > 0 ? title : "Uden titel",
                CollapseWhitespace(description),
                category.Length > 0 ? category : "Ukendt",
                subTitle);
            if (!byChannel.TryGetValue(number, out var list))
                byChannel[number] = list = new List<EpgProgramme>();
            list.Add(programme);
        }

        var sorted = byChannel.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<EpgProgramme>)kv.Value.OrderBy(p => p.Start).ToList());
        return new EpgGuide(fetchedAt, sorted);
    }

    /// <summary>
    /// XMLTV-tidsstempel, fx "20261213220000 +0000". Returnerer UTC-tid,
    /// eller null hvis formatet ikke kan læses.
    /// </summary>
    public static DateTimeOffset? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var parts = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!DateTime.TryParseExact(parts[0], "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;

        var offset = TimeSpan.Zero;
        if (parts.Length > 1 && parts[1].Length == 5 &&
            int.TryParse(parts[1].AsSpan(1, 2), out var hours) &&
            int.TryParse(parts[1].AsSpan(3, 2), out var minutes))
        {
            offset = new TimeSpan(hours, minutes, 0);
            if (parts[1][0] == '-') offset = -offset;
        }
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    // Forbruger det aktuelle element uden at overskyde det næste:
    // XmlReader.Skip() lander på næste søskende-element, som den ydre
    // løkkes Read() så ville springe over.
    private static void ConsumeSubtree(XmlReader reader)
    {
        using var subtree = reader.ReadSubtree();
        while (subtree.Read())
        {
        }
    }

    private static string CollapseWhitespace(string value) =>
        string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
