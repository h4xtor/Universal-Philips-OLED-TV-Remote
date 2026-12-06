using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Models;

namespace PhilipsRemote.App;

public partial class MainWindow : Window
{
    private JointSpaceClient? _client;
    private TvConfig? _config;
    private readonly FavoritesStore _favorites;
    private readonly AdbService _adb = new();
    private readonly ObservableCollection<Channel> _channels = new();
    private readonly ObservableCollection<TvApplication> _apps = new();
    private IReadOnlyList<AmbilightStyle> _styles = Array.Empty<AmbilightStyle>();
    private bool _muted;
    private bool _suppressVolumeEvent;
    private string? _apkPath;
    private Pairing? _pairing;
    private Pairing.PairSession? _pairSession;
    private JointSpaceClient? _pairingClient;

    public MainWindow()
    {
        InitializeComponent();

        var favoritesFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhilipsRemote", "favorites.json");
        _favorites = new FavoritesStore(favoritesFile);
        ChannelList.ItemsSource = _channels;
        AppList.ItemsSource = _apps;

        try
        {
            // TV-adresse og credentials læses kun fra lokal konfiguration
            // (miljøvariabler eller appsettings.local.json) — aldrig fra repoet.
            var config = TvConfig.Load();
            _config = config;
            PairHostText.Text = config.Host;
            _client = CreateClient(config);
            SetStatus($"Forbundet til TV på {config.Host} (lokal konfiguration).");
            _ = RefreshStateAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"Ingen TV-konfiguration: {ex.Message} — brug fanen Parring.");
            TvStateText.Text = "TV: ikke konfigureret";
        }
    }

    /// <summary>
    /// Opret en klient med TOFU-pinning: ved første forbindelse gemmes TV'ets
    /// certifikatfingeraftryk i den lokale konfiguration, så senere sikre kald
    /// afviser et ændret certifikat, indtil pinnen nulstilles eksplicit.
    /// </summary>
    private JointSpaceClient CreateClient(TvConfig config) =>
        new(config, fingerprint =>
        {
            try
            {
                // Gem kun pinnen, hvis denne klient stadig er den aktive
                // konfiguration (ellers er der parret en ny i mellemtiden).
                if (_config == config)
                {
                    _config = config.WithPinnedFingerprint(fingerprint);
                    _config.Save();
                }
            }
            catch (Exception ex)
            {
                SetStatus($"Kunne ikke gemme certifikatpin: {ex.Message}");
            }
        });

    // ---------- Hjælpere ----------

    private void SetStatus(string text) => StatusText.Text = text;

    private async Task RunTvAsync(Func<JointSpaceClient, Task> action, string description)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret."); return; }
        try
        {
            await action(_client);
            SetStatus($"{description} — sendt.");
        }
        catch (Exception ex)
        {
            SetStatus($"{description} fejlede: {ex.Message}");
        }
    }

    private async Task RefreshStateAsync()
    {
        if (_client is null) return;
        try
        {
            var info = await _client.GetSystemAsync();
            TvStateText.Text = info.IsReachable ? $"TV: {info.Name}" : "TV: ingen kontakt";
            var volume = await _client.GetVolumeAsync();
            _muted = volume.Muted;
            _suppressVolumeEvent = true;
            VolumeSlider.Value = volume.Current;
            _suppressVolumeEvent = false;
            VolumeText.Text = volume.Current.ToString();
            MuteButton.Content = _muted ? "🔊 Slå lyd til" : "🔇 Mute";
            var current = await _client.GetCurrentChannelAsync();
            ChannelText.Text = current is null ? "Kanal: –" : $"Kanal: {current.Preset} · {current.Name}";
        }
        catch (Exception ex)
        {
            TvStateText.Text = "TV: ingen kontakt";
            SetStatus($"Kunne ikke hente TV-status: {ex.Message}");
        }
    }

    // ---------- Strøm ----------

    private async void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.Standby), "Tænd/standby");
        await RefreshStateAsync();
    }

    private async void WakeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret."); return; }
        try
        {
            var woke = await _client.WakeAsync();
            SetStatus(woke ? "TV vågnede (WOL + probe)." : "WOL sendt, men TV svarede ikke på probe — se PLAN.md om fysisk test.");
        }
        catch (Exception ex)
        {
            SetStatus($"WOL fejlede: {ex.Message}");
        }
        await RefreshStateAsync();
    }

    // ---------- Lyd ----------

    private async void VolumeUp_Click(object sender, RoutedEventArgs e) =>
        await RunTvAsync(async c => { await c.SendKeyAsync(Keys.VolumeUp); await RefreshStateAsync(); }, "Lyd op");

    private async void VolumeDown_Click(object sender, RoutedEventArgs e) =>
        await RunTvAsync(async c => { await c.SendKeyAsync(Keys.VolumeDown); await RefreshStateAsync(); }, "Lyd ned");

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.Mute), "Mute");
        await RefreshStateAsync();
    }

    private async void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _client is null) return;
        VolumeText.Text = ((int)e.NewValue).ToString();
        await RunTvAsync(c => c.SetVolumeAsync((int)e.NewValue), "Sæt lydstyrke");
    }

    // ---------- Kanal / kilde ----------

    private async void ChannelUp_Click(object sender, RoutedEventArgs e)
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.ChannelStepUp), "Kanal op");
        await RefreshStateAsync();
    }

    private async void ChannelDown_Click(object sender, RoutedEventArgs e)
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.ChannelStepDown), "Kanal ned");
        await RefreshStateAsync();
    }

    private async void LiveTv_Click(object sender, RoutedEventArgs e) =>
        await RunTvAsync(c => c.SelectLiveTvAsync(), "Live TV");

    private async void Hdmi_Click(object sender, RoutedEventArgs e)
    {
        var hdmi = int.Parse((string)((Button)sender).Tag);
        await RunTvAsync(c => c.SelectHdmiAsync(hdmi), $"HDMI {hdmi}");
    }

    // ---------- Navigation ----------

    private async void Nav_Click(object sender, RoutedEventArgs e)
    {
        var key = (string)((Button)sender).Tag;
        await RunTvAsync(c => c.SendKeyAsync(key), $"Tast {key}");
    }

    // ---------- Kanaler / favoritter ----------

    private async void RefreshChannels_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret."); return; }
        try
        {
            var channels = await _client.GetChannelsAsync();
            _channels.Clear();
            foreach (var ch in channels)
            {
                var withFavorite = ch with { IsFavorite = _favorites.IsFavorite(ch.Ccid) };
                if (OnlyFavoritesCheck.IsChecked == true && !withFavorite.IsFavorite) continue;
                _channels.Add(withFavorite);
            }
            SetStatus($"{_channels.Count} kanaler hentet.");
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente kanaler: {ex.Message}");
        }
    }

    private void FavoritesFilter_Changed(object sender, RoutedEventArgs e) =>
        RefreshChannels_Click(sender, e);

    private void Favorite_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Channel channel } checkBox)
            _favorites.Set(channel.Ccid, checkBox.IsChecked == true);
    }

    private async void ChannelList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel channel)
            await RunTvAsync(async c => { await c.TuneChannelAsync(channel); await RefreshStateAsync(); },
                $"Stil ind på {channel.Name}");
    }

    // ---------- Apps ----------

    private async void RefreshApps_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret."); return; }
        try
        {
            var apps = await _client.GetApplicationsAsync();
            _apps.Clear();
            foreach (var app in apps) _apps.Add(app);
            SetStatus($"{_apps.Count} apps hentet.");
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente apps: {ex.Message}");
        }
    }

    private async void AppList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (AppList.SelectedItem is TvApplication app)
            await RunTvAsync(c => c.LaunchApplicationAsync(app), $"Start {app.Label}");
    }

    // ---------- Ambilight ----------

    private async void RefreshAmbilight_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret."); return; }
        try
        {
            _styles = await _client.GetAmbilightStylesAsync();
            AmbilightStyleCombo.ItemsSource = _styles.Select(s => s.StyleName).ToList();
            var current = await _client.GetAmbilightConfigurationAsync();
            AmbilightStyleCombo.SelectedItem = current.StyleName;
            UpdateAmbilightSettings(current.StyleName, current.MenuSetting);
            SetStatus("Ambilight-stile hentet.");
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente Ambilight: {ex.Message}");
        }
    }

    private void UpdateAmbilightSettings(string? styleName, string? selected)
    {
        var style = _styles.FirstOrDefault(s => s.StyleName == styleName);
        AmbilightSettingCombo.ItemsSource = style?.Algorithms ?? Array.Empty<string>();
        if (selected is not null) AmbilightSettingCombo.SelectedItem = selected;
    }

    private async void ApplyAmbilight_Click(object sender, RoutedEventArgs e)
    {
        if (AmbilightStyleCombo.SelectedItem is string style &&
            AmbilightSettingCombo.SelectedItem is string setting)
        {
            await RunTvAsync(c => c.SetAmbilightStyleAsync(style, setting), $"Ambilight {style}/{setting}");
        }
        else
        {
            SetStatus("Vælg stil og indstilling først (Opdatér stile).");
        }
    }

    private bool _ambilightOn = true;

    private async void AmbilightPower_Click(object sender, RoutedEventArgs e)
    {
        _ambilightOn = !_ambilightOn;
        await RunTvAsync(c => c.SetAmbilightPowerAsync(_ambilightOn), "Ambilight strøm");
        AmbilightPowerButton.Content = _ambilightOn ? "Ambilight: Til" : "Ambilight: Fra";
    }

    // ---------- APK (ADB) ----------

    private void PickApk_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Android-pakke (*.apk)|*.apk" };
        if (dialog.ShowDialog() == true)
        {
            _apkPath = dialog.FileName;
            ApkPathText.Text = System.IO.Path.GetFileName(_apkPath);
            InstallApkButton.IsEnabled = true;
        }
    }

    private async void CheckAdb_Click(object sender, RoutedEventArgs e)
    {
        var (_, message) = await _adb.CheckDevicesAsync();
        AdbStatusText.Text = message;
        SetStatus(message);
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        if (_apkPath is null) { SetStatus("Vælg en APK først."); return; }
        var (_, message) = await _adb.InstallApkAsync(_apkPath);
        SetStatus(message);
    }

    // ---------- Parring (PIN) ----------

    private async void StartPairing_Click(object sender, RoutedEventArgs e)
    {
        var host = PairHostText.Text.Trim();
        if (host.Length == 0 && _config is not null) host = _config.Host;
        if (host.Length == 0)
        {
            PairStatusText.Text = "Indtast TV-adressen først.";
            return;
        }

        try
        {
            _pairingClient?.Dispose();
            // Kendt certifikatpin for samme TV bæres med, så parringen ikke
            // stille accepterer et ændret certifikat (TOFU gælder også her).
            var knownPin = _config is not null && _config.Host == host
                ? _config.PinnedFingerprint : null;
            var anonConfig = new TvConfig(host, null, null, null, knownPin);
            _pairingClient = new JointSpaceClient(anonConfig);
            _pairing = new Pairing(_pairingClient);
            PairStatusText.Text = "Sender pair/request — TV'et viser snart en PIN…";
            _pairSession = await _pairing.BeginAsync();
            PairStatusText.Text = $"PIN vises på TV'et nu — indtast de 4 cifre inden for {_pairSession.TimeoutSeconds} sek.";
            PairPinText.IsEnabled = true;
            ConfirmPairingButton.IsEnabled = true;
            PairPinText.Focus();
        }
        catch (Exception ex)
        {
            PairStatusText.Text = $"Parring kunne ikke startes: {ex.Message}";
            PairPinText.IsEnabled = false;
            ConfirmPairingButton.IsEnabled = false;
        }
    }

    private async void ConfirmPairing_Click(object sender, RoutedEventArgs e)
    {
        if (_pairing is null || _pairSession is null)
        {
            PairStatusText.Text = "Start parringen først.";
            return;
        }
        var pin = PairPinText.Text.Trim();
        try
        {
            var granted = await _pairing.GrantAsync(_pairSession, pin);
            // Bevar evt. MAC-adresse fra den hidtidige konfiguration.
            var saved = new TvConfig(granted.Host, _config?.MacAddress,
                granted.Username, granted.AuthKey, granted.PinnedFingerprint);
            saved.Save();
            _config = saved;
            _client?.Dispose();
            _client = CreateClient(saved);
            PairStatusText.Text = "Parret og gemt lokalt. App'en er nu forbundet til TV'et.";
            SetStatus("Parret og gemt lokalt (appsettings.local.json).");
            PairPinText.Text = "";
            PairPinText.IsEnabled = false;
            ConfirmPairingButton.IsEnabled = false;
            _pairing = null;
            _pairSession = null;
            _pairingClient?.Dispose();
            _pairingClient = null;
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            PairStatusText.Text = $"Parring fejlede: {ex.Message}";
        }
    }

    private void ResetPin_Click(object sender, RoutedEventArgs e)
    {
        if (_config is null)
        {
            PairStatusText.Text = "Ingen konfiguration at nulstille pinnen for.";
            return;
        }
        _config = _config.WithPinnedFingerprint(null);
        _config.Save();
        _client?.Dispose();
        _client = CreateClient(_config);
        PairStatusText.Text = "Certifikatpin nulstillet. Næste forbindelse pinner TV'ets certifikat igen — kun på betroet netværk.";
        SetStatus("Certifikatpin nulstillet.");
    }
}
