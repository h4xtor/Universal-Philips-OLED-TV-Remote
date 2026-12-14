using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PhilipsRemote.Core.Adb;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.Epg;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Models;
using PhilipsRemote.Core.Network;
using PhilipsRemote.Simulator;

namespace PhilipsRemote.Tests;

/// <summary>
/// Funktionsgennemgang: hver funktion verificeres ende-til-ende mod
/// simulatoren/fake handler — metode, sti og payload på det faktiske
/// request plus den resulterende TV-tilstand. Fejlbeskeder skal være
/// danske og må aldrig indeholde rå HTML eller engelske undtagelser.
/// </summary>
public class FunctionTests
{
    private static SimulatedTvHandler.SimRequest LastPost(SimulatedTv tv, string route) =>
        tv.Handler.RequestsTo(route).Last(r => r.Method == "POST");

    // ---------- Strøm ----------

    [Fact]
    public async Task Stroem_PowerstatePayloadOgTilstand()
    {
        var tv = new SimulatedTv();
        await tv.Client.SetPowerStateAsync(false);
        var post = LastPost(tv, "powerstate");
        Assert.Equal("Standby", post.Json!["powerstate"]!.GetValue<string>());
        Assert.False(tv.Handler.IsOn);
        Assert.False(await tv.Client.GetPowerStateAsync());

        await tv.Client.SetPowerStateAsync(true);
        Assert.Equal("On", LastPost(tv, "powerstate").Json!["powerstate"]!.GetValue<string>());
        Assert.True(await tv.Client.GetPowerStateAsync());
    }

