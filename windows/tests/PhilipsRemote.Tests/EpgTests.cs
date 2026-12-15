using System.IO.Compression;
using System.Net;
using System.Text;
using PhilipsRemote.Core.Epg;

namespace PhilipsRemote.Tests;

/// <summary>
/// Tests for TV-guiden (EPG): XMLTV-parsing mod et lille fixture, kanal-
/// mapping, nu/næste-logik og cache/hentning med en falsk HTTP-handler.
/// Selve live-hentningen fra epgshare01.online testes ikke her (netværk),
/// kun at gzip-strømmen pakkes ud og parses korrekt.
/// </summary>
public class EpgTests
{
    // Lille XMLTV-fixture: to kanaler med data, én ukendt kanal (skal
    // ignoreres) og programmer i usorteret rækkefølge.
    private const string FixtureXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <tv generator-info-name="fixture">
          <channel id="DR1.dk"><display-name lang="da">DR1</display-name></channel>
          <channel id="TV.2.News.dk"><display-name lang="da">TV 2 News</display-name></channel>
          <channel id="Ukendt.dk"><display-name lang="da">Ukendt</display-name></channel>
          <programme start="20261213210000 +0000" stop="20261213220000 +0000" channel="DR1.dk">
            <title lang="da">Aftennyheder</title>
            <sub-title lang="da">Sæson: 1. Episode: 2.</sub-title>
            <desc lang="da">Dagens   vigtigste
              nyheder samlet.</desc>
            <category lang="da">Nyheder</category>
            <category lang="da">Fakta</category>
          </programme>
          <programme start="20261213200000 +0000" stop="20261213210000 +0000" channel="DR1.dk">
            <title lang="da">Tidlig udsendelse</title>
            <category lang="da">Show</category>
          </programme>
          <programme start="20261213220000 +0000" stop="20261213230000 +0000" channel="DR1.dk">
            <title lang="da">Sen film</title>
            <category lang="da">Film</category>
          </programme>
          <programme start="20261213203000 +0000" stop="20261213210000 +0000" channel="TV.2.News.dk">
            <title lang="da">20 News</title>
            <category lang="da">Nyheder</category>
          </programme>
          <programme start="20261213200000 +0000" stop="20261213210000 +0000" channel="Ukendt.dk">
            <title lang="da">Skal ignoreres</title>
          </programme>
        </tv>
        """;

    private static readonly DateTimeOffset FetchedAt =
        new(2026, 12, 13, 19, 0, 0, TimeSpan.Zero);

    private static EpgGuide ParseFixture(DateTimeOffset? keepFrom = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(FixtureXml));
        return XmlTvParser.Parse(stream, FetchedAt, keepFrom);
    }

    [Fact]
    public void Parse_BeholderKunKendteKanalerOgSorterer()
    {
        var guide = ParseFixture();

        Assert.Equal(2, guide.ChannelCount);
        Assert.Equal(4, guide.ProgrammeCount);
        var dr1 = guide.ForChannel(1);
        Assert.Equal(3, dr1.Count);
        Assert.Equal("Tidlig udsendelse", dr1[0].Title);
        Assert.Equal("Aftennyheder", dr1[1].Title);
        Assert.Equal("Sen film", dr1[2].Title);
        Assert.Single(guide.ForChannel(8));
    }

    [Fact]
    public void Parse_FelterOgFoersteKategori()
    {
        var programme = ParseFixture().ForChannel(1)[1];

        Assert.Equal(new DateTimeOffset(2026, 12, 13, 21, 0, 0, TimeSpan.Zero), programme.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 22, 0, 0, TimeSpan.Zero), programme.End);
        Assert.Equal("Dagens vigtigste nyheder samlet.", programme.Description);
        Assert.Equal("Nyheder", programme.Category);
        Assert.Equal("Sæson: 1. Episode: 2.", programme.SubTitle);
    }

    [Fact]
    public void Parse_KeepFrom_SpringerGamleProgrammerOver()
    {
        var guide = ParseFixture(keepFrom: new DateTimeOffset(2026, 12, 13, 21, 30, 0, TimeSpan.Zero));

        // "Aftennyheder" (21–22, kører stadig 21:30) og "Sen film" (22–23)
        // beholdes på DR 1; "Tidlig udsendelse" og TV 2 News er væk.
        Assert.Equal(2, guide.ForChannel(1).Count);
        Assert.Equal("Aftennyheder", guide.ForChannel(1)[0].Title);
        Assert.Equal("Sen film", guide.ForChannel(1)[1].Title);
        Assert.Empty(guide.ForChannel(8));
    }

    [Theory]
    [InlineData("20261213220000 +0000", 22)]
    [InlineData("20261213220000 +0100", 21)]
    [InlineData("20261213220000 -0500", 3)] // 22:00-(-05:00) = 03:00 næste dag UTC
    public void ParseTimestamp_OmregnerTilUtc(string value, int expectedUtcHour)
    {
        var parsed = XmlTvParser.ParseTimestamp(value);
        Assert.NotNull(parsed);
        Assert.Equal(expectedUtcHour, parsed!.Value.UtcDateTime.Hour);
        Assert.Equal(TimeSpan.Zero, parsed.Value.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ikke-en-dato")]
    public void ParseTimestamp_Ugyldig_ReturnererNull(string? value) =>
        Assert.Null(XmlTvParser.ParseTimestamp(value));

    [Fact]
    public void Mapping_Fuldpakken61Kanaler_PlusEkstrakanalen()
    {
        // 61 YouSee-fuldpakke-kanaler + Ekstrakanalen som ekstra række.
        Assert.Equal(62, EpgChannels.All.Count);
        Assert.Equal(61, EpgChannels.All.Count(c => c.Number > 0));
        // Alle fuldpakke-kanaler har et feed-id; kun Ekstrakanalen mangler.
        Assert.Equal(61, EpgChannels.All.Count(c => c.HasGuideData));
        Assert.Equal(61, EpgChannels.NumberByFeedId.Count);
        // Kanalnumre er unikke (undtagen Ekstrakanalens 0).
        Assert.Equal(61, EpgChannels.All.Where(c => c.Number > 0)
                                      .Select(c => c.Number).Distinct().Count());
        // TV'ets 17 preset-kanaler er bevaret med deres numre.
        Assert.Equal(17, EpgChannels.All.Count(c => c.Preset is not null));
        Assert.Equal("TV.2.News.dk", EpgChannels.ByPreset(11)?.FeedId);
        Assert.Equal(8, EpgChannels.ByPreset(11)?.Number);
        Assert.Equal("DR1.dk", EpgChannels.ByPreset(1)?.FeedId);
        Assert.Equal("dk4.dk", EpgChannels.ByPreset(16)?.FeedId);
        Assert.Equal(23, EpgChannels.ByPreset(16)?.Number);
        Assert.Null(EpgChannels.ByPreset(17)?.FeedId);
        Assert.Equal("Ekstrakanalen", EpgChannels.ByPreset(17)?.Name);
        // Stikprøver på fuldpakke-kanaler uden preset.
        Assert.Equal("See.dk", EpgChannels.ByNumber(4)?.FeedId);
        Assert.Equal("Viaplay.Sport.1.dk", EpgChannels.ByNumber(41)?.FeedId);
        Assert.Equal("TV.2.Region.dk", EpgChannels.ByNumber(25)?.FeedId);
        Assert.Null(EpgChannels.ByNumber(4)?.Preset);
    }

    [Fact]
    public void NowNext_FinderAktuelOgNaeste()
    {
        var guide = ParseFixture();
        var now = new DateTimeOffset(2026, 12, 13, 21, 30, 0, TimeSpan.Zero);

        var nowNext = guide.NowNext(1, now);
        Assert.Equal("Aftennyheder", nowNext.Current?.Title);
        Assert.Equal("Sen film", nowNext.Next?.Title);
        Assert.Equal("Aftennyheder", guide.ProgrammeAt(1, now)?.Title);
    }

    [Fact]
    public void NowNext_KanalUdenData_GiverNull()
    {
        var guide = ParseFixture();
        var now = new DateTimeOffset(2026, 12, 13, 21, 30, 0, TimeSpan.Zero);

        // Kanal uden programmer i fixturet — aldrig opfundne programmer.
        var nowNext = guide.NowNext(25, now);
        Assert.Null(nowNext.Current);
        Assert.Null(nowNext.Next);
        Assert.Null(guide.ProgrammeAt(0, now));
    }

    [Fact]
    public void CoversUntil_ErSenesteSluttid()
    {
        var guide = ParseFixture();
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero), guide.CoversUntil);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail)
                throw new HttpRequestException("Simuleret netværksfejl");
            // Dynamiske datoer, så FetchAsync' keepFrom-vindue (nu-12t)
            // altid beholder programmerne, uanset hvornår testen køres.
            var start = DateTimeOffset.UtcNow.AddHours(1);
            string Ts(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMddHHmmss") + " +0000";
            var xml = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <tv>
                  <programme start="{Ts(start)}" stop="{Ts(start.AddHours(1))}" channel="DR1.dk">
                    <title lang="da">Aftennyheder</title>
                    <category lang="da">Nyheder</category>
                  </programme>
                  <programme start="{Ts(start.AddHours(1))}" stop="{Ts(start.AddHours(2))}" channel="DR1.dk">
                    <title lang="da">Sen film</title>
                    <category lang="da">Film</category>
                  </programme>
                  <programme start="{Ts(start)}" stop="{Ts(start.AddMinutes(30))}" channel="TV.2.News.dk">
                    <title lang="da">Nyheder</title>
                    <category lang="da">Nyheder</category>
                  </programme>
                </tv>
                """;
            var bytes = Encoding.UTF8.GetBytes(xml);
            var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
                gzip.Write(bytes, 0, bytes.Length);
            compressed.Position = 0;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(compressed),
            });
        }
    }

    private static string TempCachePath() =>
        Path.Combine(Path.GetTempPath(), $"epg-cache-test-{Guid.NewGuid():N}.json");

    [Fact]
    public async Task Fetch_PakkerGzipUdOgGemmerCache()
    {
        var cachePath = TempCachePath();
        try
        {
            var handler = new FakeHandler();
            var service = new EpgService(new HttpClient(handler), cachePath);

            var guide = await service.FetchAsync();
            Assert.Equal(2, guide.ChannelCount);
            Assert.True(File.Exists(cachePath));

            var cached = await service.LoadCacheAsync();
            Assert.NotNull(cached);
            Assert.Equal(guide.ProgrammeCount, cached!.ProgrammeCount);
            Assert.Equal("Aftennyheder", cached.ForChannel(1)[0].Title);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task GetGuide_FriskCache_HenterIkkeIgen()
    {
        var cachePath = TempCachePath();
        try
        {
            var handler = new FakeHandler();
            var service = new EpgService(new HttpClient(handler), cachePath);
            await service.FetchAsync();
            Assert.Equal(1, handler.Calls);

            var guide = await service.GetGuideAsync();
            Assert.NotNull(guide);
            Assert.Equal(1, handler.Calls); // stadig kun ét netværkskald
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task GetGuide_Netvaerksfejl_FalderTilbageTilCache()
    {
        var cachePath = TempCachePath();
        try
        {
            var handler = new FakeHandler();
            var service = new EpgService(new HttpClient(handler), cachePath);
            await service.FetchAsync();

            handler.Fail = true;
            var guide = await service.GetGuideAsync(forceRefresh: true);
            Assert.NotNull(guide);
            Assert.Equal(2, guide!.ChannelCount);
        }
        finally
        {
            File.Delete(cachePath);
        }
    }

    [Fact]
    public async Task GetGuide_IngenCacheOgNetvaerksfejl_GiverNull()
    {
        var handler = new FakeHandler { Fail = true };
        var service = new EpgService(new HttpClient(handler), TempCachePath());
        Assert.Null(await service.GetGuideAsync());
    }
}
