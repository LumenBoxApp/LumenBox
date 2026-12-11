using System.Windows;
using System.Windows.Input;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Changes a user's Moonlight base port. The service also checks that the port is free on the PC.</summary>
public partial class PortWindow : Window
{
    // The same limits as the service: it uses from port -5 to +21, and all of it below 49152 (Hyper-V reserves ports there).
    private const int MinPort = 1030, MaxPort = 49100, HostSunshine = 47989;
    private readonly string _name;
    private readonly int? _current;
    private readonly IReadOnlyDictionary<string, int> _others;
    private bool _busy;

    public PortWindow(string name, int? currentPort, bool running, IReadOnlyDictionary<string, int> otherPorts, string? hostAddress, bool isSession = false)
    {
        InitializeComponent();
        _name = name;
        _current = currentPort;
        _others = otherPorts;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => { PortBox.Focus(); PortBox.SelectAll(); };
        Closing += (_, e) => e.Cancel = _busy;

        TitleText.Text = L.T("Change the port of “{0}”", name);
        CurrentText.Text = currentPort is int c ? L.T("Now: {0}", (hostAddress is null ? "" : hostAddress + ":") + c) : L.T("Current port: not available");
        RunningBox.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (isSession)
            RunningText.Text = L.T("It is on: its Windows session and Sunshine restart on the new port (a few seconds). If someone is playing, their session will be cut off.");
        PortBox.Text = currentPort?.ToString() ?? "";
        Validate();
    }

    private string? Problem(out int port)
    {
        port = 0;
        if (!int.TryParse(PortBox.Text.Trim(), out port)) return L.T("Type a number.");
        if (port is < MinPort or > MaxPort) return L.T("It has to be between {0} and {1}.", MinPort, MaxPort);
        if (port == _current) return "";   // same as now: nothing to change, no error message
        foreach (var (n, p) in _others)
            if (Math.Abs(p - port) < 30) return L.T("Clashes with “{0}” (port {1}): leave a gap of at least 30.", n, p);
        if (Math.Abs(port - HostSunshine) < 30) return L.T("Clashes with the PC’s own Sunshine ({0}).", HostSunshine);
        return null;
    }

    private void Validate()
    {
        var problem = Problem(out var port);
        Hint.Foreground = (System.Windows.Media.Brush)FindResource(problem is { Length: > 0 } ? "Danger" : "Faint");
        Hint.Text = problem is { Length: > 0 }
            ? problem
            : port > 0
                ? L.T("It will use TCP {0}, {1} and {2}, and UDP {3}-{4} and {5}. In Moonlight: port {6}.", port - 5, port, port + 21, port + 9, port + 11, port + 13, port)
                : L.T("Between {0} and {1}.", MinPort, MaxPort);
        OkButton.IsEnabled = !_busy && problem is null;
        if (problem is null) OkButton.Content = L.T("Change to {0}", port);
    }

    private void PortBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsDigit);
    private void PortBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) { StatusBorder.Visibility = Visibility.Collapsed; Validate(); }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Problem(out var port) is not null) return;
        StatusBorder.Visibility = Visibility.Collapsed;
        _busy = true;
        OkButton.IsEnabled = CloseButton.IsEnabled = PortBox.IsEnabled = false;
        Cursor = Cursors.Wait;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SetPort, _name) { Port = port }, 15_000);
            if (r.Ok) { _busy = false; DialogResult = true; return; }
            ShowError(r.Error ?? L.T("The service did not accept the action."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _busy = false;
            Cursor = null;
            if (IsLoaded) { CloseButton.IsEnabled = PortBox.IsEnabled = true; Validate(); }
        }
    }

    private void ShowError(string text) { StatusText.Text = "✖  " + text; StatusBorder.Visibility = Visibility.Visible; }
}
