using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Simulator;

namespace PhilipsRemote.Tests;

/// <summary>Integrationstests: JointSpaceClient mod det simulerede TV.</summary>
public class SimulatorTests
{
    [Fact]
    public async Task System_ReturnererSimuleretTv()
    {
        var tv = new SimulatedTv();
        var info = await tv.Client.GetSystemAsync();
        Assert.True(info.IsReachable);
        Assert.Contains("Simuleret", info.Name);
    }

    [Fact]
    public async Task SikreKald_BrugerDigest()
    {
        var tv = new SimulatedTv();
        await tv.Client.GetVolumeAsync();
        Assert.True(tv.Handler.SawDigestAuthorization);
    }

    [Fact]
    public async Task Volume_SætOgLæs()
    {
        var tv = new SimulatedTv();
        await tv.Client.SetVolumeAsync(40);
        var volume = await tv.Client.GetVolumeAsync();
        Assert.Equal(40, volume.Current);
        Assert.False(volume.Muted);
    }

    [Fact]
    public async Task Volume_KlemmesTilTvetsMax()
    {
        // Rigtige Philips-TV har typisk max 60, ikke 100 — klienten skal
        // klemme til TV'ets eget max fra GET audio/volume.
        var tv = new SimulatedTv();
        await tv.Client.SetVolumeAsync(250);
        Assert.Equal(tv.Handler.VolumeMax, (await tv.Client.GetVolumeAsync()).Current);
        await tv.Client.SetVolumeAsync(-5);
        Assert.Equal(0, (await tv.Client.GetVolumeAsync()).Current);
    }

    [Fact]
    public async Task Taster_VolumeUpOgMute()
    {
        var tv = new SimulatedTv();
        await tv.Client.SendKeyAsync(Keys.VolumeUp);
        Assert.Equal(26, tv.Handler.Volume);
        await tv.Client.SendKeyAsync(Keys.Mute);
        Assert.True(tv.Handler.Muted);
        Assert.Equal(Keys.Mute, tv.Handler.LastKey);
    }

    [Fact]
    public async Task Standby_SkifterStrømtilstand()
    {
        var tv = new SimulatedTv();
        Assert.True(tv.Handler.IsOn);
        await tv.Client.SendKeyAsync(Keys.Standby);
        Assert.False(tv.Handler.IsOn);
        Assert.False(await tv.Client.GetPowerStateAsync());
        // I standby afviser TV'et tastekald; tænd sker via powerstate/WOL.
        await Assert.ThrowsAsync<IOException>(
            () => tv.Client.SendKeyAsync(Keys.Standby));
        await tv.Client.SetPowerStateAsync(true);
        Assert.True(tv.Handler.IsOn);
        Assert.True(await tv.Client.GetPowerStateAsync());
    }

    [Fact]
    public async Task Kanaler_ListeOgStilInd()
    {
        var tv = new SimulatedTv();
        var channels = await tv.Client.GetChannelsAsync();
        Assert.Equal(5, channels.Count);
        Assert.Equal(1, channels[0].Preset);

        await tv.Client.TuneChannelAsync(channels[2]);
        var current = await tv.Client.GetCurrentChannelAsync();
        Assert.NotNull(current);
        Assert.Equal(channels[2].Ccid, current!.Ccid);
    }

    [Fact]
    public async Task KanalStep_SkifterKanal()
    {
        var tv = new SimulatedTv();
        await tv.Client.SendKeyAsync(Keys.ChannelStepUp);
        var current = await tv.Client.GetCurrentChannelAsync();
        Assert.Equal(102, current!.Ccid);
    }

    [Fact]
    public async Task Apps_ListeOgStart()
    {
        var tv = new SimulatedTv();
        var apps = await tv.Client.GetApplicationsAsync();
        Assert.Equal(3, apps.Count);
        await tv.Client.LaunchApplicationAsync(apps[0]);
        Assert.NotNull(tv.Handler.LastLaunchedAppId);
    }

    [Fact]
    public async Task Hdmi_VælgerPassthroughUri()
    {
        var tv = new SimulatedTv();
        await tv.Client.SelectHdmiAsync(2);
        Assert.Equal("content://android.media.tv/passthrough/HW6", tv.Handler.LastLaunchUri);
        await tv.Client.SelectLiveTvAsync();
        Assert.Equal("content://android.media.tv/channel", tv.Handler.LastLaunchUri);
    }

    [Fact]
    public async Task Ambilight_StileKonfigurationOgStrøm()
    {
        var tv = new SimulatedTv();
        var styles = await tv.Client.GetAmbilightStylesAsync();
        Assert.Equal(3, styles.Count);
        Assert.Contains(styles, s => s.StyleName == "FOLLOW_VIDEO" && s.Algorithms.Contains("GAME"));

        await tv.Client.SetAmbilightStyleAsync("FOLLOW_AUDIO", "PARTY");
        var config = await tv.Client.GetAmbilightConfigurationAsync();
        Assert.Equal("FOLLOW_AUDIO", config.StyleName);
        Assert.Equal("PARTY", config.MenuSetting);

        await tv.Client.SetAmbilightPowerAsync(false);
        Assert.False(tv.Handler.AmbilightPower);
    }

    [Fact]
    public async Task Parring_BeginOgGrantMedKorrektPin()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);

        var session = await pairing.BeginAsync();
        Assert.Equal(tv.Handler.SimAuthKey, session.AuthKey);

        var granted = await pairing.GrantAsync(session, tv.Handler.ExpectedPin);
        Assert.Equal(session.DeviceId, granted.Username);
        Assert.Equal(session.AuthKey, granted.AuthKey);
    }

    [Fact]
    public async Task Parring_BevarerCertifikatpin()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null, "pinned-fingerprint-test");
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);

        var session = await pairing.BeginAsync();
        var granted = await pairing.GrantAsync(session, tv.Handler.ExpectedPin);
        Assert.Equal("pinned-fingerprint-test", granted.PinnedFingerprint);
        Assert.Equal(session.DeviceId, granted.Username);
    }

    [Fact]
    public async Task Parring_ForkertPinAfvises()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);

        var session = await pairing.BeginAsync();
        await Assert.ThrowsAsync<IOException>(() => pairing.GrantAsync(session, "9999"));
    }
}

public class FavoritesStoreTests
{
    [Fact]
    public void Toggle_GemmerOgGenindlæser()
    {
        var file = Path.Combine(Path.GetTempPath(), $"favorites-{Guid.NewGuid():N}.json");
        try
        {
            var store = new FavoritesStore(file);
            Assert.False(store.IsFavorite(101));
            store.Toggle(101);
            store.Toggle(103);
            store.Toggle(103); // fra igen
            Assert.True(store.IsFavorite(101));
            Assert.False(store.IsFavorite(103));

            var reloaded = new FavoritesStore(file);
            Assert.True(reloaded.IsFavorite(101));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }
}
