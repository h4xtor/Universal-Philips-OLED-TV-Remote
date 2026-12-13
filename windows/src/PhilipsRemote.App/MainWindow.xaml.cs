using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.Epg;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Models;
using PhilipsRemote.Core.Network;

namespace PhilipsRemote.App;

/// <summary>
/// Hovedvindue i Stuekonsol-stilen (TV'et som hovedperson med Ambilight-glød
/// og kanalstribe øverst; fanerne Styring / Kanaler / TV-Guide / Apps / Ambilight /
/// Parring &amp; APK skifter kun fjernbetjeningens indhold). Kun UI og
/// navigation er redesignet — al TV-logik går stadig gennem JointSpaceClient,
/// Pairing, FavoritesStore og AdbService som før.
/// </summary>
public partial class MainWindow : Window
{
    private JointSpaceClient? _client;
    private TvConfig? _config;
    private readonly FavoritesStore _favorites;
    private readonly AdbService _adb = new();
    private readonly ObservableCollection<Channel> _channels = new();
    private readonly List<Channel> _allChannels = new();
    private readonly ObservableCollection<TvApplication> _apps = new();
    private IReadOnlyList<AmbilightStyle> _styles = Array.Empty<AmbilightStyle>();
    private bool _muted;
    private bool _suppressVolumeEvent;
    private bool _ambilightOn = true;
    private string? _apkPath;
    private string _ambiSetting = "NATURAL";
    private bool _tvOn = true;
    private int? _currentCcid;
    private bool _discovering;
    private readonly EpgService _epg;
    private readonly ObservableCollection<GuideRow> _guideRows = new();

    /// <summary>Én række i TV-guiden: YouSee-kanal + nu/næste som tekst.</summary>
    public sealed record GuideRow(string NumberText, int? Preset, string Name,
                                  string NowText, string NextText);

    private readonly List<GuideRow> _allGuideRows = new();

    public MainWindow()
    {
        InitializeComponent();

        var favoritesFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhilipsRemote", "favorites.json");
        _favorites = new FavoritesStore(favoritesFile);
        ChannelList.ItemsSource = _channels;

        // TV-guide: cache lokalt, så guiden virker ved opstart uden net;
        // frisk data hentes live fra EPGShare01-feedet i baggrunden.
        var epgCacheFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhilipsRemote", "epg-cache.json");
        _epg = new EpgService(new HttpClient(), epgCacheFile);
        GuideList.ItemsSource = _guideRows;
        _ = LoadGuideAsync();

        try
        {
            // TV-adresse og credentials læses kun fra lokal konfiguration
            // (miljøvariabler eller appsettings.local.json) — aldrig fra repoet.
            var config = TvConfig.Load();
            _config = config;
            TargetHostText.Text = config.Host;
            _client = CreateClient(config);
            SetStatus($"Forbundet til TV på {config.Host} (lokal konfiguration).");
            _ = StartupConnectAsync();
        }
        catch (Exception)
        {
            // Ingen gemt konfiguration: Søg automatisk efter TV'et på netværket
            // (SSDP) i stedet for at kræve en manuel adresse.
            _ = DiscoverAndConnectAsync();
        }
    }

    /// <summary>
    /// Opstart med gemt konfiguration: prøv den gemte adresse først; svarer
    /// TV'et ikke (fx ny IP fra routeren), søges der automatisk på netværket.
    /// </summary>
    private async Task StartupConnectAsync()
    {
        await RefreshStateAsync();
        if (!_tvOn)
        {
            SetStatus("Det gemte TV svarer ikke — søger efter TV på netværket …");
            await DiscoverAndConnectAsync();
        }
    }