    [Fact]
    public async Task Standby_AndreKaldGiverDanskBesked_IkkeHtml()
    {
        var tv = new SimulatedTv();
        tv.Handler.IsOn = false;
        var ex = await Assert.ThrowsAsync<IOException>(() => tv.Client.GetVolumeAsync());
        Assert.Contains("standby", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<", ex.Message);
        Assert.DoesNotContain("Service Unavailable", ex.Message);
    }

    // ---------- Lyd ----------

    [Fact]
    public async Task Lyd_SliderPayloadKlemmesOgBevarerMute()
    {
        var tv = new SimulatedTv();
        tv.Handler.Muted = true;
        var state = await tv.Client.SetVolumeAsync(40);
        var post = LastPost(tv, "audio/volume");
        Assert.Equal(40, post.Json!["current"]!.GetValue<int>());
        Assert.True(post.Json["muted"]!.GetValue<bool>());
        Assert.Equal(40, state.Current);
        Assert.True(state.Muted);

        await tv.Client.SetVolumeAsync(999);
        Assert.Equal(tv.Handler.VolumeMax,
            LastPost(tv, "audio/volume").Json!["current"]!.GetValue<int>());
    }

    [Fact]
    public async Task Lyd_MutePayloadIndeholderCurrent()
    {
        var tv = new SimulatedTv();
        tv.Handler.Volume = 33;
        await tv.Client.SetMutedAsync(true);
        var post = LastPost(tv, "audio/volume");
        Assert.Equal(33, post.Json!["current"]!.GetValue<int>());
        Assert.True(post.Json["muted"]!.GetValue<bool>());
        Assert.True(tv.Handler.Muted);
    }

    [Fact]
    public async Task Lyd_OpNedMuteTaster()
    {
        var tv = new SimulatedTv();
        await tv.Client.SendKeyAsync(Keys.VolumeUp);
        await tv.Client.SendKeyAsync(Keys.VolumeDown);
        await tv.Client.SendKeyAsync(Keys.Mute);
        Assert.Equal(
            new[] { "VolumeUp", "VolumeDown", "Mute" },
            tv.Handler.KeysReceived);
        Assert.All(tv.Handler.RequestsTo("input/key"),
            r => Assert.Equal("POST", r.Method));
    }

    // ---------- Kanaler ----------

    [Fact]
    public async Task Kanal_CcidTuningPayload()
    {
        var tv = new SimulatedTv();
        var channels = await tv.Client.GetChannelsAsync();
        await tv.Client.TuneChannelAsync(channels[3]);
        var post = LastPost(tv, "activities/tv");
        Assert.Equal("all",
            (post.Json!["channelList"] as JsonObject)!["id"]!.GetValue<string>());
        Assert.Equal(channels[3].Ccid,
            (post.Json["channel"] as JsonObject)!["ccid"]!.GetValue<int>());
        Assert.Equal(channels[3].Ccid, tv.Handler.CurrentChannelCcid);
    }

    [Fact]
    public async Task Kanal_CifferFallbackTunerPreset()
    {
        // Fallback-kanaler uden ccid tunes med ciffertaster + OK.
        var tv = new SimulatedTv();
        foreach (var digit in "5")
            await tv.Client.SendKeyAsync(Keys.Digit(digit - '0'));
        await tv.Client.SendKeyAsync(Keys.Confirm);
        Assert.Equal(new[] { "Digit5", "Confirm" }, tv.Handler.KeysReceived);
        Assert.Equal(105, tv.Handler.CurrentChannelCcid);
    }

    [Fact]
    public async Task Kanal_UdenCcidAfvisesFoerAfsendelse()
    {
        var tv = new SimulatedTv();
        var before = tv.Handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(
            () => tv.Client.TuneChannelAsync(new Channel(-3, 3, "Fallback", "yousee")));
        Assert.Equal(before, tv.Handler.Requests.Count);
    }

    [Fact]
    public async Task Kanaler_UgyldigeRaekkerSpringesOver()
    {
        var handler = new FakeJsonHandler(
            """{"id":"all","Channel":[{"ccid":0,"preset":"1","name":"Nul"},{"preset":"2","name":"Uden ccid"},{"ccid":7,"preset":"3","name":"  "},{"ccid":8,"preset":4,"name":"Gyldig"}]}""");
        using var client = ClientWith(handler);
        var channels = await client.GetChannelsAsync();
        Assert.Equal(2, channels.Count);
        Assert.Equal("Kanal 7", channels[0].Name);
        Assert.Equal("Gyldig", channels[1].Name);
    }

    [Fact]
    public async Task AktuelKanal_TomChannelGiverNull()
    {
        // HDMI/app-kilde: activities/tv uden ccid er ikke en live-kanal.
        var handler = new FakeJsonHandler("""{"channel":{},"channelList":{"id":"all"}}""");
        using var client = ClientWith(handler);
        Assert.Null(await client.GetCurrentChannelAsync());
    }

    // ---------- Navigation / taster ----------

    [Fact]
    public async Task Taster_DpadOkTilbageHjemGuideFarverCifre()
    {
        var tv = new SimulatedTv();
        var keys = new[]
        {
            Keys.CursorUp, Keys.CursorDown, Keys.CursorLeft, Keys.CursorRight,
            Keys.Confirm, Keys.Back, Keys.Home, Keys.Guide,
            Keys.RedColour, Keys.GreenColour, Keys.YellowColour, Keys.BlueColour,
            Keys.Digit(0), Keys.Digit(9), Keys.ChannelStepUp, Keys.ChannelStepDown
        };
        foreach (var key in keys)
            await tv.Client.SendKeyAsync(key);
        Assert.Equal(keys, tv.Handler.KeysReceived);
        foreach (var (request, key) in tv.Handler.RequestsTo("input/key")
                     .Where(r => r.Method == "POST" && r.HasAuthorization).Zip(keys))
            Assert.Equal(key, request.Json!["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Taster_UgyldigTastAfvisesFoerAfsendelse()
    {
        var tv = new SimulatedTv();
        var before = tv.Handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(
            () => tv.Client.SendKeyAsync("Home; rm -rf"));
        await Assert.ThrowsAsync<ArgumentException>(() => tv.Client.SendKeyAsync(""));
        Assert.Throws<ArgumentOutOfRangeException>(() => Keys.Digit(10));
        Assert.Equal(before, tv.Handler.Requests.Count);
    }

    // ---------- Kilder ----------

    [Theory]
    [InlineData(1, "HW5")]
    [InlineData(2, "HW6")]
    [InlineData(3, "HW7")]
    [InlineData(4, "HW8")]
    public async Task Kilder_HdmiUriOgIntent(int hdmi, string service)
    {
        var tv = new SimulatedTv();
        await tv.Client.SelectHdmiAsync(hdmi);
        var intent = LastPost(tv, "activities/launch").Json!["intent"] as JsonObject;
        Assert.Equal($"content://android.media.tv/passthrough/{service}",
            (intent!["extras"] as JsonObject)!["uri"]!.GetValue<string>());
        Assert.Equal("org.droidtv.playtv.SELECTURI",
            intent["action"]!.GetValue<string>());
        Assert.Equal("org.droidtv.playtv",
            (intent["component"] as JsonObject)!["packageName"]!.GetValue<string>());
    }

    [Fact]
    public async Task Kilder_LiveTvOgUgyldigHdmi()
    {
        var tv = new SimulatedTv();
        await tv.Client.SelectLiveTvAsync();
        Assert.Equal("content://android.media.tv/channel", tv.Handler.LastLaunchUri);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await tv.Client.SelectHdmiAsync(5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await tv.Client.SelectHdmiAsync(0));
    }

    // ---------- Apps ----------

    [Fact]
    public async Task Apps_ListeSorteretOgStartPayload()
    {
        var tv = new SimulatedTv();
        var apps = await tv.Client.GetApplicationsAsync();
        Assert.Equal(
            apps.Select(a => a.Label).OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase),
            apps.Select(a => a.Label));
        var musik = apps.First(a => a.Label == "Musik");
        await tv.Client.LaunchApplicationAsync(musik);
        var intent = LastPost(tv, "activities/launch").Json!["intent"] as JsonObject;
        Assert.Equal("app-musik",
            (intent!["extras"] as JsonObject)!["app"]!.GetValue<string>());
        Assert.Equal("app-musik", tv.Handler.LastLaunchedAppId);
    }

    [Fact]
    public async Task Apps_UdenIntentGiverDanskFejlOgIngenRequest()
    {
        var tv = new SimulatedTv();
        var before = tv.Handler.Requests.Count;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => tv.Client.LaunchApplicationAsync(new TvApplication("x", "Testapp", null)));
        Assert.Contains("ingen startkommando", ex.Message);
        Assert.Equal(before, tv.Handler.Requests.Count);
    }

    // ---------- Ambilight ----------

    [Fact]
    public async Task Ambilight_StroemLaesOgSkriv()
    {
        var tv = new SimulatedTv();
        Assert.True(await tv.Client.GetAmbilightPowerAsync());
        // GET må ikke slukke Ambilight (gammel simulator-fejl).
        Assert.True(tv.Handler.AmbilightPower);
        await tv.Client.SetAmbilightPowerAsync(false);
        Assert.Equal("Off",
            LastPost(tv, "ambilight/power").Json!["power"]!.GetValue<string>());
        Assert.False(await tv.Client.GetAmbilightPowerAsync());
    }

    [Fact]
    public async Task Ambilight_StilPayloadOgRemoteToggle()
    {
        var tv = new SimulatedTv();
        await tv.Client.SetAmbilightStyleAsync("FOLLOW_VIDEO", "GAME");
        var post = LastPost(tv, "ambilight/currentconfiguration");
        Assert.Equal("FOLLOW_VIDEO", post.Json!["styleName"]!.GetValue<string>());
        Assert.False(post.Json["isExpert"]!.GetValue<bool>());
        Assert.Equal("GAME", post.Json["menuSetting"]!.GetValue<string>());

        await tv.Client.SendKeyAsync(Keys.AmbilightOnOff);
        Assert.False(tv.Handler.AmbilightPower);
    }

    // ---------- Transport / fejl ----------

    [Fact]
    public async Task Transport_ForkertPasswordGiverParringsbesked()
    {
        var tv = new SimulatedTv();
        var config = new TvConfig(SimulatedTv.TestHost, null, "bruger", "forkert-nøgle");
        using var client = tv.CreateClient(config);
        var ex = await Assert.ThrowsAsync<TvNotPairedException>(
            () => client.GetVolumeAsync());
        Assert.True(ex.CredentialsRejected);
        Assert.DoesNotContain("<", ex.Message);
    }

    [Fact]
    public async Task Transport_Http500HtmlGiverDanskBesked()
    {
        var handler = new FakeJsonHandler(
            "<html><body><h1>Internal Server Error</h1></body></html>",
            HttpStatusCode.InternalServerError, "text/html");
        using var client = ClientWith(handler);
        var ex = await Assert.ThrowsAsync<IOException>(() => client.GetVolumeAsync());
        Assert.Contains("afviste kommandoen", ex.Message);
        Assert.DoesNotContain("<html", ex.Message);
        Assert.DoesNotContain("Internal Server Error", ex.Message);
    }

    [Fact]
    public async Task Transport_UgyldigJsonGiverDanskBesked()
    {
        var handler = new FakeJsonHandler("dette er ikke json");
        using var client = ClientWith(handler);
        var ex = await Assert.ThrowsAsync<IOException>(() => client.GetVolumeAsync());
        Assert.Contains("ugyldigt svar", ex.Message);
    }

    [Fact]
    public async Task Transport_NetvaerksfejlGiverDanskBesked()
    {
        var handler = new ThrowingHandler(
            new HttpRequestException("Connection refused (192.168.1.50:1926)"));
        using var client = ClientWith(handler);
        var ex = await Assert.ThrowsAsync<IOException>(() => client.GetVolumeAsync());
        Assert.Contains("Ingen kontakt til TV'et", ex.Message);
        Assert.DoesNotContain("Connection refused", ex.Message);
    }

    [Fact]
    public async Task Transport_TimeoutGiverDanskBesked()
    {
        var handler = new ThrowingHandler(new TaskCanceledException("The request timed out"));
        using var client = ClientWith(handler);
        var ex = await Assert.ThrowsAsync<IOException>(() => client.GetVolumeAsync());
        Assert.Contains("svarede ikke i tide", ex.Message);
        Assert.DoesNotContain("timed out", ex.Message);
    }

    [Fact]
    public async Task Transport_KaldSerialiseres()
    {
        var handler = new ConcurrencyHandler();
        var config = new TvConfig(SimulatedTv.TestHost, null, "bruger", "nøgle");
        using var client = new JointSpaceClient(config, handler,
            minRequestInterval: TimeSpan.Zero);
        var tasks = Enumerable.Range(0, 5)
            .Select(_ => client.SendKeyAsync(Keys.CursorDown))
            .ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(1, handler.MaxConcurrent);
    }

    [Fact]
    public async Task Transport_PacingMellemKald()
    {
        var tv = new SimulatedTv();
        using var client = new JointSpaceClient(tv.Config, tv.Handler,
            minRequestInterval: TimeSpan.FromMilliseconds(100));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await client.SendKeyAsync(Keys.CursorUp);
        await client.SendKeyAsync(Keys.CursorUp);
        await client.SendKeyAsync(Keys.CursorUp);
        watch.Stop();
        // 3 kald med 100 ms pacing: mindst ~200 ms mellem første og sidste.
        Assert.True(watch.ElapsedMilliseconds >= 180,
            $"Pacing virkede ikke: {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task System_ApiVersionOvertages()
    {
        var tv = new SimulatedTv();
        var info = await tv.Client.GetSystemAsync();
        Assert.Equal(6, info.ApiVersion);
        Assert.Equal(6, tv.Client.ApiVersion);
        var request = tv.Handler.Requests.Last();
        Assert.Equal("/6/system", request.Path);
        Assert.Equal("GET", request.Method);
    }

    // ---------- Parring ----------

    [Fact]
    public async Task Parring_PayloadsOgSignatur()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);

        var session = await pairing.BeginAsync();
        var request = LastPost(tv, "pair/request");
        var scope = (request.Json!["scope"] as JsonArray)!
            .Select(n => n!.GetValue<string>());
        Assert.Equal(new[] { "read", "write", "control" }, scope);
        var device = request.Json["device"] as JsonObject;
        Assert.Equal(session.DeviceId, device!["id"]!.GetValue<string>());
        Assert.Equal("native", device["type"]!.GetValue<string>());

        // PIN med mellemrum trimmes, som referenceklienten gør.
        var granted = await pairing.GrantAsync(session, $" {tv.Handler.ExpectedPin} ");
        var grant = LastPost(tv, "pair/grant");
        var auth = grant.Json!["auth"] as JsonObject;
        Assert.Equal("1", auth!["auth_AppId"]!.GetValue<string>());
        Assert.Equal(tv.Handler.ExpectedPin, auth["pin"]!.GetValue<string>());
        Assert.Equal(session.Timestamp, auth["auth_timestamp"]!.GetValue<long>());
        Assert.Equal(
            Pairing.ComputeSignature(session.Timestamp, tv.Handler.ExpectedPin),
            auth["auth_signature"]!.GetValue<string>());
        Assert.True(granted.HasCredentials);
    }

    [Fact]
    public async Task Parring_ForkertPinDanskBesked()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);
        var session = await pairing.BeginAsync();
        var ex = await Assert.ThrowsAsync<IOException>(
            () => pairing.GrantAsync(session, "9999"));
        Assert.Contains("afviste PIN-koden", ex.Message);
    }

