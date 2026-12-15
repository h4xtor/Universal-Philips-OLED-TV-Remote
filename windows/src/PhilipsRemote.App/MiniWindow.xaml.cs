using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PhilipsRemote.App;

/// <summary>
/// Kompakt always-on-top fjernbetjening. Vinduet ejer ingen TV-logik:
/// alle handlinger sendes som events til MainWindow, som bruger de samme
/// verificerede JointSpace-kald som den fulde visning.
/// </summary>
public partial class MiniWindow : Window
{
    public event Action<string>? ActionRequested;
    public event Action? FullViewRequested;
    public event Action? HelpRequested;

    /// <summary>Sættes af MainWindow, når hele appen lukker, så mini-vinduet
    /// ikke forhindrer lukning ved at skifte tilbage til fuld visning.</summary>
    public bool AllowClose { get; set; }

    public MiniWindow()
    {
        InitializeComponent();
    }

    public void SetChannel(string channelText, string statusText)
    {
        MiniChannelText.Text = channelText;
        MiniStatusText.Text = statusText;
    }

    /// <summary>Forbindelsesstatus: GRØN = online, RØD = offline.</summary>
    public void SetConnection(bool online, string text)
    {
        var brush = (Brush)FindResource(online ? "OnlineBrush" : "OfflineBrush");
        MiniOnlineEllipse.Fill = brush;
        MiniOnlineText.Text = text;
        MiniOnlineText.Foreground = brush;
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action })
            ActionRequested?.Invoke(action);
    }

    private void FullView_Click(object sender, RoutedEventArgs e) =>
        FullViewRequested?.Invoke();

    private void Help_Click(object sender, RoutedEventArgs e) =>
        HelpRequested?.Invoke();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        // Luk-knappen betyder "tilbage til fuld visning", ikke afslut app.
        e.Cancel = true;
        FullViewRequested?.Invoke();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        string? action = e.Key switch
        {
            Key.Up => "CursorUp",
            Key.Down => "CursorDown",
            Key.Left => "CursorLeft",
            Key.Right => "CursorRight",
            Key.Enter => "Confirm",
            Key.Escape or Key.Back => "Back",
            Key.H => "Home",
            Key.M => "Mute",
            Key.OemPlus or Key.Add => "VolumeUp",
            Key.OemMinus or Key.Subtract => "VolumeDown",
            Key.PageUp => "ChannelUp",
            Key.PageDown => "ChannelDown",
            _ => null
        };
        if (e.Key == Key.F1)
        {
            e.Handled = true;
            HelpRequested?.Invoke();
            return;
        }
        if (action is null) return;
        e.Handled = true;
        ActionRequested?.Invoke(action);
    }
}
