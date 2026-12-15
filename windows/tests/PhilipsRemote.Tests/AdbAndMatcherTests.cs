using PhilipsRemote.Core.Adb;
using PhilipsRemote.Core.Epg;
using Xunit;

namespace PhilipsRemote.Tests;

/// <summary>ADB-parsing/kommandoer med fiktiv proces-runner + EPG-navnematching.</summary>
public sealed class AdbAndMatcherTests
{
    private sealed class FakeRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = new();
        public Func<string[], ProcessResult> Respond { get; set; } =
            _ => new ProcessResult(0, "");

        public Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args,
            IProgress<string>? progress = null, CancellationToken ct = default)
        {
            Calls.Add((file, args.ToArray()));
            return Task.FromResult(Respond(args.ToArray()));
        }
    }

    [Fact]
    public void ParseDevices_HaandtererTilstande()
    {
        var devices = AdbService.ParseDevices(
            "List of devices attached\n" +
            "192.168.1.50:5555\tdevice\n" +
            "192.0.2.11:5555\tunauthorized\n" +
            "R58M123456\toffline\n\n");
        Assert.Equal(3, devices.Count);
        Assert.True(devices[0].IsAuthorized);
        Assert.True(devices[0].IsNetwork);
        Assert.True(devices[1].IsUnauthorized);
        Assert.False(devices[2].IsNetwork);
        Assert.Empty(AdbService.ParseDevices("List of devices attached\n\n"));
    }

    [Theory]
    [InlineData("Success", 0, true, "installeret")]
    [InlineData("Failure [INSTALL_FAILED_VERSION_DOWNGRADE]", 1, false, "nyere")]
    [InlineData("Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]", 1, false, "plads")]
    [InlineData("Failure [INSTALL_FAILED_NO_MATCHING_ABIS: failed]", 1, false, "arkitektur")]
    [InlineData("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE]", 1, false, "signeret")]
    public void ParseInstallResult_OversaetterTilDansk(string output, int exit,
        bool expectedOk, string expectedText)
    {
        var (ok, message) = AdbService.ParseInstallResult(
            new ProcessResult(exit, output), "tv-app.apk");
        Assert.Equal(expectedOk, ok);
        Assert.Contains(expectedText, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Install_ForbinderOgInstallererMedMaal()
    {
        var apk = Path.Combine(Path.GetTempPath(), $"test-{Guid.NewGuid():N}.apk");
        await File.WriteAllBytesAsync(apk, new byte[] { 1, 2, 3 });
        try
        {
            var runner = new FakeRunner
            {
                Respond = args => args switch
                {
                    ["devices"] => new ProcessResult(0,
                        "List of devices attached\n192.168.1.50:5555\tdevice\n"),
                    ["-s", _, "install", "-r", _] => new ProcessResult(0, "Success"),
                    _ => new ProcessResult(0, "")
                }
            };
            var service = new AdbService(runner, localAppDataDir: Path.GetTempPath(),
                pathEnv: Path.GetTempPath());
            // FindAdb skal finde noget: læg en tom adb.exe på PATH-mappen.
            var fakeAdb = Path.Combine(Path.GetTempPath(), "adb.exe");
            if (!File.Exists(fakeAdb)) await File.WriteAllBytesAsync(fakeAdb, Array.Empty<byte>());

            var (ok, message) = await service.InstallApkAsync(apk, "192.168.1.50");
            Assert.True(ok, message);
            Assert.Contains(runner.Calls, c =>
                c.Args.SequenceEqual(new[] { "-s", "192.168.1.50:5555", "install", "-r", apk }));
        }
        finally
        {
            File.Delete(apk);
        }
    }

    [Fact]
    public async Task Connect_Unauthorized_GiverGodkendelsesInstruktion()
    {
        var runner = new FakeRunner
        {
            Respond = args => args switch
            {
                ["devices"] => new ProcessResult(0,
                    "List of devices attached\n192.168.1.50:5555\tunauthorized\n"),
                ["connect", _] => new ProcessResult(0, "connected to 192.168.1.50:5555"),
                _ => new ProcessResult(0, "")
            }
        };
        var service = new AdbService(runner, localAppDataDir: Path.GetTempPath(), pathEnv: "");
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            service.ConnectToTvAsync("adb.exe", "192.168.1.50"));
        Assert.Contains("Tillad USB-debugging", ex.Message);
    }

    [Fact]
    public async Task Connect_Afvist_GiverUdviklerInstruktion()
    {
        var runner = new FakeRunner
        {
            Respond = args => args switch
            {
                ["devices"] => new ProcessResult(0, "List of devices attached\n\n"),
                ["connect", _] => new ProcessResult(1,
                    "failed to connect to '192.168.1.50:5555': Connection refused"),
                _ => new ProcessResult(0, "")
            }
        };
        var service = new AdbService(runner, localAppDataDir: Path.GetTempPath(), pathEnv: "");
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            service.ConnectToTvAsync("adb.exe", "192.168.1.50"));
        Assert.Contains("udviklerindstillinger", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samme netværk", ex.Message);
    }

    [Theory]
    [InlineData("DR 1", "DR1")]
    [InlineData("DR1 HD", "DR1")]
    [InlineData("TV2", "TV 2")]
    [InlineData("TV 2 HD", "TV 2")]
    [InlineData("TV 2 Danmark", "TV 2")]
    [InlineData("TV3+", "TV3+")]
    [InlineData("TV 3+", "TV3+")]
    [InlineData("Kanal 5 HD", "Kanal 5")]
    [InlineData("6'eren", "6'eren")]
    [InlineData("6eren", "6'eren")]
    [InlineData("TV 2 Charlie", "TV 2 Charlie")]
    [InlineData("tv 2 news", "TV 2 News")]
    [InlineData("dk4", "dk4")]
    [InlineData("National Geographic Channel", "National Geographic")]
    public void Matcher_RealistiskeTvNavne(string tvName, string expectedName)
    {
        var matched = EpgChannelMatcher.Match(tvName);
        Assert.NotNull(matched);
        Assert.Equal(expectedName, matched!.Name);
        Assert.NotNull(matched.FeedId);
    }

    [Theory]
    [InlineData("Lokal TV Kanal")]
    [InlineData("")]
    [InlineData(null)]
    public void Matcher_UdenMatch_GiverNull(string? tvName) =>
        Assert.Null(EpgChannelMatcher.Match(tvName));

    [Fact]
    public void Matcher_YouSeeNavne_MatcherSigSelv()
    {
        // Alle YouSee-kanaler med feed-id skal matche deres eget navn,
        // så guiden virker, uanset om TV-navnet er identisk.
        var withFeed = EpgChannels.All.Where(c => c.FeedId is not null).ToList();
        var matched = withFeed.Count(c => EpgChannelMatcher.Match(c.Name)?.FeedId == c.FeedId);
        Assert.Equal(withFeed.Count, matched);
    }
}
