using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Asks for name, RAM and CPU and tells the service to create the user (creation continues on its card).</summary>
public partial class CreateWindow : Window
{
    // The same limits the service checks.
    private const int MinMem = 2, MaxMem = 24, MinCpu = 1, MaxCpu = 16;
    private static readonly Regex ValidName = new("^[a-z][a-z0-9-]{1,10}$");

    private readonly IReadOnlyCollection<string> _existing;
    private int _mem = 8, _cpu = 4;
    private bool _busy;

    public CreateWindow(IReadOnlyCollection<string> existingNames, double? storageFreeGB = null, string? storageDrive = null, IReadOnlyList<StorageDriveInfo>? drives = null)
    {
        InitializeComponent();
        _existing = existingNames;
        _storageFreeGB = storageFreeGB;
        _storageDrive = storageDrive;
        DiskPicker.SetRange(64, 2048, ZygoteDiskGB);
        DiskPicker.ValueChanged += (_, _) => UpdateNumbers();
        BuildDrives(drives ?? []);
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => NameBox.Focus();
        Closing += (_, e) => e.Cancel = _busy;
        UpdateNumbers();
    }

    private string? NameProblem(string n)
    {
        if (n.Length == 0) return "";
        if (!ValidName.IsMatch(n)) return L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters).");
        if (_existing.Contains(n)) return L.T("There is already a user called “{0}”.", n);
        return null;
    }

    private void NameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var problem = NameProblem(NameBox.Text.Trim());
        NameHint.Text = problem is { Length: > 0 } ? problem : L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters). It is also its Windows user name.");
        NameHint.Foreground = (System.Windows.Media.Brush)FindResource(problem is { Length: > 0 } ? "Danger" : "Faint");
        CreateButton.IsEnabled = !_busy && problem is null;
    }

    // Size of C: from 64 GB to 2 TB, in steps of 1. 256 is the Zygote's: with it the disk doesn't need touching on creation.
    public const int ZygoteDiskGB = 256;
    private int _disk => DiskPicker.Value;

    private void UpdateNumbers()
    {
        MemText.Text = L.T("{0} GB", _mem); CpuText.Text = _cpu.ToString();
        var free = _storageFreeGB is double f ? L.T(" {0} has {1:0} GB free.", _storageDrive ?? L.T("the PC’s disk"), f) : "";
        DiskHint.Text = L.T("This is what it will see as C:, but on the PC it only takes up what it fills (it starts at a few GB).{0} It can be enlarged later, not shrunk.", free);
        DiskHint.Foreground = (System.Windows.Media.Brush)FindResource(_storageFreeGB is double f2 && _disk > f2 ? "Danger" : "Faint");
        if (_storageFreeGB is double f3 && _disk > f3) DiskHint.Text += L.T(" Careful: that is more than the free space left; if it fills up, the PC will run out of space.");
    }

    private double? _storageFreeGB;
    private string? _storageDrive;

    // Drive for its disk: null = the data folder's.
    private string? _drive;
    private readonly List<(System.Windows.Controls.Button B, StorageDriveInfo D)> _driveButtons = [];

    private void BuildDrives(IReadOnlyList<StorageDriveInfo> drives)
    {
        if (drives.Count < 2) return;
        foreach (var d in drives)
        {
            var text = L.T("{0} · {1} GB free", d.Letter, d.FreeGB.ToString("0", L.Culture)) + (d.IsDataDrive ? L.T(" (data folder)") : "");
            var b = new System.Windows.Controls.Button { Content = text, Style = (Style)FindResource("BaseButton"), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8),
                                                         ToolTip = d.Label is null ? null : $"{d.Letter} {d.Label}" };
            System.Windows.Automation.AutomationProperties.SetName(b, text);
            b.Click += (_, _) => PickDrive(d);
            _driveButtons.Add((b, d));
            DrivePanel.Children.Add(b);
        }
        DriveBox.Visibility = Visibility.Visible;
        PickDrive(drives.FirstOrDefault(d => d.IsDataDrive) ?? drives[0]);
    }

    private void PickDrive(StorageDriveInfo d)
    {
        _drive = d.IsDataDrive ? null : d.Letter.TrimEnd(':');
        _storageFreeGB = d.FreeGB;
        _storageDrive = d.Letter;
        foreach (var (b, x) in _driveButtons)
        {
            bool on = x.Letter == d.Letter;
            b.BorderBrush = (System.Windows.Media.Brush)FindResource(on ? "Cyan" : "Line");
            b.Foreground = (System.Windows.Media.Brush)FindResource(on ? "Cyan" : "Text");
        }
        UpdateNumbers();
    }
    private void MemDown_Click(object s, RoutedEventArgs e) { _mem = Math.Max(MinMem, _mem - (_mem > 8 ? 2 : 1)); UpdateNumbers(); }
    private void MemUp_Click(object s, RoutedEventArgs e) { _mem = Math.Min(MaxMem, _mem + (_mem >= 8 ? 2 : 1)); UpdateNumbers(); }
    private void CpuDown_Click(object s, RoutedEventArgs e) { _cpu = Math.Max(MinCpu, _cpu - 1); UpdateNumbers(); }
    private void CpuUp_Click(object s, RoutedEventArgs e) { _cpu = Math.Min(MaxCpu, _cpu + 1); UpdateNumbers(); }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (_busy || NameProblem(name) is not null) return;
        DiskPicker.CommitPending();
        _busy = true;
        CreateButton.IsEnabled = CloseButton.IsEnabled = NameBox.IsEnabled = false;
        Cursor = Cursors.Wait;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Create, name) { MemoryGB = _mem, Cpu = _cpu, DiskGB = _disk == ZygoteDiskGB ? null : _disk, Drive = _drive }, 15_000);
            if (r.Ok) { _busy = false; DialogResult = true; return; }
            ShowError(r.Error ?? L.T("The service did not accept the creation."));
        }
        catch (ServiceUnavailableException ex) { ShowError(ex.Message); }
        finally
        {
            _busy = false;
            Cursor = null;
            if (IsLoaded) { CloseButton.IsEnabled = NameBox.IsEnabled = true; CreateButton.IsEnabled = NameProblem(NameBox.Text.Trim()) is null; }
        }
    }

    private void ShowError(string text) { StatusText.Text = "✖  " + text; StatusBorder.Visibility = Visibility.Visible; }
}