    /// <summary>
    /// Automatisk TV-søgning (opstart uden konfiguration, gemt TV svarer
    /// ikke, eller SØG TV-knappen): SSDP med flere søgemål, verifikation via
    /// JointSpace /system og subnet-scan som fallback, hvis multicast er
    /// blokeret. Fundet TV gemmes i lokal konfiguration. Findes intet TV,
    /// vises konkrete tjek og manuel indtastning i TARGET/PAR TV.
    /// </summary>
    private async Task DiscoverAndConnectAsync()
    {
        if (_discovering) return;
        _discovering = true;
        try
        {
            SetOnline(false);
            var progress = new Progress<string>(SetStatus);
            var found = await TvDiscovery.DiscoverAsync(TimeSpan.FromSeconds(30), progress);
            if (found.Count == 0)
            {
                SetStatus("Intet Philips-TV fundet på netværket. Tjek: TV'et er tændt og på " +
                          "samme netværk som computeren, netværksstandby er slået til på TV'et " +
                          "(Indstillinger → Netværk), og tillad appen i Windows Firewall. " +
                          "Du kan også indtaste TV'ets IP-adresse i TARGET og trykke CONNECT.");
                return;
            }
            var tv = found[0];
            var sameHost = _config is not null &&
                string.Equals(_config.Host, tv.Host, StringComparison.OrdinalIgnoreCase);
            var config = new TvConfig(tv.Host, _config?.MacAddress, _config?.Username, _config?.AuthKey,
                sameHost ? _config?.PinnedFingerprint : null);
            try { config.Save(); }
            catch (Exception) { /* gemning er bedst-muligt; forbindelsen virker alligevel */ }
            _config = config;
            TargetHostText.Text = tv.Host;
            _client?.Dispose();
            _client = CreateClient(config);
            var label = tv.Name is not null
                ? $"{tv.Name}{(tv.Model is not null ? $" ({tv.Model})" : "")}"
                : "Philips TV";
            SetStatus($"TV fundet: {label} på {tv.Host}" +
                      (config.HasCredentials ? " — forbinder." : " — brug PAR TV for at parre."));
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"TV-søgning fejlede: {ex.Message} — indtast adressen i TARGET eller brug PAR TV.");
        }
        finally
        {
            _discovering = false;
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

    private void SetStatus(string text) =>
        StatusText.Text = $"[{DateTime.Now:HH:mm:ss}] {text}";

    private void SetOnline(bool online)
    {
        OnlineEllipse.Fill = (Brush)FindResource(online ? "GreenBrush" : "RedBrush");
        OnlineText.Text = online ? "ONLINE" : "OFFLINE";
        OnlineText.Foreground = (Brush)FindResource(online ? "GreenBrush" : "RedBrush");
    }

    private async Task RunTvAsync(Func<JointSpaceClient, Task> action, string description)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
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
            var watch = Stopwatch.StartNew();
            var info = await _client.GetSystemAsync();
            watch.Stop();
            LatencyText.Text = watch.ElapsedMilliseconds.ToString();
            ApiText.Text = info.SoftwareVersion is { Length: > 0 } version ? $"API {version}" : "API 6";
            SetOnline(info.IsReachable);
            _tvOn = info.IsReachable;
            if (!info.IsReachable) SetStatus("TV svarede ikke på system-probe.");

            var volume = await _client.GetVolumeAsync();
            _muted = volume.Muted;
            _suppressVolumeEvent = true;
            VolumeSlider.Value = volume.Current;
            _suppressVolumeEvent = false;
            VolumeText.Text = $"VOL {volume.Current}";
            MuteButton.Content = _muted ? "MUTED" : "MUTE";

            var current = await _client.GetCurrentChannelAsync();
            _currentCcid = current?.Ccid;
            if (current is null)
            {
                CurrentChannelHeaderText.Text = "CH – // –";
                ChannelPresetText.Text = "CH –";
                ChannelNameText.Text = "–";
            }
            else
            {
                CurrentChannelHeaderText.Text = $"Nu: CH {current.Preset} // {current.Name}";
                ChannelPresetText.Text = $"CH {current.Preset}";
                ChannelNameText.Text = current.Name;
                // Fremhæv aktuel kanal i Kanaler, hvis listen er hentet.
                var shown = _channels.FirstOrDefault(c => c.Ccid == current.Ccid);
                if (shown is not null) ChannelList.SelectedItem = shown;
            }
            TvScreenInfoText.Text = !_tvOn
                ? "TV på standby — tryk VÆK (WOL) for at vække det."
                : current is null
                    ? $"Live TV · VOL {volume.Current}"
                    : $"Kilde: Live TV · VOL {volume.Current}";
            UpdateTvGlow();
            RenderChannelStrip();
        }
        catch (Exception ex)
        {
            SetOnline(false);
            _tvOn = false;
            TvScreenInfoText.Text = "TV'et svarer ikke.";
            UpdateTvGlow();
            SetStatus($"Kunne ikke hente TV-status: {ex.Message}");
        }
    }

    /// <summary>
    /// Ambilight-gløden bag TV'et: radial gradient i den aktuelle
    /// Ambilight-farve, når TV'et er tændt og Ambilight er til — ellers ingen glød.
    /// </summary>
    private void UpdateTvGlow()
    {
        if (!_tvOn || !_ambilightOn)
        {
            AmbiGlowRect.Fill = Brushes.Transparent;
            return;
        }
        var color = _ambiSetting switch
        {
            "NATURAL" => Color.FromRgb(0x5A, 0xA0, 0xFF),
            "GAME" => Color.FromRgb(0xFF, 0x5A, 0xC8),
            "VIVID" => Color.FromRgb(0xFF, 0x8C, 0x28),
            "ENERGY_ADAPTIVE_BRIGHTNESS" => Color.FromRgb(0x50, 0xFF, 0xAA),
            "PARTY" => Color.FromRgb(0xC8, 0x5A, 0xFF),
            "HOT_LAVA" => Color.FromRgb(0xFF, 0x46, 0x1E),
            "DEEP_WATER" => Color.FromRgb(0x1E, 0x6E, 0xFF),
            _ => Color.FromRgb(0xD9, 0xA4, 0x41),
        };
        AmbiGlowRect.Fill = new RadialGradientBrush(new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(0x99, color.R, color.G, color.B), 0.0),
            new GradientStop(Colors.Transparent, 1.0),
        });
    }

    /// <summary>
    /// Kanalstriben under TV'et: én genvejsknap pr. kanal (tuner direkte).
    /// Aktuel kanal fremhæves med guld.
    /// </summary>
    private void RenderChannelStrip()
    {
        ChannelStripPanel.Children.Clear();
        foreach (var ch in _allChannels)
        {
            var button = new Button
            {
                Content = $"{ch.Preset} · {ch.Name}",
                Tag = ch,
                Style = (Style)FindResource("ConsoleButton"),
                FontSize = 12,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 6, 0),
            };
            if (ch.Ccid == _currentCcid)
            {
                button.Background = (Brush)FindResource("YellowBrush");
                button.Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0x2A, 0x26));
            }
            button.Click += ChannelChip_Click;
            ChannelStripPanel.Children.Add(button);
        }
    }

    private async void ChannelChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Channel channel })
            await TuneChannelAsync(channel);
    }

    // ---------- Forbindelseslinje ----------

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        var host = TargetHostText.Text.Trim();
        if (host.Length == 0) { SetStatus("Indtast TV-adressen i TARGET-feltet først."); return; }
        try
        {
            var sameHost = _config is not null &&
                string.Equals(_config.Host, host, StringComparison.OrdinalIgnoreCase);
            var config = new TvConfig(host, _config?.MacAddress, _config?.Username, _config?.AuthKey,
                sameHost ? _config?.PinnedFingerprint : null);
            config.Save();
            _config = config;
            _client?.Dispose();
            _client = CreateClient(config);
            SetStatus($"Forbinder til {host} …");
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            SetOnline(false);
            SetStatus($"CONNECT fejlede: {ex.Message}");
        }
    }

    private async void PairTvButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PairingWindow(_config) { Owner = this };
        dialog.ShowDialog();
        if (dialog.ResultConfig is { } config)
        {
            _config = config;
            TargetHostText.Text = config.Host;
            _client?.Dispose();
            _client = CreateClient(config);
            SetStatus("Konfiguration opdateret fra PAR TV — forbinder igen.");
            await RefreshStateAsync();
        }
    }

    private async void SearchTvButton_Click(object sender, RoutedEventArgs e) =>
        await DiscoverAndConnectAsync();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshStateAsync();
        await RefreshAmbilightTelemetryAsync();
        if (_allChannels.Count > 0) await LoadChannelsAsync();
        if (_apps.Count > 0) await LoadAppsAsync();
    }

    // ---------- Strøm ----------

    private async void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.Standby), "Tænd/standby");
        await RefreshStateAsync();
    }

    private async void WakeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            var woke = await _client.WakeAsync();
            SetStatus(woke ? "TV vågnede (WOL + probe)." : "WOL sendt, men TV svarede ikke på probe.");
        }
        catch (Exception ex)
        {
            SetStatus($"WOL fejlede: {ex.Message}");
        }
        await RefreshStateAsync();
    }

    // ---------- Lyd ----------

    private async Task VolumeUpAsync()
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.VolumeUp), "Lyd op");
        await RefreshStateAsync();
    }

    private async Task VolumeDownAsync()
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.VolumeDown), "Lyd ned");
        await RefreshStateAsync();
    }

    private async Task MuteAsync()
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.Mute), "Mute");
        await RefreshStateAsync();
    }

    private async void VolumeUp_Click(object sender, RoutedEventArgs e) => await VolumeUpAsync();
    private async void VolumeDown_Click(object sender, RoutedEventArgs e) => await VolumeDownAsync();
    private async void MuteButton_Click(object sender, RoutedEventArgs e) => await MuteAsync();

    private async void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _client is null) return;
        VolumeText.Text = $"VOL {(int)e.NewValue}";
        await RunTvAsync(c => c.SetVolumeAsync((int)e.NewValue), "Sæt lydstyrke");
    }

    // ---------- Kanal / kilde ----------

    private async Task ChannelUpAsync()
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.ChannelStepUp), "Kanal op");
        await RefreshStateAsync();
    }

    private async Task ChannelDownAsync()
    {
        await RunTvAsync(c => c.SendKeyAsync(Keys.ChannelStepDown), "Kanal ned");
        await RefreshStateAsync();
    }

    private async void ChannelUp_Click(object sender, RoutedEventArgs e) => await ChannelUpAsync();
    private async void ChannelDown_Click(object sender, RoutedEventArgs e) => await ChannelDownAsync();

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

    // ---------- Tastaturgenveje ----------

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Tekstfelter, lister og slideren beholder deres egne taster.
        if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox or ListViewItem or Slider) return;
        // En fokuseret knap håndterer selv Enter/mellemrum (klik).
        if (Keyboard.FocusedElement is Button && e.Key is Key.Enter or Key.Space) return;

        switch (e.Key)
        {
            case Key.Up: await RunTvAsync(c => c.SendKeyAsync(Keys.CursorUp), "Tast CursorUp"); break;
            case Key.Down: await RunTvAsync(c => c.SendKeyAsync(Keys.CursorDown), "Tast CursorDown"); break;
            case Key.Left: await RunTvAsync(c => c.SendKeyAsync(Keys.CursorLeft), "Tast CursorLeft"); break;
            case Key.Right: await RunTvAsync(c => c.SendKeyAsync(Keys.CursorRight), "Tast CursorRight"); break;
            case Key.Enter: await RunTvAsync(c => c.SendKeyAsync(Keys.Confirm), "Tast Confirm"); break;
            case Key.Escape: await RunTvAsync(c => c.SendKeyAsync(Keys.Back), "Tast Back"); break;
            case Key.OemPlus or Key.Add: await VolumeUpAsync(); break;
            case Key.OemMinus or Key.Subtract: await VolumeDownAsync(); break;
            case Key.M: await MuteAsync(); break;
            case Key.PageUp: await ChannelUpAsync(); break;
            case Key.PageDown: await ChannelDownAsync(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------- Kanaler / favoritter ----------

    private async Task LoadChannelsAsync()
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            var channels = await _client.GetChannelsAsync();
            _allChannels.Clear();
            foreach (var ch in channels)
                _allChannels.Add(ch with { IsFavorite = _favorites.IsFavorite(ch.Ccid) });
            ApplyChannelFilter();
            RenderChannelStrip();
            SetStatus($"{_allChannels.Count} kanaler hentet.");
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente kanaler: {ex.Message}");
        }
    }

    private void ApplyChannelFilter()
    {
        var search = ChannelSearchText?.Text.Trim() ?? "";
        _channels.Clear();
        foreach (var ch in _allChannels)
        {
            if (OnlyFavoritesCheck?.IsChecked == true && !ch.IsFavorite) continue;
            if (search.Length > 0 &&
                !ch.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
                !ch.Preset.ToString().Contains(search)) continue;
            _channels.Add(ch);
        }
    }

    private async void RefreshChannels_Click(object sender, RoutedEventArgs e) => await LoadChannelsAsync();

    private void FavoritesFilter_Changed(object sender, RoutedEventArgs e) => ApplyChannelFilter();

    private void ChannelSearchText_TextChanged(object sender, TextChangedEventArgs e) => ApplyChannelFilter();

    private void Favorite_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Channel channel } checkBox)
        {
            var isFavorite = checkBox.IsChecked == true;
            _favorites.Set(channel.Ccid, isFavorite);
            var idx = _allChannels.FindIndex(c => c.Ccid == channel.Ccid);
            if (idx >= 0) _allChannels[idx] = _allChannels[idx] with { IsFavorite = isFavorite };
            if (OnlyFavoritesCheck.IsChecked == true) ApplyChannelFilter();
        }
    }

    private async Task TuneChannelAsync(Channel channel)
    {
        await RunTvAsync(c => c.TuneChannelAsync(channel), $"Stil ind på {channel.Name}");
        await RefreshStateAsync();
    }

    private async void ChannelList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel channel)
            await TuneChannelAsync(channel);
    }

    private async void TuneSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel channel)
            await TuneChannelAsync(channel);
        else
            SetStatus("Vælg en kanal under Kanaler først.");
    }

    // ---------- TV-guide (EPG) ----------

    /// <summary>
    /// Viser cachen med det samme (hvis den findes), så guiden virker ved
    /// opstart uden net, og henter derefter frisk data, hvis cachen er
    /// gammel eller mangler. Statuslinjen siger ærligt, hvad der vises.
    /// </summary>
    private async Task LoadGuideAsync()
    {
        var cached = await _epg.LoadCacheAsync();
        if (cached is not null)
            RenderGuide(cached, fromCache: true);

        var guide = await _epg.GetGuideAsync();
        if (guide is not null)
            RenderGuide(guide, fromCache: cached is not null &&
                        guide.FetchedAt == cached.FetchedAt);
        else if (cached is null)
            GuideSrcText.Text = "Kunne ikke hente guiden (ingen netforbindelse og ingen cache). " +
                                "Tryk OPDATÉR GUIDE for at prøve igen.";
    }

    private async void RefreshGuide_Click(object sender, RoutedEventArgs e)
    {
        GuideSrcText.Text = "Henter guide live …";
        var guide = await _epg.GetGuideAsync(forceRefresh: true);
        if (guide is not null)
        {
            RenderGuide(guide, fromCache: false);
            SetStatus("TV-guide opdateret.");
        }
        else
        {
            GuideSrcText.Text = "Kunne ikke hente guiden live, og der er ingen cache endnu.";
            SetStatus("TV-guide kunne ikke hentes.");
        }
    }

    private void RenderGuide(EpgGuide guide, bool fromCache)
    {
        var now = DateTimeOffset.UtcNow;
        _allGuideRows.Clear();
        foreach (var channel in EpgChannels.All)
        {
            var numberText = channel.Number > 0 ? channel.Number.ToString() : "—";
            var nowNext = guide.NowNext(channel.Number, now);
            if (nowNext.Current is null && nowNext.Next is null)
            {
                _allGuideRows.Add(new GuideRow(numberText, channel.Preset, channel.Name,
                    "Ingen guide-data i feedet", ""));
                continue;
            }
            _allGuideRows.Add(new GuideRow(numberText, channel.Preset, channel.Name,
                FormatProgramme(nowNext.Current), FormatProgramme(nowNext.Next)));
        }
        ApplyGuideFilter();

        var fetched = guide.FetchedAt.ToLocalTime();
        var covers = guide.CoversUntil?.ToLocalTime();
        GuideSrcText.Text =
            $"{(fromCache ? "Cache" : "Live")} hentet {fetched:dd. MMM 'kl.' HH:mm} fra EPGShare01 (DK) · " +
            $"YouSee fuldpakke: {guide.ChannelCount} af 61 kanaler med data" +
            (covers is not null ? $" · dækker til {covers:dd. MMM 'kl.' HH:mm}" : "") +
            " · TV 2 Regionerne, nabo-kanalen og Ekstrakanalen har ingen programmer i feedet";
    }

    private void ApplyGuideFilter()
    {
        var query = GuideSearchText.Text.Trim();
        _guideRows.Clear();
        foreach (var row in _allGuideRows)
        {
            if (query.Length > 0 &&
                !row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.NowText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.NextText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.NumberText.Equals(query, StringComparison.OrdinalIgnoreCase))
                continue;
            _guideRows.Add(row);
        }
    }

    private void GuideSearchText_TextChanged(object sender, TextChangedEventArgs e) =>
        ApplyGuideFilter();

    private static string FormatProgramme(EpgProgramme? programme)
    {
        if (programme is null)
            return "—";
        var start = programme.Start.ToLocalTime();
        var end = programme.End.ToLocalTime();
        return $"{start:HH:mm}–{end:HH:mm} · {programme.Title}";
    }

    private async void GuideList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GuideList.SelectedItem is not GuideRow row)
            return;
        if (row.Preset is null)
        {
            SetStatus($"{row.Name} er ikke en af TV'ets preset-kanaler — guiden viser den, " +
                      "men der kan ikke stilles ind på den herfra.");
            return;
        }
        var channel = _allChannels.FirstOrDefault(c => c.Preset == row.Preset);
        if (channel is not null)
            await TuneChannelAsync(channel);
        else
            SetStatus("Kanalen er ikke hentet fra TV'et endnu — forbind til TV'et først.");
    }

    // ---------- Apps ----------

    private async Task LoadAppsAsync()
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            var apps = await _client.GetApplicationsAsync();
            _apps.Clear();
            foreach (var app in apps) _apps.Add(app);
            RenderAppGrid();
            SetStatus($"{_apps.Count} apps hentet.");
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente apps: {ex.Message}");
        }
    }

    private void RenderAppGrid()
    {
        AppGrid.Children.Clear();
        var search = AppSearchText?.Text.Trim() ?? "";
        foreach (var app in _apps)
        {
            if (search.Length > 0 &&
                !app.Label.Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;
            var button = new Button
            {
                Content = app.Label,
                Tag = app,
                Style = (Style)FindResource("ConsoleButton"),
                Height = 62,
                Margin = new Thickness(4),
                FontSize = 15
            };
            button.Click += AppButton_Click;
            AppGrid.Children.Add(button);
        }
        if (_apps.Count == 0)
        {
            AppEmptyText.Text = "Ingen apps hentet endnu — tryk OPDATÉR.";
            AppEmptyText.Visibility = Visibility.Visible;
        }
        else if (AppGrid.Children.Count == 0)
        {
            AppEmptyText.Text = "Ingen apps matcher søgningen.";
            AppEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            AppEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await LoadAppsAsync();

    private void AppSearchText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (AppGrid is not null) RenderAppGrid();
    }

    private async void AppButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TvApplication app })
            await RunTvAsync(c => c.LaunchApplicationAsync(app), $"Start {app.Label}");
    }

    private async void AppShortcut_Click(object sender, RoutedEventArgs e)
    {
        var label = (string)((Button)sender).Tag;
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        if (_apps.Count == 0) await LoadAppsAsync();
        var app = _apps.FirstOrDefault(a => string.Equals(a.Label, label, StringComparison.OrdinalIgnoreCase))
               ?? _apps.FirstOrDefault(a => a.Label.Contains(label, StringComparison.OrdinalIgnoreCase));
        if (app is null)
        {
            SetStatus($"Appen {label} blev ikke fundet på TV'et — se Apps.");
            return;
        }
        await RunTvAsync(c => c.LaunchApplicationAsync(app), $"Start {app.Label}");
    }

    // ---------- Ambilight ----------

    private async Task RefreshAmbilightTelemetryAsync()
    {
        if (_client is null)
        {
            AmbiTelePower.Text = "–";
            AmbiTeleStyle.Text = "–";
            AmbiTeleSetting.Text = "–";
            UpdateTvGlow();
            return;
        }
        try
        {
            var current = await _client.GetAmbilightConfigurationAsync();
            AmbiTelePower.Text = _ambilightOn ? "On" : "Off";
            AmbiTeleStyle.Text = current.StyleName ?? "–";
            AmbiTeleSetting.Text = current.MenuSetting ?? "–";
            if (current.MenuSetting is not null) _ambiSetting = current.MenuSetting;
            UpdateTvGlow();
        }
        catch (Exception ex)
        {
            SetStatus($"Kunne ikke hente Ambilight-telemetri: {ex.Message}");
        }
    }

    private async void RefreshAmbilight_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            _styles = await _client.GetAmbilightStylesAsync();
            AmbilightStyleCombo.ItemsSource = _styles.Select(s => s.StyleName).ToList();
            var current = await _client.GetAmbilightConfigurationAsync();
            AmbilightStyleCombo.SelectedItem = current.StyleName;
            UpdateAmbilightSettings(current.StyleName, current.MenuSetting);
            await RefreshAmbilightTelemetryAsync();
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

    private void AmbilightStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AmbilightStyleCombo.SelectedItem is string style)
            UpdateAmbilightSettings(style, null);
    }

    private async void ApplyAmbilight_Click(object sender, RoutedEventArgs e)
    {
        if (AmbilightStyleCombo.SelectedItem is string style &&
            AmbilightSettingCombo.SelectedItem is string setting)
        {
            _ambiSetting = setting;
            await RunTvAsync(c => c.SetAmbilightStyleAsync(style, setting), $"Ambilight {style}/{setting}");
            await RefreshAmbilightTelemetryAsync();
        }
        else
        {
            SetStatus("Vælg stil og indstilling først (OPDATÉR STILE).");
        }
    }

    private async void AmbilightPowerOn_Click(object sender, RoutedEventArgs e)
    {
        _ambilightOn = true;
        await RunTvAsync(c => c.SetAmbilightPowerAsync(true), "Ambilight strøm til");
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbilightPowerOff_Click(object sender, RoutedEventArgs e)
    {
        _ambilightOn = false;
        await RunTvAsync(c => c.SetAmbilightPowerAsync(false), "Ambilight strøm fra");
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbiProfile_Click(object sender, RoutedEventArgs e)
    {
        var parts = ((string)((Button)sender).Tag).Split('|');
        if (parts.Length != 2) return;
        _ambiSetting = parts[1];
        await RunTvAsync(c => c.SetAmbilightStyleAsync(parts[0], parts[1]), $"Ambilight {parts[0]}/{parts[1]}");
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbiRemoteToggle_Click(object sender, RoutedEventArgs e)
    {
        _ambilightOn = !_ambilightOn;
        await RunTvAsync(c => c.SendKeyAsync(Keys.AmbilightOnOff), "Ambilight remote toggle");
        await RefreshAmbilightTelemetryAsync();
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
}