    [Fact]
    public async Task Parring_RequestUdenDataDanskBesked()
    {
        var handler = new FakeJsonHandler(
            """{"error_id":"PAIRING_NOT_ALLOWED","error_text":"Pairing not allowed"}""");
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var client = new JointSpaceClient(anon, handler,
            minRequestInterval: TimeSpan.Zero);
        var pairing = new Pairing(client);
        var ex = await Assert.ThrowsAsync<IOException>(() => pairing.BeginAsync());
        Assert.Contains("ingen parringsdata", ex.Message);
        Assert.DoesNotContain("Pairing not allowed", ex.Message);
    }

    // ---------- Wake-on-LAN / MAC ----------

    [Fact]
    public void Wol_NormalizeMacAfviserSkrald()
    {
        Assert.Equal("001122334455", WakeOnLan.NormalizeMac("00:11:22:33:44:55"));
        Assert.Equal("001122334455", WakeOnLan.NormalizeMac("00-11-22-33-44-55"));
        Assert.Throws<ArgumentException>(() => WakeOnLan.NormalizeMac("zz001122334455zz"));
        Assert.Throws<ArgumentException>(() => WakeOnLan.NormalizeMac("00:11:22:33:44"));
        Assert.Throws<ArgumentException>(() => WakeOnLan.NormalizeMac(""));
    }

