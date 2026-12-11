using System.Windows;
using System.Windows.Input;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Grows a user's C:, 1 GB at a time. It only allows sizes larger than the current one (it can't shrink).</summary>
public partial class ResizeWindow : Window
{
    private const int MinGB = 64, MaxGB = 2048;   // the same limits as the service
    private static readonly int[] Suggested = [128, 256, 384, 512, 768, 1024, 1536, 2048];
    private readonly string _name;
    private readonly double? _freeHostGB;
    private readonly string? _drive;
    private bool _busy;

    public ResizeWindow(string name, double? currentGB, bool running, double? freeHostGB, string? drive)
    {
        InitializeComponent();
        _name = name;
        _freeHostGB = freeHostGB;
        _drive = drive;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Closing += (_, e) => e.Cancel = _busy;

        TitleText.Text = L.T("Enlarge the disk of “{0}”", name);
        CurrentText.Text = currentGB is double c ? L.T("Its C: now has {0:0.#} GB", c) : L.T("Current size: unknown (read while it is on)");
        RunningBox.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        // The minimum: 1 GB more than it has (rounded up).
        int min = currentGB is double cur ? Math.Max(MinGB, (int)Math.Ceiling(cur) + 1) : MinGB;
        if (min > MaxGB) { Picker.IsEnabled = OkButton.IsEnabled = false; Hint.Text = L.T("It already has the maximum (2 TB)."); return; }
        int start = Suggested.FirstOrDefault(s => s >= min + 31, MaxGB);   // initially, the next round size
        Picker.ValueChanged += (_, _) => Update();
        Picker.SetRange(min, MaxGB, Math.Min(start, MaxGB));
    }

    private void Update()
    {
        int size = Picker.Value;
        Hint.Text = L.T("On the PC it only takes up what it fills. Enlarging can’t be undone: it can’t be shrunk afterwards.");
        if (_freeHostGB is double f) Hint.Text += L.T(" {0} has {1:0} GB free.", _drive ?? L.T("the PC’s disk"), f);
        bool over = _freeHostGB is double f2 && size > f2;
        if (over) Hint.Text += L.T(" Careful: that is more than the free space left; if it fills up, the PC will run out of space.");
        Hint.Foreground = (System.Windows.Media.Brush)FindResource(over ? "Danger" : "Faint");
        OkButton.Content = L.T("Enlarge to {0} GB", size);
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        Picker.CommitPending();
        StatusBorder.Visibility = Visibility.Collapsed;
        _busy = true;
        OkButton.IsEnabled = CloseButton.IsEnabled = Picker.IsEnabled = false;
        Cursor = Cursors.Wait;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Resize, _name) { DiskGB = Picker.Value }, 15_000);
            if (r.Ok) { _busy = false; DialogResult = true; return; }
            ShowError(r.Error ?? L.T("The service did not accept the action."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _busy = false;
            Cursor = null;
            if (IsLoaded) OkButton.IsEnabled = CloseButton.IsEnabled = Picker.IsEnabled = true;
        }
    }

    private void ShowError(string text) { StatusText.Text = "✖  " + text; StatusBorder.Visibility = Visibility.Visible; }
}
