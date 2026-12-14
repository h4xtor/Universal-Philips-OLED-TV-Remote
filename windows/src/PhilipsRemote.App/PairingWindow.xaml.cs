using System.Windows;
using System.Windows.Media;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Network;

namespace PhilipsRemote.App;

/// <summary>
/// PAR TV-dialog: PIN-parringsflowet i Stuekontrol-stilen. Erstatter den gamle
/// separate parringsfane. Efter vellykket parring (eller nulstillet
/// certifikatpin) ligger den opdaterede konfiguration i ResultConfig,
/// som MainWindow overtager, når dialogen lukkes.
/// Al parringslogik (Pairing, TOFU, lokal lagring) er uændret fra før —
/// kun indpakningen er ny.
/// </summary>
public partial class PairingWindow : Window
{
    private TvConfig? _currentConfig;
    private Pairing? _pairing;
    private Pairing.PairSession? _pairSession;
    private JointSpaceClient? _pairingClient;

    /// <summary>Opdateret konfiguration efter parring/pin-nulstilling — ellers null.</summary>
    public TvConfig? ResultConfig { get; private set; }

    public PairingWindow(TvConfig? currentConfig)
    {
        InitializeComponent();
        _currentConfig = currentConfig;
        PairHostText.Text = currentConfig?.Host ?? "";
    }


    /// <summary>GRØN = TV'et svarer/online, RØD = offline/fejl.</summary>
    private void SetPairStatus(string text, bool online = false)
    {
        var brush = (Brush)FindResource(online ? "OnlineBrush" : "OfflineBrush");
        PairStatusEllipse.Fill = brush;
        PairStatusText.Text = text;
        PairStatusText.Foreground = brush;
    }

    private async void StartPairing_Click(object sender, RoutedEventArgs e)
    {
        var host = PairHostText.Text.Trim();
        if (host.Length == 0 && _currentConfig is not null) host = _currentConfig.Host;
        if (host.Length == 0)
        {
            SetPairStatus("Indtast TV-adressen først.");
            return;
        }
        if (!PrivateIp.IsPrivate(host))
        {
            SetPairStatus($"'{host}' er ikke en privat LAN-adresse. TV'et skal være på det lokale netværk.");
            return;
        }

        try
        {
            _pairingClient?.Dispose();
            // Kendt certifikatpin for samme TV bæres med, så parringen ikke
            // stille accepterer et ændret certifikat (TOFU gælder også her).
            var knownPin = _currentConfig is not null && _currentConfig.Host == host
                ? _currentConfig.PinnedFingerprint : null;
            var anonConfig = new TvConfig(host, null, null, null, knownPin);
            _pairingClient = new JointSpaceClient(anonConfig);
            _pairing = new Pairing(_pairingClient);
            SetPairStatus("Sender parringsanmodning — TV'et viser snart en PIN…");
            _pairSession = await _pairing.BeginAsync();
            SetPairStatus($"PIN vises på TV'et nu — indtast de 4 cifre inden for {_pairSession.TimeoutSeconds} sek.", online: true);
            PairPinText.IsEnabled = true;
            ConfirmPairingButton.IsEnabled = true;
            PairPinText.Focus();
        }
        catch (Exception ex)
        {
            SetPairStatus($"Parring kunne ikke startes: {MainWindow.FriendlyError(ex)}");
            PairPinText.IsEnabled = false;
            ConfirmPairingButton.IsEnabled = false;
        }
    }

    private async void ConfirmPairing_Click(object sender, RoutedEventArgs e)
    {
        if (_pairing is null || _pairSession is null)
        {
            SetPairStatus("Start parringen først.");
            return;
        }
        var pin = PairPinText.Text.Trim();
        if (pin.Length != 4 || !pin.All(char.IsDigit))
        {
            SetPairStatus("PIN-koden skal bestå af præcis fire cifre.");
            return;
        }
        ConfirmPairingButton.IsEnabled = false;
        try
        {
            var granted = await _pairing.GrantAsync(_pairSession, pin);
            // Bevar evt. MAC-adresse, kun hvis det er samme TV som før.
            var mac = _currentConfig is not null && _currentConfig.Host == granted.Host
                ? _currentConfig.MacAddress : null;
            var saved = new TvConfig(granted.Host, mac,
                granted.Username, granted.AuthKey, granted.PinnedFingerprint);
            saved.Save();
            _currentConfig = saved;
            ResultConfig = saved;
            PairPinText.Text = "";
            PairPinText.IsEnabled = false;
            ConfirmPairingButton.IsEnabled = false;
            _pairing = null;
            _pairSession = null;
            _pairingClient?.Dispose();
            _pairingClient = null;
            // Luk dialogen med det samme: MainWindow overtager de nye
            // credentials og genhenter TV-status uden genstart.
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SetPairStatus($"Parring fejlede: {MainWindow.FriendlyError(ex)}");
            ConfirmPairingButton.IsEnabled = _pairSession is not null;
        }
    }

    private void ResetPin_Click(object sender, RoutedEventArgs e)
    {
        if (_currentConfig is null)
        {
            SetPairStatus("Ingen konfiguration at nulstille pinnen for.");
            return;
        }
        _currentConfig = _currentConfig.WithPinnedFingerprint(null);
        try
        {
            _currentConfig.Save();
        }
        catch (Exception)
        {
            SetPairStatus("Certifikatpinnen kunne ikke gemmes lokalt.");
            return;
        }
        ResultConfig = _currentConfig;
        SetPairStatus("Certifikatpin nulstillet. Næste forbindelse pinner TV'ets certifikat igen — kun på betroet netværk.");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _pairingClient?.Dispose();
        base.OnClosed(e);
    }
}