    [Fact]
    public void MacLookup_ParserWindowsOgLinux()
    {
        var windows =
            "Interface: 192.168.1.10 --- 0x6\n" +
            "  Internet Address      Physical Address      Type\n" +
            "  192.168.1.1           00-aa-bb-cc-dd-ee     dynamic\n" +
            "  192.168.1.50          00-11-22-33-44-55     dynamic\n" +
            "  192.168.1.255         ff-ff-ff-ff-ff-ff     static\n";
        Assert.Equal("00:11:22:33:44:55", MacLookup.ParseArpTable(windows, "192.168.1.50"));
        Assert.Null(MacLookup.ParseArpTable(windows, "192.168.1.5"));
        Assert.Null(MacLookup.ParseArpTable(windows, "192.168.1.255"));

        var linux = "tv (192.168.1.50) at 00:11:22:33:44:55 [ether] on eth0\n";
        Assert.Equal("00:11:22:33:44:55", MacLookup.ParseArpTable(linux, "192.168.1.50"));
        Assert.Null(MacLookup.ParseArpTable(linux, "8.8.8.8"));
    }

    [Fact]
    public async Task Wol_UdenMacDanskBesked()
    {
        var tv = new SimulatedTv();
        var config = new TvConfig(SimulatedTv.TestHost, null, "bruger", tv.Handler.SimAuthKey);
        using var client = tv.CreateClient(config);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.WakeAsync());
        Assert.Contains("MAC-adresse kendes ikke", ex.Message);
    }

    // ---------- Discovery ----------

    [Fact]
    public void Discovery_NavnOgSerienummerAleneErIkkePhilips()
    {
        Assert.False(TvDiscovery.IdentifySystemJson(
            """{"name":"Router","serialnumber":"ABC123"}""").IsPhilips);
        Assert.True(TvDiscovery.IdentifySystemJson(
            """{"name":"TV","model":"65OLED865/12","softwareversion":"TPM191E","serialnumber":"ABC"}""")
            .IsPhilips);
    }

    // ---------- Konfiguration / favoritter ----------

    [Fact]
    public void Config_BeskadigetFilVaelterIkkeOpstart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"philips-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.local.json"), "{ikke json");
            // Ingen host: dansk InvalidOperationException, ikke JsonException.
            var ex = Assert.Throws<InvalidOperationException>(() => TvConfig.Load(dir));
            Assert.Contains("TV-adresse mangler", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Favoritter_BeskadigetFilGiverTomtSaet()
    {
        var file = Path.Combine(Path.GetTempPath(), $"fav-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, "ikke json");
            var store = new FavoritesStore(file);
            Assert.Empty(store.Favorites);
            store.Set(101, true);
            Assert.True(new FavoritesStore(file).IsFavorite(101));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    // ---------- ADB ----------

    private sealed class FakeRunner : IProcessRunner
    {
        public Func<string[], ProcessResult> Respond { get; set; } =
            _ => new ProcessResult(0, "");
        public Exception? Throw { get; set; }

        public Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args,
            IProgress<string>? progress = null, CancellationToken ct = default)
        {
            if (Throw is not null) throw Throw;
            return Task.FromResult(Respond(args.ToArray()));
        }
    }

    [Fact]
    public async Task Adb_OffentligAdresseAfvises()
    {
        var service = new AdbService(new FakeRunner(), localAppDataDir: Path.GetTempPath(),
            pathEnv: "");
        var ex = await Assert.ThrowsAsync<IOException>(
            () => service.ConnectToTvAsync("adb.exe", "8.8.8.8"));
        Assert.Contains("privat LAN-adresse", ex.Message);
    }

    [Fact]
    public async Task Adb_InstallProgressErKunDansk()
    {
        var apk = Path.Combine(Path.GetTempPath(), $"test-{Guid.NewGuid():N}.apk");
        await File.WriteAllBytesAsync(apk, new byte[] { 1, 2, 3 });
        var fakeAdb = Path.Combine(Path.GetTempPath(), "adb.exe");
        if (!File.Exists(fakeAdb)) await File.WriteAllBytesAsync(fakeAdb, Array.Empty<byte>());
        try
        {
            var runner = new FakeRunner
            {
                Respond = args => args switch
                {
                    ["devices"] => new ProcessResult(0,
                        "List of devices attached\n192.168.1.50:5555\tdevice\n"),
                    ["-s", _, "install", "-r", _] => new ProcessResult(0,
                        "Performing Streamed Install\nSuccess"),
                    _ => new ProcessResult(0, "")
                }
            };
            var service = new AdbService(runner, localAppDataDir: Path.GetTempPath(),
                pathEnv: Path.GetTempPath());
            var messages = new List<string>();
            var progress = new Progress<string>(messages.Add);
            var (ok, message) = await service.InstallApkAsync(apk, "192.168.1.50", progress);
            Assert.True(ok, message);
            Assert.All(messages, m =>
            {
                Assert.DoesNotContain("Performing", m);
                Assert.DoesNotContain("connected to", m);
                Assert.DoesNotContain("Success", m);
            });
        }
        finally
        {
            File.Delete(apk);
        }
    }

    [Fact]
    public void Adb_UkendtInstallFejlViserIkkeEngelskDetalje()
    {
        var (ok, message) = AdbService.ParseInstallResult(
            new ProcessResult(1,
                "adb: failed to install app.apk: Failure [INSTALL_FAILED_TEST_ONLY: some english detail]"),
            "app.apk");
        Assert.False(ok);
        Assert.Contains("INSTALL_FAILED_TEST_ONLY", message);
        Assert.DoesNotContain("english detail", message);
        Assert.DoesNotContain("failed to install", message);
    }

    [Fact]
    public async Task Adb_CheckMedVaeltendeRunnerGiverDanskSvar()
    {
        var fakeAdb = Path.Combine(Path.GetTempPath(), "adb.exe");
        if (!File.Exists(fakeAdb)) await File.WriteAllBytesAsync(fakeAdb, Array.Empty<byte>());
        var runner = new FakeRunner
        {
            Throw = new System.ComponentModel.Win32Exception("The system cannot find the file")
        };
        var service = new AdbService(runner, localAppDataDir: Path.GetTempPath(),
            pathEnv: Path.GetTempPath());
        var (ok, message) = await service.CheckAsync("192.168.1.50");
        Assert.False(ok);
        Assert.DoesNotContain("cannot find", message);
    }

    // ---------- EPG ----------

    [Fact]
    public async Task Epg_CacheSkrivefejlKassererIkkeFriskGuide()
    {
        // Tidsuafhængig fixture: programmet ligger relativt til nu, så det
        // altid er inden for EPG-cachens 12-timers vindue (keepFrom = nu-12t).
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var stop = start.AddHours(1);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <tv><programme start="{start:yyyyMMddHHmmss} +0000" stop="{stop:yyyyMMddHHmmss} +0000" channel="DR1.dk">
            <title>Aftennyheder</title></programme></tv>
            """;
        var handler = new GzipHandler(xml);
        using var http = new HttpClient(handler);
        // Cache-stien er en mappe: skrivning fejler, guiden skal bruges alligevel.
        var cacheDir = Path.Combine(Path.GetTempPath(), $"epg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            var service = new EpgService(http, cacheDir, "https://example.invalid/feed.gz");
            var guide = await service.GetGuideAsync(forceRefresh: true);
            Assert.NotNull(guide);
            Assert.Equal(1, guide!.ChannelCount);
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }
    }

    // ---------- Fake handlers ----------

    private static JointSpaceClient ClientWith(HttpMessageHandler handler)
    {
        var config = new TvConfig(SimulatedTv.TestHost, null, "bruger", "nøgle");
        return new JointSpaceClient(config, handler, minRequestInterval: TimeSpan.Zero);
    }

    /// <summary>Svarer altid med samme body/status (digest-runden springes over,
    /// fordi handleren ikke udfordrer med 401).</summary>
    private sealed class FakeJsonHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly HttpStatusCode _status;
        private readonly string _mediaType;

        public FakeJsonHandler(string body, HttpStatusCode status = HttpStatusCode.OK,
            string mediaType = "application/json")
        {
            _body = body;
            _status = status;
            _mediaType = mediaType;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, _mediaType)
            });
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;
        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw _exception;
    }

    private sealed class ConcurrencyHandler : HttpMessageHandler
    {
        private int _inFlight;
        public int MaxConcurrent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref _inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class GzipHandler : HttpMessageHandler
    {
        private readonly string _xml;
        public GzipHandler(string xml) => _xml = xml;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionMode.Compress,
                       leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(_xml);
                gzip.Write(bytes, 0, bytes.Length);
            }
            compressed.Position = 0;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(compressed)
            });
        }
    }
}
