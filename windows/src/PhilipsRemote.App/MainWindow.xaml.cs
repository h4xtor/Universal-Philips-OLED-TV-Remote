using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PhilipsRemote.Core.Adb;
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
    private readonly List<Channel> _allChannels = new();
    private bool _channelsFromTv;
    private bool _channelsLoaded;
    private bool _loadingChannels;
    private EpgGuide? _guide;
    private readonly ObservableCollection<TvApplication> _apps = new();
    private IReadOnlyList<AmbilightStyle> _styles = Array.Empty<AmbilightStyle>();
    private bool _muted;
    private bool _suppressVolumeEvent;
    private bool _ambilightOn = true;
    private string? _apkPath;
    private string _ambiSetting = "NATURAL";
    private bool _tvOn = true;
    private bool _tvResponds;
    private int? _currentCcid;
    private bool _discovering;
    private readonly EpgService _epg;
    private readonly ObservableCollection<GuideRow> _guideRows = new();

    /// <summary>Én række i TV-guiden: YouSee-kanal + nu/næste som tekst.</summary>
    public sealed record GuideRow(string NumberText, int? Preset, string Name,
                                  string NowText, string NextText, int Ccid = 0);

    private readonly List<GuideRow> _allGuideRows = new();

    public MainWindow()
    {
        InitializeComponent();

        var favoritesFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhilipsRemote", "favorites.json");
        _favorites = new FavoritesStore(favoritesFile);
        LoadChannelCache();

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
        if (!_tvResponds)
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
            SetConnectionState(TvConnectionState.NotFound);
            var progress = new Progress<string>(SetStatus);
            var found = await TvDiscovery.DiscoverAsync(TimeSpan.FromSeconds(30), progress);
            if (found.Count == 0)
            {
                SetConnectionState(TvConnectionState.NotFound);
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

    /// <summary>Forbindelsestilstand øverst: skelner mellem ikke fundet,
    /// fundet men ikke parret (401) og forbundet.</summary>
    private enum TvConnectionState { NotFound, FoundNotPaired, Connected }

    private void SetConnectionState(TvConnectionState state)
    {
        var (text, brushKey) = state switch
        {
            TvConnectionState.Connected => ("ONLINE", "GreenBrush"),
            TvConnectionState.FoundNotPaired => ("FUNDET · IKKE PARRET", "YellowBrush"),
            _ => ("IKKE FUNDET", "RedBrush"),
        };
        OnlineEllipse.Fill = (Brush)FindResource(brushKey);
        OnlineText.Text = text;
        OnlineText.Foreground = (Brush)FindResource(brushKey);
    }

    /// <summary>401 fra TV'et: TV'et svarer, men app'en er ikke parret.
    /// Sætter status derefter og returnerer true, hvis fejlen var 401.</summary>
    private bool HandleNotPaired(Exception ex)
    {
        if (ex is not TvNotPairedException) return false;
        _tvResponds = true;
        _tvOn = true;
        SetConnectionState(TvConnectionState.FoundNotPaired);
        TvScreenInfoText.Text = "TV fundet, men ikke parret endnu — tryk PAR TV.";
        SetStatus(ex.Message);
        return true;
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
            if (!HandleNotPaired(ex))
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
            _tvResponds = info.IsReachable;
            _tvOn = info.IsReachable;
            if (!info.IsReachable) SetStatus("TV svarede ikke på system-probe.");

            var volume = await _client.GetVolumeAsync();
            SyncVolumeUi(volume);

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
                var preset = ResolvePreset(current);
                var presetText = preset > 0 ? preset.ToString() : "–";
                CurrentChannelHeaderText.Text = $"Nu: CH {presetText} // {current.Name}";
                ChannelPresetText.Text = $"CH {presetText}";
                ChannelNameText.Text = current.Name;
            }
            SetConnectionState(TvConnectionState.Connected);
            TvScreenInfoText.Text = !_tvOn
                ? "TV på standby — tryk VÆK (WOL) for at vække det."
                : current is null
                    ? $"Live TV · VOL {volume.Current}"
                    : $"Kilde: Live TV · VOL {volume.Current}";
            UpdateTvGlow();
            RenderChannelStrip();
            RenderChannelCards();
            // Kanaler hentes automatisk ved forbindelse/parring — brugeren
            // skal ikke trykke OPDATÉR først.
            if (!_channelsLoaded && !_loadingChannels)
                _ = LoadChannelsAsync();
        }
        catch (Exception ex)
        {
            if (HandleNotPaired(ex))
            {
                // TV'et svarer (401) — det er fundet, bare ikke parret.
                UpdateTvGlow();
                return;
            }
            SetConnectionState(TvConnectionState.NotFound);
            _tvOn = false;
            _tvResponds = false;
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
            if (!HandleNotPaired(ex))
            {
                SetConnectionState(TvConnectionState.NotFound);
                SetStatus($"CONNECT fejlede: {ex.Message}");
            }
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
        await LoadChannelsAsync();
        await LoadAppsAsync();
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

    private CancellationTokenSource? _volumeDebounce;

    private async void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _client is null) return;
        VolumeText.Text = ((int)Math.Round(e.NewValue)).ToString();

        // Send først, når brugeren holder pause i trækket, og synkronisér
        // derefter slider/label/header med TV'ets faktiske lydstyrke, så
        // de aldrig viser forskellige tal.
        _volumeDebounce?.Cancel();
        var debounce = _volumeDebounce = new CancellationTokenSource();
        try
        {
            await Task.Delay(400, debounce.Token);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        var target = (int)Math.Round(VolumeSlider.Value);
        await RunTvAsync(c => c.SetVolumeAsync(target), "Sæt lydstyrke");
        await RefreshStateAsync();
    }

    /// <summary>Slider, label og header viser altid TV'ets faktiske lydstyrke.</summary>
    private void SyncVolumeUi(VolumeState volume)
    {
        _muted = volume.Muted;
        _suppressVolumeEvent = true;
        try
        {
            if (volume.Max is > 0) VolumeSlider.Maximum = volume.Max.Value;
            VolumeSlider.Value = Math.Clamp(volume.Current, VolumeSlider.Minimum, VolumeSlider.Maximum);
        }
        finally
        {
            _suppressVolumeEvent = false;
        }
        VolumeText.Text = volume.Current.ToString();
        MuteButton.Content = _muted ? "MUTED" : "MUTE";
    }

    /// <summary>
    /// Preset for aktuel kanal: TV'et sender nogle gange preset 0/manglende
    /// i activities/tv. Slå op i den hentede TV-kanalliste (ccid), ellers i
    /// EPG-kanallisten via navn. 0 = ukendt (vises som CH –).
    /// </summary>
    private int ResolvePreset(Channel current)
    {
        if (current.Preset > 0) return current.Preset;
        var fromTvList = _allChannels.FirstOrDefault(c => c.Ccid == current.Ccid && c.Preset > 0);
        if (fromTvList is not null) return fromTvList.Preset;
        var matched = EpgChannelMatcher.Match(current.Name);
        return matched?.Preset ?? matched?.Number ?? 0;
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

    private string ChannelCacheFile => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhilipsRemote", "channels-cache.json");

    /// <summary>
    /// Vis den cachede TV-kanalliste med det samme ved start; den
    /// opdateres i baggrunden, når forbindelsen er oppe.
    /// </summary>
    private void LoadChannelCache()
    {
        try
        {
            if (!System.IO.File.Exists(ChannelCacheFile)) return;
            var cached = System.Text.Json.JsonSerializer
                .Deserialize<List<Channel>>(System.IO.File.ReadAllText(ChannelCacheFile));
            if (cached is null || cached.Count == 0) return;
            _allChannels.Clear();
            foreach (var ch in cached)
                _allChannels.Add(ch with { IsFavorite = _favorites.IsFavorite(ch.Ccid) });
            _channelsFromTv = true;
            ChannelSourceText.Text =
                $"Kilde: TV'ets egen kanalliste (cache, {_allChannels.Count} kanaler) — opdaterer …";
            ApplyChannelFilter();
            RenderChannelStrip();
            RenderGuideFromChannels();
        }
        catch (Exception)
        {
            // Beskadiget cache ignoreres; listen hentes fra TV'et.
        }
    }

    private void SaveChannelCache()
    {
        try
        {
            System.IO.Directory.CreateDirectory(
                System.IO.Path.GetDirectoryName(ChannelCacheFile)!);
            System.IO.File.WriteAllText(ChannelCacheFile,
                System.Text.Json.JsonSerializer.Serialize(_allChannels));
        }
        catch (Exception)
        {
            // Cache er bedst-muligt.
        }
    }

    /// <summary>
    /// Hent kanaler automatisk fra TV'et (primær kilde). Fejler det, og
    /// findes der ingen cachet TV-liste, vises den indbyggede
    /// YouSee-fuldpakke-liste som fallback — UI'et siger ærligt hvilken.
    /// Aldrig en tom liste uden forklaring.
    /// </summary>
    private async Task LoadChannelsAsync()
    {
        if (_client is null)
        {
            if (_allChannels.Count == 0) ShowFallbackChannels("TV er ikke konfigureret endnu");
            return;
        }
        if (_loadingChannels) return;
        _loadingChannels = true;
        try
        {
            ChannelSourceText.Text = "Henter kanaler fra TV'et …";
            var channels = await _client.GetChannelsAsync();
            if (channels.Count == 0)
                throw new System.IO.IOException("TV'et returnerede en tom kanalliste.");
            _allChannels.Clear();
            foreach (var ch in channels)
                _allChannels.Add(ch with { IsFavorite = _favorites.IsFavorite(ch.Ccid) });
            _channelsFromTv = true;
            _channelsLoaded = true;
            SaveChannelCache();
            ChannelSourceText.Text =
                $"Kilde: TV'ets egen kanalliste ({_allChannels.Count} kanaler). Klik på et kort for at stille ind.";
            ApplyChannelFilter();
            RenderChannelStrip();
            RenderGuideFromChannels();
            SetStatus($"{_allChannels.Count} kanaler hentet fra TV'et.");
        }
        catch (Exception ex)
        {
            if (HandleNotPaired(ex))
            {
                if (!_channelsFromTv)
                    ShowFallbackChannels("TV'et er ikke parret endnu");
                return;
            }
            if (_channelsFromTv && _allChannels.Count > 0)
            {
                ChannelSourceText.Text =
                    $"Kilde: TV'ets egen kanalliste (cache, {_allChannels.Count} kanaler). " +
                    $"Opdatering fejlede: {ex.Message}";
                SetStatus($"Kunne ikke opdatere kanaler fra TV'et: {ex.Message}");
            }
            else
            {
                ShowFallbackChannels($"TV'ets liste kunne ikke hentes: {ex.Message}");
            }
        }
        finally
        {
            _loadingChannels = false;
        }
    }

    /// <summary>Fallback: indbygget YouSee-fuldpakke-liste (61 kanaler).</summary>
    private void ShowFallbackChannels(string reason)
    {
        _allChannels.Clear();
        foreach (var ch in EpgChannels.All.Where(c => c.Number > 0))
        {
            // Negativ ccid = fallback-kanal uden TV-ccid; tuning sker via
            // kanalnummer-taster i stedet for activities/tv.
            var ccid = -ch.Number;
            _allChannels.Add(new Channel(ccid, ch.Number, ch.Name, "yousee")
                { IsFavorite = _favorites.IsFavorite(ccid) });
        }
        _channelsFromTv = false;
        ChannelSourceText.Text =
            $"Kilde: indbygget YouSee-fuldpakke-liste ({_allChannels.Count} kanaler) — {reason}. " +
            "Når TV'ets liste hentes, skifter Kanaler og TV-Guide til den.";
        ApplyChannelFilter();
        RenderChannelStrip();
        RenderGuideFromChannels();
    }

    private void ApplyChannelFilter() => RenderChannelCards();

    /// <summary>
    /// Kanaler som overskueligt kort-grid: kanalnummer stort, navn,
    /// nu-udsendelse fra EPG hvor data findes, favorit-stjerne og
    /// fremhævet aktuel kanal. Klik tuner.
    /// </summary>
    private void RenderChannelCards()
    {
        if (ChannelGrid is null) return;
        ChannelGrid.Children.Clear();
        var search = ChannelSearchText?.Text.Trim() ?? "";
        var onlyFavorites = OnlyFavoritesCheck?.IsChecked == true;
        var shown = 0;

        foreach (var ch in _allChannels)
        {
            if (onlyFavorites && !ch.IsFavorite) continue;
            if (search.Length > 0 &&
                !ch.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
                !ch.Preset.ToString().Contains(search)) continue;
            shown++;
            ChannelGrid.Children.Add(BuildChannelCard(ch));
        }

        ChannelEmptyText.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChannelEmptyText.Text = _allChannels.Count == 0
            ? "Ingen kanaler endnu — forbind til TV'et, så hentes de automatisk."
            : "Ingen kanaler matcher søgningen/filteret.";
    }

    private Border BuildChannelCard(Channel ch)
    {
        var isCurrent = ch.Ccid > 0 && ch.Ccid == _currentCcid;
        var number = new TextBlock
        {
            Text = ch.Preset > 0 ? ch.Preset.ToString() : "–",
            FontSize = 26, FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("YellowBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        var name = new TextBlock
        {
            Text = ch.Name, FontSize = 16, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        var nowText = NowProgrammeText(ch);
        var texts = new StackPanel();
        texts.Children.Add(name);
        if (nowText.Length > 0)
            texts.Children.Add(new TextBlock
            {
                Text = nowText, FontSize = 12,
                Foreground = (Brush)FindResource("DimBrush"),
                TextWrapping = TextWrapping.Wrap
            });

        var star = new Button
        {
            Content = ch.IsFavorite ? "★" : "☆",
            FontSize = 20,
            Foreground = (Brush)FindResource(ch.IsFavorite ? "YellowBrush" : "DimBrush"),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "Favorit"
        };
        star.Click += (_, _) => ToggleFavorite(ch);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(number, 0);
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(star, 2);
        grid.Children.Add(number);
        grid.Children.Add(texts);
        grid.Children.Add(star);

        var card = new Border
        {
            Child = grid,
            Width = 300,
            Margin = new Thickness(5),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(isCurrent ? 3 : 1),
            BorderBrush = (Brush)FindResource(isCurrent ? "YellowBrush" : "DimBrush"),
            Background = new SolidColorBrush(isCurrent
                ? Color.FromRgb(0x4A, 0x3F, 0x2A)
                : Color.FromRgb(0x3A, 0x34, 0x2E)),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = isCurrent ? "Aktuel kanal" : "Klik for at stille ind"
        };
        card.MouseLeftButtonUp += async (_, _) => await TuneChannelAsync(ch);
        return card;
    }

    private string NowProgrammeText(Channel ch)
    {
        if (_guide is null) return "";
        var matched = _channelsFromTv
            ? EpgChannelMatcher.Match(ch.Name)
            : EpgChannels.ByNumber(ch.Preset);
        if (matched is null) return "";
        var current = _guide.NowNext(matched.Number, DateTimeOffset.UtcNow).Current;
        return current is null ? "" : $"Nu: {current.Title}";
    }

    private void ToggleFavorite(Channel channel)
    {
        var isFavorite = !channel.IsFavorite;
        _favorites.Set(channel.Ccid, isFavorite);
        var idx = _allChannels.FindIndex(c => c.Ccid == channel.Ccid);
        if (idx >= 0) _allChannels[idx] = _allChannels[idx] with { IsFavorite = isFavorite };
        RenderChannelCards();
    }

    private async void RefreshChannels_Click(object sender, RoutedEventArgs e) => await LoadChannelsAsync();

    private void FavoritesFilter_Changed(object sender, RoutedEventArgs e) => ApplyChannelFilter();

    private void ChannelSearchText_TextChanged(object sender, TextChangedEventArgs e) => ApplyChannelFilter();

    private async Task TuneChannelAsync(Channel channel)
    {
        if (channel.Ccid > 0)
        {
            await RunTvAsync(c => c.TuneChannelAsync(channel), $"Stil ind på {channel.Name}");
        }
        else
        {
            // Fallback-kanal uden TV-ccid: tast kanalnummeret + OK.
            await RunTvAsync(async c =>
            {
                foreach (var digit in channel.Preset.ToString())
                    await c.SendKeyAsync($"Digit{digit}");
                await c.SendKeyAsync(Keys.Confirm);
            }, $"Stil ind på {channel.Name}");
        }
        await RefreshStateAsync();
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

    private bool _guideFromCache;

    private void RenderGuide(EpgGuide guide, bool fromCache)
    {
        _guide = guide;
        _guideFromCache = fromCache;
        RenderGuideFromChannels();
        RenderChannelCards(); // nu-udsendelse på kanalkortene
    }

    /// <summary>
    /// TV-guiden bygges på TV'ets egne kanaler i preset-rækkefølge, hver
    /// matchet mod EPG-feedet via normaliseret navn. Kun uden TV-liste
    /// (fallback) vises YouSee-fuldpakken. Kanaler uden feed-match vises
    /// ærligt uden programdata.
    /// </summary>
    private void RenderGuideFromChannels()
    {
        if (_guide is null) return;
        var guide = _guide;
        var now = DateTimeOffset.UtcNow;
        _allGuideRows.Clear();
        var matched = 0;
        var withData = 0;

        if (_channelsFromTv && _allChannels.Count > 0)
        {
            foreach (var tvChannel in _allChannels
                         .OrderBy(c => c.Preset <= 0).ThenBy(c => c.Preset).ThenBy(c => c.Name))
            {
                var epgChannel = EpgChannelMatcher.Match(tvChannel.Name);
                var numberText = tvChannel.Preset > 0 ? tvChannel.Preset.ToString() : "—";
                if (epgChannel is null)
                {
                    _allGuideRows.Add(new GuideRow(numberText, tvChannel.Preset, tvChannel.Name,
                        "Ingen guide-data (kanalen findes ikke i EPG-feedet)", "", tvChannel.Ccid));
                    continue;
                }
                matched++;
                var nowNext = guide.NowNext(epgChannel.Number, now);
                if (nowNext.Current is null && nowNext.Next is null)
                {
                    _allGuideRows.Add(new GuideRow(numberText, tvChannel.Preset, tvChannel.Name,
                        "Ingen guide-data i feedet", "", tvChannel.Ccid));
                    continue;
                }
                withData++;
                _allGuideRows.Add(new GuideRow(numberText, tvChannel.Preset, tvChannel.Name,
                    FormatProgramme(nowNext.Current), FormatProgramme(nowNext.Next), tvChannel.Ccid));
            }
            ApplyGuideFilter();
            var fetched = guide.FetchedAt.ToLocalTime();
            var covers = guide.CoversUntil?.ToLocalTime();
            GuideSrcText.Text =
                $"TV'ets egne kanaler ({_allGuideRows.Count}) i preset-rækkefølge · " +
                $"{matched} matchet mod EPG-feedet, {withData} med nu/næste · " +
                $"{(_guideFromCache ? "cache" : "live")} hentet {fetched:dd. MMM 'kl.' HH:mm} fra EPGShare01 (DK)" +
                (covers is not null ? $" · dækker til {covers:dd. MMM 'kl.' HH:mm}" : "");
            return;
        }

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

        var fetchedAt = guide.FetchedAt.ToLocalTime();
        var coversUntil = guide.CoversUntil?.ToLocalTime();
        GuideSrcText.Text =
            $"{(_guideFromCache ? "Cache" : "Live")} hentet {fetchedAt:dd. MMM 'kl.' HH:mm} fra EPGShare01 (DK) · " +
            $"YouSee fuldpakke (fallback — TV'ets kanaler er ikke hentet endnu): {guide.ChannelCount} af 61 kanaler med data" +
            (coversUntil is not null ? $" · dækker til {coversUntil:dd. MMM 'kl.' HH:mm}" : "") +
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
        var channel = _allChannels.FirstOrDefault(c => row.Ccid != 0 && c.Ccid == row.Ccid)
                      ?? _allChannels.FirstOrDefault(c => c.Preset == row.Preset);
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
            if (!HandleNotPaired(ex)) SetStatus($"Kunne ikke hente apps: {ex.Message}");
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
            if (!HandleNotPaired(ex)) SetStatus($"Kunne ikke hente Ambilight-telemetri: {ex.Message}");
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
        var dialog = new OpenFileDialog
        {
            Filter = "Android-pakke (*.apk)|*.apk",
            Title = "Vælg TV-APK"
        };
        if (dialog.ShowDialog() == true)
        {
            _apkPath = dialog.FileName;
            ApkPathText.Text = System.IO.Path.GetFileName(_apkPath);
            ApkPathText.ToolTip = _apkPath;
            InstallApkButton.IsEnabled = true;
            AdbStatusText.Text =
                $"Valgt: {System.IO.Path.GetFileName(_apkPath)} — tryk INSTALLÉR APK for at overføre til TV'et via ADB.";
        }
    }

    private string? TvHostForAdb() =>
        !string.IsNullOrWhiteSpace(TargetHostText.Text) ? TargetHostText.Text.Trim()
        : _config?.Host;

    private async void CheckAdb_Click(object sender, RoutedEventArgs e)
    {
        CheckAdbButton.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                AdbStatusText.Text = msg;
                SetStatus(msg);
            });
            var (_, message) = await _adb.CheckAsync(TvHostForAdb(), progress);
            AdbStatusText.Text = message;
            SetStatus(message);
        }
        finally
        {
            CheckAdbButton.IsEnabled = true;
        }
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        if (_apkPath is null) { SetStatus("Vælg en APK først med VÆLG APK."); return; }
        InstallApkButton.IsEnabled = false;
        CheckAdbButton.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                AdbStatusText.Text = msg;
                SetStatus(msg);
            });
            var (_, message) = await _adb.InstallApkAsync(_apkPath, TvHostForAdb(), progress);
            AdbStatusText.Text = message;
            SetStatus(message);
        }
        finally
        {
            InstallApkButton.IsEnabled = _apkPath is not null;
            CheckAdbButton.IsEnabled = true;
        }
    }
}
