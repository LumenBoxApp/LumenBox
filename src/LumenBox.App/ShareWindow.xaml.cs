using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LumenBox.App;

/// <summary>Opens or closes the public MoonlightWeb link (trycloudflare) and gives access PINs for friends.</summary>
public partial class ShareWindow : Window
{
    private string? _url, _pin;
    private bool _busy;

    public ShareWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Closing += (_, e) => e.Cancel = _busy;
        Refresh();
    }

    private void Refresh()
    {
        bool installed = MoonlightWebLocal.Installed, running = installed && MoonlightWebLocal.Running;
        var (http, _) = MoonlightWebLocal.Ports();
        WebDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(running ? "#2EF2B8" : installed ? "#FFB547" : "#5A6384"));
        WebText.Text = !installed ? L.T("Not installed. Install it from github.com/linckosz/moonlight-web.")
                     : running ? L.T("Running (port {0}). The link points to this port.", http)
                     : L.T("It is stopped: start it so the link works.");
        WebStartButton.Visibility = installed && !running ? Visibility.Visible : Visibility.Collapsed;

        _url = ShareTunnel.CurrentUrl();
        UrlText.Text = _url ?? (ShareTunnel.Available ? L.T("closed") : L.T("not available (cloudflared.exe missing)"));
        UrlText.Foreground = (Brush)FindResource(_url is null ? "Muted" : "Cyan");
        CopyUrlButton.IsEnabled = _url is not null;
        OpenTunnelButton.IsEnabled = !_busy && _url is null && ShareTunnel.Available && running;
        CloseTunnelButton.IsEnabled = !_busy && _url is not null;
        TunnelHint.Text = ShareTunnel.StartedUtc() is DateTime since && _url is not null
            ? L.T("Open since {0:HH:mm}. It stays open even if you close LumenBox.", since.ToLocalTime())
            : L.T("Each time you open it you get a new address. It stays open even if you close LumenBox.");

        NewPinButton.IsEnabled = !_busy && running;
        CopyPinButton.IsEnabled = _pin is not null;
        CopyMessageButton.IsEnabled = _url is not null && _pin is not null;
        if (!CopyMessageButton.IsEnabled) CopyMessageText.Text = L.T("Copy message for your friend (link + PIN)");

        var others = ShareTunnel.OtherInstances();
        OthersBox.Visibility = others.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OthersText.Text = others.Length == 1
            ? L.T("There is another cloudflared open outside LumenBox (for example, one started by hand). If you no longer use it, close it.")
            : L.T("There are {0} cloudflared open outside LumenBox. If you no longer use them, close them.", others.Length);
    }

    private async Task Busy(Func<Task> action)
    {
        _busy = true; Cursor = Cursors.Wait; StatusBorder.Visibility = Visibility.Collapsed; Refresh();
        try { await action(); }
        catch (Exception ex) { StatusText.Text = "✖  " + ex.Message; StatusBorder.Visibility = Visibility.Visible; }
        finally { _busy = false; Cursor = null; if (IsLoaded) Refresh(); }
    }

    private async void WebStart_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        MoonlightWebLocal.Start();
        for (int i = 0; i < 20 && !MoonlightWebLocal.Running; i++) await Task.Delay(500);
        await Task.Delay(1500);
    });

    private async void OpenTunnel_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        UrlText.Text = L.T("opening… (a few seconds)");
        _url = await ShareTunnel.StartAsync(MoonlightWebLocal.Ports().Http);
    });

    private void CloseTunnel_Click(object sender, RoutedEventArgs e)
    {
        ShareTunnel.Stop();
        _url = null;
        Refresh();
    }

    private void StopOthers_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialog.Show(this, L.T("Close the other cloudflared?"), L.T("The tunnel you opened outside LumenBox is closed: anyone coming in through its link loses the connection."), L.T("Close"), L.T("Cancel"), danger: true)) return;
        ShareTunnel.StopOthers();
        Refresh();
    }

    private async void NewPin_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        var (pin, output) = await MoonlightWebLocal.NewPinAsync();
        if (pin is null) throw new InvalidOperationException(L.T("MoonlightWeb didn’t give a PIN. ") + output);
        _pin = pin;
        PinText.Text = pin;
        CopyMessageText.Text = L.T("Copy message for your friend (link + PIN)");
    });

    private void CopyUrl_Click(object sender, RoutedEventArgs e) => Copy(_url);
    private void CopyPin_Click(object sender, RoutedEventArgs e) => Copy(_pin);
    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_url is null || _pin is null) return;
        Copy(L.T("Go to {0} (best with Chrome or Edge), type the PIN {1} and choose which user you want to play on. The PIN only works for one device.", _url, _pin));
        CopyMessageText.Text = L.T("Copied ✓");
    }

    private void Copy(string? text)
    {
        if (text is null) return;
        try { Clipboard.SetText(text); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t copy"), ex.Message, L.T("OK")); }
    }
}
