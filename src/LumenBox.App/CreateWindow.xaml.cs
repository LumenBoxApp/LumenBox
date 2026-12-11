using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Asks whether to create a concurrent Windows user session or an isolated VM, plus its options.</summary>
public partial class CreateWindow : Window
{
    // The same limits the service checks.
    private const int MinMem = 2, MaxMem = 24, MinCpu = 1, MaxCpu = 16;
    private static readonly Regex ValidName = new("^[a-z][a-z0-9-]{1,10}$");

    private readonly HashSet<string> _existing;
    private readonly bool _baseImageReady;
    private readonly SessionCapabilities? _sessionCaps;
    private int _mem = 8, _cpu = 4;
    private bool _isSession;
    private bool _useExistingAccount;
    private bool _busy;
    private bool _testingCreds;

    public CreateWindow(
        IReadOnlyCollection<string> existingNames,
        double? storageFreeGB = null,
        string? storageDrive = null,
        IReadOnlyList<StorageDriveInfo>? drives = null,
        bool baseImageReady = true,
        IReadOnlyList<string>? localUsers = null,
        SessionCapabilities? sessionCapabilities = null,
        IReadOnlyList<string>? renderAdapters = null)
    {
        InitializeComponent();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 48);
        _existing = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        _baseImageReady = baseImageReady;
        _sessionCaps = sessionCapabilities;
        _storageFreeGB = storageFreeGB;
        _storageDrive = storageDrive;
        DiskPicker.SetRange(64, 2048, ZygoteDiskGB);
        DiskPicker.ValueChanged += (_, _) => UpdateNumbers();
        BuildDrives(drives ?? []);

        var users = localUsers ?? [];
        foreach (var u in users) ExistingUserCombo.Items.Add(u);
        if (ExistingUserCombo.Items.Count > 0) ExistingUserCombo.SelectedIndex = 0;
        ExistingAccountBtn.IsEnabled = users.Count > 0;
        if (users.Count == 0)
        {
            ExistingAccountBtn.ToolTip = L.T("No existing local Windows accounts were found.");
            ToolTipService.SetShowOnDisabled(ExistingAccountBtn, true);
        }

        RenderAdapterCombo.Items.Add(L.T("Automatic"));
        foreach (var gpu in renderAdapters ?? []) RenderAdapterCombo.Items.Add(gpu);
        RenderAdapterCombo.SelectedIndex = 0;

        VmModeBtn.IsEnabled = _baseImageReady;
        if (!_baseImageReady)
        {
            ModeHint.Text = L.T("To create virtual machines, set up this PC with a Windows 11 ISO first. You can create Windows user sessions right away.");
            ModeHint.Visibility = Visibility.Visible;
        }

