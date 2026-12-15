using System.Globalization;
using System.Text;

namespace PhilipsRemote.Core.Epg;

/// <summary>
/// Matcher TV'ets egne kanalnavne (fra JointSpace-kanallisten) mod
/// EPG-feedets kanaler via normaliseret navn, så TV-guiden kan bygges på
/// netop de kanaler, TV'et har — i TV'ets preset-rækkefølge.
/// Håndterer varianter som "DR1"/"DR 1", "TV 2"/"TV2", HD-suffikser,
/// store/små bogstaver og danske tegn. Ingen match = ærligt uden data.
/// </summary>
public static class EpgChannelMatcher
{
    // Kendte navnevarianter fra TV-kanallister -> YouSee-navn i EpgChannels.
    private static readonly IReadOnlyDictionary<string, string> Aliases =
        new Dictionary<string, string>
        {
            ["tv2danmark"] = "TV 2",
            ["tv2dk"] = "TV 2",
            ["dr1dk"] = "DR1",
            ["tv3danmark"] = "TV 3",
            ["tv3plus"] = "TV3+",
            ["tv3pulsdanmark"] = "TV3 Puls",
            ["kanal5danmark"] = "Kanal 5",
            ["6eren"] = "6'eren",
            ["sekseren"] = "6'eren",
            ["dk4danmark"] = "dk4",
            ["mtvdanmark"] = "MTV Danmark",
            ["nationalgeographicchannel"] = "National Geographic",
            ["natgeo"] = "National Geographic",
            ["bbcnordicdanmark"] = "BBC Nordic",
            ["eurosport"] = "Eurosport 1",
            ["disneychanneldanmark"] = "Disney Channel",
            ["cartoonnetworkdanmark"] = "Cartoon Network",
            ["nickelodeondk"] = "Nickelodeon",
        };

    private static readonly IReadOnlyDictionary<string, EpgChannel> ByNormalizedName = BuildIndex();

    private static IReadOnlyDictionary<string, EpgChannel> BuildIndex()
    {
        var index = new Dictionary<string, EpgChannel>();
        foreach (var channel in EpgChannels.All)
        {
            var key = Normalize(channel.Name);
            if (key.Length > 0 && !index.ContainsKey(key))
                index[key] = channel;
        }
        foreach (var (alias, targetName) in Aliases)
        {
            var target = EpgChannels.All.FirstOrDefault(c => c.Name == targetName);
            if (target is not null && !index.ContainsKey(alias))
                index[alias] = target;
        }
        return index;
    }

    /// <summary>
    /// Normalisér et kanalnavn til en sammenligningsnøgle: små bogstaver,
    /// danske tegn foldet (æ→ae, ø→oe, å→aa), mellemrum/tegn fjernet
    /// (undtagen '+' i fx TV3+), HD/UHD-suffiks fjernet.
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var lower = name.Trim().ToLowerInvariant()
            .Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa");

        // Fjern diakritiske tegn (é -> e osv.)
        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch) || ch == '+')
                sb.Append(ch);
        }
        var key = sb.ToString();

        // HD-/UHD-suffikser: "tv2hd", "dr1uhd", "kanal5hd" -> uden suffiks,
        // men rør ikke navne, der reelt ender på hd som en del af navnet
        // med tal foran er det stadig suffiks i praksis.
        foreach (var suffix in new[] { "uhd", "fhd", "hd" })
        {
            if (key.Length > suffix.Length + 1 && key.EndsWith(suffix, StringComparison.Ordinal))
            {
                key = key[..^suffix.Length];
                break;
            }
        }
        return key;
    }

    /// <summary>Find EPG-kanalen for et TV-kanalnavn, eller null uden match.</summary>
    public static EpgChannel? Match(string? tvChannelName)
    {
        var key = Normalize(tvChannelName);
        if (key.Length == 0) return null;
        if (ByNormalizedName.TryGetValue(key, out var channel)) return channel;

        // Sidste forsøg: fjern "danmark"/"dk"-hale og prøv igen.
        foreach (var tail in new[] { "danmark", "dk" })
        {
            if (key.Length > tail.Length + 1 && key.EndsWith(tail, StringComparison.Ordinal) &&
                ByNormalizedName.TryGetValue(key[..^tail.Length], out channel))
                return channel;
        }
        return null;
    }
}
