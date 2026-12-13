using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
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
    private bool _refreshing;
    private bool _appsLoaded;
    private bool _ambilightLoaded;
    private bool _macLookupDone;
    private int? _renderedCurrentCcid;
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
        _epg = new EpgService(
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, epgCacheFile);
        GuideList.ItemsSource = _guideRows;
        _ = LoadGuideAsync();

        // Guidens nu/næste og TV-tilstanden (lyd/kanal ændret med den
        // fysiske fjernbetjening) holdes friske uden manuel opdatering.
        var guideTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        guideTimer.Tick += (_, _) => RenderGuideFromChannels();
        guideTimer.Start();
        var pollTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        pollTimer.Tick += async (_, _) =>
        {
            if (_tvResponds && !_discovering)
                await RefreshStateAsync();
        };
        pollTimer.Start();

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
            // Flere TV på netværket: vælg det gemte, hvis det er blandt dem.
            var tv = found.FirstOrDefault(t => _config is not null &&
                         string.Equals(_config.Host, t.Host, StringComparison.OrdinalIgnoreCase))
                     ?? found[0];
            var sameHost = _config is not null &&
                string.Equals(_config.Host, tv.Host, StringComparison.OrdinalIgnoreCase);
            // Credentials/MAC/pin hører til ét bestemt TV og bæres kun med,
            // hvis det fundne TV er det samme som det gemte.
            var config = sameHost
                ? _config!
                : new TvConfig(tv.Host, null, null, null);
            try { config.Save(); }
            catch (Exception) { /* gemning er bedst-muligt; forbindelsen virker alligevel */ }
            AdoptConfig(config);
            var label = tv.Name is not null
                ? $"{tv.Name}{(tv.Model is not null ? $" ({tv.Model})" : "")}"
                : "Philips TV";
            SetStatus($"TV fundet: {label} på {tv.Host}" +
                      (config.HasCredentials ? " — forbinder." : " — brug PAR TV for at parre."));
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"TV-søgning fejlede: {FriendlyError(ex)} — indtast adressen i TARGET eller brug PAR TV.");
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
    /// <summary>
    /// Overtag en ny konfiguration (fundet/forbundet/parret TV): ny klient,
    /// og auto-hentning af kanaler/apps/Ambilight nulstilles, så de hentes
    /// friskt fra det nye TV.
    /// </summary>
    private void AdoptConfig(TvConfig config)
    {
        _config = config;
        TargetHostText.Text = config.Host;
        _client?.Dispose();
        _client = CreateClient(config);
        _channelsLoaded = false;
        _appsLoaded = false;
        _ambilightLoaded = false;
        _macLookupDone = false;
        _renderedCurrentCcid = null;
    }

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
            catch (Exception)
            {
                SetStatus("Kunne ikke gemme certifikatpinnen lokalt.");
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

    /// <summary>
    /// Dansk fejlbesked til UI'et. Kendte danske beskeder (parring, klient,
    /// ADB) vises som de er; alt andet oversættes, så engelske undtagelser
    /// og rå HTML aldrig når statuslinjen.
    /// </summary>
    internal static string FriendlyError(Exception ex) => ex switch
    {
        TvNotPairedException => ex.Message,
        IOException => ex.Message,
        // ArgumentException-beskeder er danske, men .NET tilføjer
        // " (Parameter 'x')" på engelsk — det klippes af.
        ArgumentException => ex.Message.Split(" (Parameter")[0],
        InvalidOperationException => ex.Message,
        TaskCanceledException =>
            "TV'et svarede ikke i tide. Kontrollér, at det er tændt og på samme netværk.",
        HttpRequestException =>
            "Ingen kontakt til TV'et. Kontrollér strøm, netværk og IP-adresse.",
        System.Net.Sockets.SocketException =>
            "Ingen kontakt til TV'et. Kontrollér strøm, netværk og IP-adresse.",
        System.Text.Json.JsonException =>
            "TV'et sendte et ugyldigt svar. Prøv igen om lidt.",
        UnauthorizedAccessException =>
            "Appen måtte ikke skrive den lokale konfiguration. Tjek mappens rettigheder.",
        _ => "Der opstod en uventet fejl. Prøv igen om lidt."
    };

    private async Task<bool> RunTvAsync(Func<JointSpaceClient, Task> action, string description)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return false; }
        try
        {
            await action(_client);
            SetStatus($"{description} — sendt.");
            return true;
        }
        catch (Exception ex)
        {
            if (!HandleNotPaired(ex))
                SetStatus($"{description} fejlede: {FriendlyError(ex)}");
            return false;
        }
    }

    private async Task RefreshStateAsync()
    {
        if (_client is null || _refreshing) return;
        _refreshing = true;
        try
        {
            var watch = Stopwatch.StartNew();
            var info = await _client.GetSystemAsync();
            watch.Stop();
            LatencyText.Text = watch.ElapsedMilliseconds.ToString();
            ApiText.Text = info.ApiVersion is > 0
                ? $"API {info.ApiVersion}"
                : info.SoftwareVersion is { Length: > 0 } version ? $"API {version}" : "API 6";
            _tvResponds = info.IsReachable;
            if (!info.IsReachable)
            {
                _tvOn = false;
                SetConnectionState(TvConnectionState.NotFound);
                TvScreenInfoText.Text = "TV'et svarer ikke.";
                SetStatus("TV svarede ikke på system-probe.");
                UpdateTvGlow();
                return;
            }

            // Strømtilstand afgør resten: i standby svarer TV'et på system,
            // men lyd/kanal-kald fejler — det er ikke "ikke fundet".
            bool? power = null;
            try { power = await _client.GetPowerStateAsync(); }
            catch (Exception ex) when (ex is not TvNotPairedException)
            {
                // Ældre firmware uden powerstate: fortsæt med lyd/kanal.
            }
            _tvOn = power ?? true;
            if (power == false)
            {
                SetConnectionState(TvConnectionState.Connected);
                TvScreenInfoText.Text = "TV på standby — tryk TÆND eller VÆK (WOL) for at vække det.";
                UpdateTvGlow();
                _ = EnsureMacKnownAsync();
                return;
            }

            VolumeState? volume = null;
            try
            {
                volume = await _client.GetVolumeAsync();
                SyncVolumeUi(volume);
            }
            catch (Exception ex) when (ex is not TvNotPairedException)
            {
                SetStatus($"Kunne ikke hente lydstyrke: {FriendlyError(ex)}");
            }

            Channel? current = null;
            try
            {
                current = await _client.GetCurrentChannelAsync();
            }
            catch (Exception ex) when (ex is not TvNotPairedException)
            {
                SetStatus($"Kunne ikke hente aktuel kanal: {FriendlyError(ex)}");
            }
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
                var name = ResolveChannelName(current);
                CurrentChannelHeaderText.Text = $"Nu: CH {presetText} // {name}";
                ChannelPresetText.Text = $"CH {presetText}";
                ChannelNameText.Text = name;
            }
            SetConnectionState(TvConnectionState.Connected);
            TvScreenInfoText.Text = current is null
                ? $"Live TV{(volume is not null ? $" · VOL {volume.Current}" : "")}"
                : $"Kilde: Live TV{(volume is not null ? $" · VOL {volume.Current}" : "")}";
            UpdateTvGlow();
            // Kort-grid/stribe genbygges kun, når aktuel kanal skifter —
            // ellers fryser UI'et ved hver lyd-/poll-opdatering.
            if (_renderedCurrentCcid != _currentCcid)
            {
                _renderedCurrentCcid = _currentCcid;
                RenderChannelStrip();
                RenderChannelCards();
            }
            // Kanaler, apps og Ambilight hentes automatisk ved forbindelse —
            // brugeren skal ikke trykke OPDATÉR først.
            if (!_channelsLoaded && !_loadingChannels)
                _ = LoadChannelsAsync();
            if (!_appsLoaded)
                _ = LoadAppsAsync();
            if (!_ambilightLoaded)
                _ = LoadAmbilightAsync();
            _ = EnsureMacKnownAsync();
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
            SetStatus($"Kunne ikke hente TV-status: {FriendlyError(ex)}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// Kanalnavn til headeren: activities/tv sender ikke altid navn —
    /// slå op i den hentede TV-kanalliste via ccid.
    /// </summary>
    private string ResolveChannelName(Channel current)
    {
        if (!string.IsNullOrWhiteSpace(current.Name)) return current.Name;
        return _allChannels.FirstOrDefault(c => c.Ccid == current.Ccid)?.Name
               ?? $"Kanal {current.Ccid}";
    }

    /// <summary>
    /// Gem TV'ets MAC-adresse fra ARP-tabellen, første gang TV'et svarer,
    /// så Wake-on-LAN virker uden manuel indtastning.
    /// </summary>
    private async Task EnsureMacKnownAsync()
    {
        if (_macLookupDone || _config is null ||
            !string.IsNullOrWhiteSpace(_config.MacAddress))
            return;
        _macLookupDone = true;
        var mac = await MacLookup.LookupAsync(_config.Host);
        if (mac is null || _config is null) return;
        try
        {
            _config = _config with { MacAddress = mac };
            _config.Save();
            if (_client is not null) _client.MacAddress = mac;
        }
        catch (Exception)
        {
            // MAC-gemning er bedst-muligt.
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
        if (!PrivateIp.IsPrivate(host))
        {
            SetStatus($"'{host}' er ikke en privat LAN-adresse. " +
                      "TV'et skal være på det lokale netværk.");
            return;
        }
        try
        {
            var sameHost = _config is not null &&
                string.Equals(_config.Host, host, StringComparison.OrdinalIgnoreCase);
            // Ny vært = nyt TV: gamle credentials/MAC/pin må ikke følge med
            // (og en ugyldig adresse må aldrig gemmes før validering).
            var config = sameHost
                ? _config!
                : new TvConfig(host, null, null, null);
            config.Save();
            AdoptConfig(config);
            SetStatus($"Forbinder til {host} …");
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            if (!HandleNotPaired(ex))
            {
                SetConnectionState(TvConnectionState.NotFound);
                SetStatus($"Forbindelse fejlede: {FriendlyError(ex)}");
            }
        }
    }

    private async void PairTvButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PairingWindow(_config) { Owner = this };
        dialog.ShowDialog();
        if (dialog.ResultConfig is { } config)
        {
            AdoptConfig(config);
            SetStatus("Konfiguration opdateret fra PAR TV — forbinder igen.");
            await RefreshStateAsync();
        }
    }

    private async void SearchTvButton_Click(object sender, RoutedEventArgs e) =>
        await DiscoverAndConnectAsync();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshStateAsync();
        if (!_tvOn || !_tvResponds) return;
        await RefreshAmbilightTelemetryAsync();
        await LoadChannelsAsync();
        await LoadAppsAsync();
    }

    // ---------- Strøm ----------

    private async void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        if (_tvOn && _tvResponds)
        {
            // Sluk: powerstate Standby (Standby-tasten som fallback).
            if (!await RunTvAsync(c => c.SetPowerStateAsync(false), "Standby"))
                await RunTvAsync(c => c.SendKeyAsync(Keys.Standby), "Standby (tast)");
        }
        else
        {
            // Tænd: prøv powerstate On først; svarer TV'et ikke, så WOL.
            var turnedOn = await RunTvAsync(c => c.SetPowerStateAsync(true), "Tænd");
            if (!turnedOn)
                await WakeTvAsync();
        }
        await Task.Delay(600);
        await RefreshStateAsync();
    }

    private async void WakeButton_Click(object sender, RoutedEventArgs e)
    {
        await WakeTvAsync();
        await RefreshStateAsync();
    }

    private async Task WakeTvAsync()
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            if (string.IsNullOrWhiteSpace(_client.MacAddress) && _config is not null)
            {
                // Sidste chance: ARP-tabellen kan stadig kende TV'et.
                var mac = await MacLookup.LookupAsync(_config.Host);
                if (mac is not null)
                {
                    _client.MacAddress = mac;
                    _config = _config with { MacAddress = mac };
                    try { _config.Save(); } catch (Exception) { /* bedst-muligt */ }
                }
            }
            var woke = await _client.WakeAsync();
            SetStatus(woke
                ? "TV vågnede (Wake-on-LAN)."
                : "Wake-on-LAN sendt, men TV'et svarede ikke. Tjek, at netværksstandby/" +
                  "Wake-on-LAN er slået til på TV'et (Indstillinger → Netværk).");
        }
        catch (Exception ex)
        {
            SetStatus($"Wake-on-LAN fejlede: {FriendlyError(ex)}");
        }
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
        _volumeDebounce?.Dispose();
        var debounce = _volumeDebounce = new CancellationTokenSource();
        try
        {
            await Task.Delay(400, debounce.Token);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        if (debounce.IsCancellationRequested) return;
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

    private async void LiveTv_Click(object sender, RoutedEventArgs e)
    {
        if (await RunTvAsync(c => c.SelectLiveTvAsync(), "Live TV"))
        {
            await Task.Delay(500);
            await RefreshStateAsync();
        }
    }

    private async void Hdmi_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse((string?)((Button)sender).Tag, out var hdmi)) return;
        if (await RunTvAsync(c => c.SelectHdmiAsync(hdmi), $"HDMI {hdmi}"))
            TvScreenInfoText.Text = $"Kilde: HDMI {hdmi}";
    }

    // ---------- Navigation ----------

    private async void Nav_Click(object sender, RoutedEventArgs e)
    {
        var key = (string)((Button)sender).Tag;
        await RunTvAsync(c => c.SendKeyAsync(key), $"Tast {key}");
    }

    /// <summary>Cifferknap (Tag = "0"–"9"): sender Digit-tasten til TV'et.</summary>
    private async void Digit_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse((string?)((Button)sender).Tag, out var digit) &&
            digit is >= 0 and <= 9)
            await RunTvAsync(c => c.SendKeyAsync(Keys.Digit(digit)), $"Tast {digit}");
    }

    // ---------- Tastaturgenveje ----------

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Tekstfelter, lister og slideren beholder deres egne taster.
        if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox or ListViewItem or Slider) return;
        // En fokuseret knap håndterer selv Enter/mellemrum (klik).
        if (Keyboard.FocusedElement is Button && e.Key is Key.Enter or Key.Space) return;

        // Afgør handlingen og markér Handled SYNKRONT — ellers når WPF at
        // flytte fokus/scrolle, mens netværkskaldet kører.
        Func<Task>? action = e.Key switch
        {
            Key.Up => () => RunTvAsync(c => c.SendKeyAsync(Keys.CursorUp), "Tast op"),
            Key.Down => () => RunTvAsync(c => c.SendKeyAsync(Keys.CursorDown), "Tast ned"),
            Key.Left => () => RunTvAsync(c => c.SendKeyAsync(Keys.CursorLeft), "Tast venstre"),
            Key.Right => () => RunTvAsync(c => c.SendKeyAsync(Keys.CursorRight), "Tast højre"),
            Key.Enter => () => RunTvAsync(c => c.SendKeyAsync(Keys.Confirm), "Tast OK"),
            Key.Escape or Key.Back => () => RunTvAsync(c => c.SendKeyAsync(Keys.Back), "Tast tilbage"),
            Key.OemPlus or Key.Add => VolumeUpAsync,
            Key.OemMinus or Key.Subtract => VolumeDownAsync,
            Key.M => MuteAsync,
            Key.PageUp => ChannelUpAsync,
            Key.PageDown => ChannelDownAsync,
            Key.H => () => RunTvAsync(c => c.SendKeyAsync(Keys.Home), "Tast hjem"),
            Key.G => () => RunTvAsync(c => c.SendKeyAsync(Keys.Guide), "Tast guide"),
            Key.S => () => RunTvAsync(c => c.SendKeyAsync(Keys.Source), "Tast kilde"),
            Key.I => () => RunTvAsync(c => c.SendKeyAsync(Keys.Info), "Tast info"),
            Key.A => () => RunTvAsync(c => c.SendKeyAsync(Keys.AmbilightOnOff), "Tast Ambilight"),
            Key.R => () => RunTvAsync(c => c.SendKeyAsync(Keys.Record), "Tast optag"),
            Key.Space => () => RunTvAsync(c => c.SendKeyAsync(Keys.PlayPause), "Tast afspil/pause"),
            _ => DigitAction(e.Key)
        };
        if (action is null) return;
        e.Handled = true;
        await action();
    }

    private Func<Task>? DigitAction(Key key)
    {
        var digit = key switch
        {
            >= Key.D0 and <= Key.D9 => key - Key.D0,
            >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
            _ => -1
        };
        if (digit < 0) return null;
        return () => RunTvAsync(c => c.SendKeyAsync(Keys.Digit(digit)), $"Tast {digit}");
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
                    "Opdatering fejlede — viser den cachede liste.";
                SetStatus($"Kunne ikke opdatere kanaler fra TV'et: {FriendlyError(ex)}");
            }
            else
            {
                ShowFallbackChannels($"TV'ets liste kunne ikke hentes ({FriendlyError(ex)})");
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
        try
        {
            _favorites.Set(channel.Ccid, isFavorite);
        }
        catch (Exception)
        {
            SetStatus("Favoritten kunne ikke gemmes lokalt.");
            return;
        }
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
        try
        {
            await LoadGuideCoreAsync();
        }
        catch (Exception)
        {
            GuideSrcText.Text = "TV-guiden kunne ikke indlæses. Tryk OPDATÉR GUIDE for at prøve igen.";
        }
    }

    private async Task LoadGuideCoreAsync()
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
        EpgGuide? guide;
        try
        {
            guide = await _epg.GetGuideAsync(forceRefresh: true);
        }
        catch (Exception)
        {
            GuideSrcText.Text = "Kunne ikke hente guiden live. Tjek internetforbindelsen og prøv igen.";
            SetStatus("TV-guide kunne ikke hentes.");
            return;
        }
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
            _appsLoaded = true;
            _apps.Clear();
            foreach (var app in apps) _apps.Add(app);
            RenderAppGrid();
            SetStatus($"{_apps.Count} apps hentet.");
        }
        catch (Exception ex)
        {
            if (!HandleNotPaired(ex)) SetStatus($"Kunne ikke hente apps: {FriendlyError(ex)}");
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
            var power = await _client.GetAmbilightPowerAsync();
            if (power is not null) _ambilightOn = power.Value;
            var current = await _client.GetAmbilightConfigurationAsync();
            AmbiTelePower.Text = _ambilightOn ? "Tændt" : "Slukket";
            AmbiTeleStyle.Text = current.StyleName ?? "–";
            AmbiTeleSetting.Text = current.MenuSetting ?? "–";
            if (current.MenuSetting is not null) _ambiSetting = current.MenuSetting;
            UpdateTvGlow();
        }
        catch (Exception ex)
        {
            if (!HandleNotPaired(ex)) SetStatus($"Kunne ikke hente Ambilight-status: {FriendlyError(ex)}");
        }
    }

    private async void RefreshAmbilight_Click(object sender, RoutedEventArgs e) =>
        await LoadAmbilightAsync();

    private async Task LoadAmbilightAsync()
    {
        if (_client is null) { SetStatus("TV er ikke konfigureret — brug PAR TV."); return; }
        try
        {
            _styles = await _client.GetAmbilightStylesAsync();
            _ambilightLoaded = true;
            AmbilightStyleCombo.ItemsSource = _styles.Select(s => s.StyleName).ToList();
            var current = await _client.GetAmbilightConfigurationAsync();
            AmbilightStyleCombo.SelectedItem = current.StyleName;
            UpdateAmbilightSettings(current.StyleName, current.MenuSetting);
            await RefreshAmbilightTelemetryAsync();
            SetStatus("Ambilight-stile hentet.");
        }
        catch (Exception ex)
        {
            if (!HandleNotPaired(ex)) SetStatus($"Kunne ikke hente Ambilight: {FriendlyError(ex)}");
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
            if (await RunTvAsync(c => c.SetAmbilightStyleAsync(style, setting),
                    $"Ambilight {style}/{setting}"))
                _ambiSetting = setting;
            await RefreshAmbilightTelemetryAsync();
        }
        else
        {
            SetStatus("Vælg stil og indstilling først (OPDATÉR STILE).");
        }
    }

    private async void AmbilightPowerOn_Click(object sender, RoutedEventArgs e)
    {
        if (await RunTvAsync(c => c.SetAmbilightPowerAsync(true), "Ambilight tænd"))
            _ambilightOn = true;
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbilightPowerOff_Click(object sender, RoutedEventArgs e)
    {
        if (await RunTvAsync(c => c.SetAmbilightPowerAsync(false), "Ambilight sluk"))
            _ambilightOn = false;
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbiProfile_Click(object sender, RoutedEventArgs e)
    {
        var parts = ((string)((Button)sender).Tag).Split('|');
        if (parts.Length != 2) return;
        if (await RunTvAsync(c => c.SetAmbilightStyleAsync(parts[0], parts[1]),
                $"Ambilight {parts[0]}/{parts[1]}"))
            _ambiSetting = parts[1];
        await RefreshAmbilightTelemetryAsync();
    }

    private async void AmbiRemoteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (await RunTvAsync(c => c.SendKeyAsync(Keys.AmbilightOnOff), "Ambilight til/fra"))
            _ambilightOn = !_ambilightOn;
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
        catch (Exception ex)
        {
            var message = $"ADB-tjek fejlede: {FriendlyError(ex)}";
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
        catch (Exception ex)
        {
            var message = $"APK-installation fejlede: {FriendlyError(ex)}";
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