        // Default to Session when Zygote isn't ready; otherwise default to VM (user can switch with one click).
        UpdateSessionPreflight();
        SetMode(isSession: !_baseImageReady);
        SetAccountMode(useExisting: false);

        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => NameBox.Focus();
        Closing += (_, e) => e.Cancel = _busy;
        UpdateNumbers();
    }

    private void UpdateSessionPreflight()
    {
        if (_sessionCaps is null) { SessionPreflightBorder.Visibility = Visibility.Collapsed; return; }
        var issues = new List<string>();
        if (!_sessionCaps.ConcurrentRdpReady)
            issues.Add(L.T("Multi-session RDP (TermWrap/RDPWrap) was not detected: Windows may block concurrent sessions."));
        if (!_sessionCaps.SunshineMsiReady)
            issues.Add(L.T("Sunshine installer MSI was not found in the payload folder."));
        if (issues.Count == 0)
        {
            SessionPreflightBorder.Background = CreateFrozenBrush("#122EF2B8");
            SessionPreflightBorder.BorderBrush = CreateFrozenBrush("#402EF2B8");
            SessionPreflightText.Foreground = SessionAccent;
            SessionPreflightText.Text = L.T("Ready for concurrent Windows sessions (RDP multi-session and Sunshine available).");
        }
        else
        {
            SessionPreflightBorder.Background = CreateFrozenBrush("#14FFB547");
            SessionPreflightBorder.BorderBrush = CreateFrozenBrush("#40FFB547");
            SessionPreflightText.Foreground = CreateFrozenBrush("#FFB547");
            SessionPreflightText.Text = "⚠  " + string.Join(" ", issues);
        }
        SessionPreflightBorder.Visibility = Visibility.Visible;
    }

    private void SessionMode_Click(object sender, RoutedEventArgs e) { if (!_busy) SetMode(true); }
    private void VmMode_Click(object sender, RoutedEventArgs e) { if (!_busy && _baseImageReady) SetMode(false); }

    private static readonly Brush SessionAccent = CreateFrozenBrush("#2EF2B8");
    private static Brush CreateFrozenBrush(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }

    private void SetMode(bool isSession)
    {
        _isSession = isSession;
        HideError();
        SessionOptionsPanel.Visibility = isSession ? Visibility.Visible : Visibility.Collapsed;
        VmOptionsPanel.Visibility = isSession ? Visibility.Collapsed : Visibility.Visible;
        StyleToggle(SessionModeBtn, isSession, SessionAccent);
        StyleToggle(VmModeBtn, !isSession, (Brush)FindResource("Violet"));
        InfoBannerText.Text = isSession
            ? L.T("Creates a concurrent Windows user session with its own isolated Sunshine and Moonlight port. Starts in seconds without Hyper-V.")
            : L.T("It is created right away and then starts for the first time to install Sunshine, the virtual display and audio: about 4-5 minutes. You will see it on its card.");
        UpdateCreateEnabled();
    }

    private void NewAccount_Click(object sender, RoutedEventArgs e) { if (!_busy) SetAccountMode(false); }
    private void ExistingAccount_Click(object sender, RoutedEventArgs e) { if (!_busy) SetAccountMode(true); }

    private void SetAccountMode(bool useExisting)
    {
        _useExistingAccount = useExisting && ExistingUserCombo.Items.Count > 0;
        HideError();
        ExistingAccountPanel.Visibility = _useExistingAccount ? Visibility.Visible : Visibility.Collapsed;
        StyleToggle(NewAccountBtn, !_useExistingAccount);
        StyleToggle(ExistingAccountBtn, _useExistingAccount);
        UpdateCreateEnabled();
    }

    private void StyleToggle(Button btn, bool active, Brush? activeBrush = null)
    {
        var accent = activeBrush ?? (Brush)FindResource("Cyan");
        btn.BorderBrush = active ? accent : (Brush)FindResource("Line");
        btn.Foreground = active ? accent : (Brush)FindResource("Text");
    }

    private string? NameProblem(string n)
    {
        if (n.Length == 0) return "";
        if (!ValidName.IsMatch(n)) return L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters).");
        if (_existing.Contains(n)) return L.T("There is already a user called “{0}”.", n);
        return null;
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) { HideError(); UpdateCreateEnabled(); }
    private void ExistingUser_Changed(object sender, SelectionChangedEventArgs e) { HideError(); ClearCredTest(); UpdateCreateEnabled(); }
    private void ExistingPassword_Changed(object sender, RoutedEventArgs e) { HideError(); ClearCredTest(); UpdateCreateEnabled(); }

    private void ClearCredTest() { CredTestText.Visibility = Visibility.Collapsed; CredTestText.Text = ""; }

    private void UpdateCreateEnabled()
    {
        var problem = NameProblem(NameBox.Text.Trim());
        var defaultHint = _isSession && _useExistingAccount
            ? L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters).")
            : L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters). It is also its Windows user name.");
        NameHint.Text = problem is { Length: > 0 } ? problem : defaultHint;
        NameHint.Foreground = (Brush)FindResource(problem is { Length: > 0 } ? "Danger" : "Faint");
        bool hasCreds = ExistingUserCombo.SelectedItem is string && ExistingPasswordBox.Password.Length > 0;
        TestCredsButton.IsEnabled = !_busy && !_testingCreds && _isSession && _useExistingAccount && hasCreds;
        bool accountOk = !_isSession || !_useExistingAccount || hasCreds;
        CreateButton.IsEnabled = !_busy && !_testingCreds && problem is null && accountOk;
    }

    private async void TestCreds_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _testingCreds || ExistingUserCombo.SelectedItem is not string user || ExistingPasswordBox.Password.Length == 0) return;
        HideError();
        _testingCreds = true;
        ExistingUserCombo.IsEnabled = ExistingPasswordBox.IsEnabled = false;
        UpdateCreateEnabled();
        CredTestText.Text = L.T("Testing credentials…");
        CredTestText.Foreground = (Brush)FindResource("Muted");
        CredTestText.Visibility = Visibility.Visible;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.TestCredentials)
            {
                WindowsUser = user,
                WindowsPassword = ExistingPasswordBox.Password,
            }, 10_000);
            if (!IsLoaded) return;
            if (r.Ok)
            {
                CredTestText.Text = "✔  " + (r.Message ?? L.T("Credentials are valid."));
                CredTestText.Foreground = SessionAccent;
            }
            else
            {
                CredTestText.Text = "✖  " + (r.Error ?? L.T("Invalid credentials."));
                CredTestText.Foreground = (Brush)FindResource("Danger");
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                CredTestText.Text = "✖  " + ex.Message;
                CredTestText.Foreground = (Brush)FindResource("Danger");
            }
        }
        finally
        {
            _testingCreds = false;
            if (IsLoaded)
            {
                ExistingUserCombo.IsEnabled = ExistingPasswordBox.IsEnabled = !_busy;
                UpdateCreateEnabled();
            }
        }
    }

    // Size of C: from 64 GB to 2 TB, in steps of 1. 256 is the Zygote's: with it the disk doesn't need touching on creation.
    public const int ZygoteDiskGB = 256;
    private int _disk => DiskPicker.Value;

    private void UpdateNumbers()
    {
        MemText.Text = L.T("{0} GB", _mem); CpuText.Text = _cpu.ToString();
        var free = _storageFreeGB is double f ? L.T(" {0} has {1:0} GB free.", _storageDrive ?? L.T("the PC’s disk"), f) : "";
        DiskHint.Text = L.T("This is what it will see as C:, but on the PC it only takes up what it fills (it starts at a few GB).{0} It can be enlarged later, not shrunk.", free);
        DiskHint.Foreground = (Brush)FindResource(_storageFreeGB is double f2 && _disk > f2 ? "Danger" : "Faint");
        if (_storageFreeGB is double f3 && _disk > f3) DiskHint.Text += L.T(" Careful: that is more than the free space left; if it fills up, the PC will run out of space.");
    }

    private double? _storageFreeGB;
    private string? _storageDrive;

    // Drive for its disk: null = the data folder's.
    private string? _drive;
    private readonly List<(Button B, StorageDriveInfo D)> _driveButtons = [];

    private void BuildDrives(IReadOnlyList<StorageDriveInfo> drives)
    {
        if (drives.Count < 2) return;
        foreach (var d in drives)
        {
            var text = L.T("{0} · {1} GB free", d.Letter, d.FreeGB.ToString("0", L.Culture)) + (d.IsDataDrive ? L.T(" (data folder)") : "");
            var b = new Button
            {
                Content = text, Style = (Style)FindResource("BaseButton"), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8),
                ToolTip = d.Label is null ? null : $"{d.Letter} {d.Label}"
            };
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
        foreach (var (b, x) in _driveButtons) StyleToggle(b, x.Letter == d.Letter);
        UpdateNumbers();
    }

    private void MemDown_Click(object s, RoutedEventArgs e) { _mem = Math.Max(MinMem, _mem - (_mem > 8 ? 2 : 1)); UpdateNumbers(); }
    private void MemUp_Click(object s, RoutedEventArgs e) { _mem = Math.Min(MaxMem, _mem + (_mem >= 8 ? 2 : 1)); UpdateNumbers(); }
    private void CpuDown_Click(object s, RoutedEventArgs e) { _cpu = Math.Max(MinCpu, _cpu - 1); UpdateNumbers(); }
    private void CpuUp_Click(object s, RoutedEventArgs e) { _cpu = Math.Min(MaxCpu, _cpu + 1); UpdateNumbers(); }

    private void SetInputsEnabled(bool enabled)
    {
        CloseButton.IsEnabled = NameBox.IsEnabled = SessionModeBtn.IsEnabled = enabled;
        VmModeBtn.IsEnabled = enabled && _baseImageReady;
        NewAccountBtn.IsEnabled = enabled;
        ExistingAccountBtn.IsEnabled = enabled && ExistingUserCombo.Items.Count > 0;
        ExistingUserCombo.IsEnabled = ExistingPasswordBox.IsEnabled = enabled && !_testingCreds;
        RenderAdapterCombo.IsEnabled = enabled;
        VmOptionsPanel.IsEnabled = enabled;
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (_busy || _testingCreds || NameProblem(name) is not null) return;
        if (!_isSession) DiskPicker.CommitPending();
        HideError();
        _busy = true;
        CreateButton.IsEnabled = TestCredsButton.IsEnabled = false;
        SetInputsEnabled(false);
        Cursor = Cursors.Wait;
        try
        {
            PipeRequest req;
            if (_isSession)
            {
                req = new PipeRequest(Commands.Create, name)
                {
                    Backend = Backends.Session,
                    WindowsUser = _useExistingAccount ? ExistingUserCombo.SelectedItem as string : null,
                    WindowsPassword = _useExistingAccount ? ExistingPasswordBox.Password : null,
                    RenderAdapter = RenderAdapterCombo.SelectedIndex > 0 ? RenderAdapterCombo.SelectedItem as string : null,
                };
            }
            else
            {
                req = new PipeRequest(Commands.Create, name)
                {
                    Backend = Backends.Hcs,
                    MemoryGB = _mem,
                    Cpu = _cpu,
                    DiskGB = _disk == ZygoteDiskGB ? null : _disk,
                    Drive = _drive,
                };
            }
            var r = await PipeClient.SendAsync(req, 15_000);
            if (r.Ok) { _busy = false; DialogResult = true; return; }
            ShowError(r.Error ?? L.T("The service did not accept the creation."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _busy = false;
            Cursor = null;
            if (IsLoaded) { SetInputsEnabled(true); UpdateCreateEnabled(); }
        }
    }

    private void HideError() => StatusBorder.Visibility = Visibility.Collapsed;
    private void ShowError(string text) { StatusText.Text = "✖  " + text; StatusBorder.Visibility = Visibility.Visible; }
}
