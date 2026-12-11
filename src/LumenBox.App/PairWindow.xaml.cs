using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Asks for the Moonlight PIN and passes it to the service, which sends it to the isolated user's Sunshine.</summary>
public partial class PairWindow : Window
{
    private readonly string _name;
    private bool _busy;

    public PairWindow(string name, string? moonlightAddress)
    {
        InitializeComponent();
        _name = name;
        TitleText.Text = L.T("with user “{0}”", name);
        AddrRun.Text = moonlightAddress ?? L.T("(not available)");
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => PinBox.Focus();
        Closing += (_, e) => e.Cancel = _busy;   // it doesn't close halfway: the result arrives in a few seconds
    }

    private void PinBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void PinBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        PairButton.IsEnabled = !_busy && PinBox.Text.Length == 4 && PinBox.Text.All(char.IsAsciiDigit);

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || PinBox.Text.Length != 4 || !PinBox.Text.All(char.IsAsciiDigit)) return;
        SetBusy(true);
        ShowStatus(L.T("Sending the PIN to Sunshine…"), "#FFB547");
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Pair, _name) { Pin = PinBox.Text, ClientName = ClientBox.Text.Trim() }, 90_000);
            if (r.Ok)
            {
                ShowStatus("✔ " + (r.Message ?? L.T("Paired.")), "#2EF2B8");
                PairButton.Visibility = Visibility.Collapsed;
                CloseButton.Content = L.T("Close");
            }
            else
            {
                ShowStatus("✖ " + (r.Error ?? L.T("Pairing failed.")), "#FF5C7A");
                PinBox.SelectAll();
                PinBox.Focus();
            }
        }
        catch (Exception ex) { ShowStatus("✖ " + ex.Message, "#FF5C7A"); }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        PinBox.IsEnabled = ClientBox.IsEnabled = CloseButton.IsEnabled = !busy;
        PairButton.IsEnabled = !busy && PinBox.Text.Length == 4 && PinBox.Text.All(char.IsAsciiDigit);
        Cursor = busy ? Cursors.Wait : null;
    }

    private void ShowStatus(string text, string color)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(c);
        StatusBorder.Background = new SolidColorBrush(Color.FromArgb(0x14, c.R, c.G, c.B));
        StatusBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, c.R, c.G, c.B));
        StatusBorder.Visibility = Visibility.Visible;
    }
}
