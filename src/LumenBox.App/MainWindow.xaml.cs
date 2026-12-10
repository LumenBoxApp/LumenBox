using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using LumenBox.Core;

namespace LumenBox.App;

public partial class MainWindow : Window
{
    private static readonly CultureInfo Ui = L.Culture;
    private readonly ObservableCollection<InstanceCard> _cards = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _refreshing;

    public MainWindow()
    {
        InitializeComponent();
        Cards.ItemsSource = _cards;
        LangText.Text = L.Current.ToUpperInvariant();
        _timer.Tick += async (_, _) => await RefreshAsync();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        // Minimized, there is no need to ask as often.
        // (Hidden in the tray: every 15 s, to report soon whatever finishes.)
        StateChanged += (_, _) => _timer.Interval = WindowState == WindowState.Minimized ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(3);
        // Thumbnails: only with the window visible (minimized or hidden none are requested, so they cost nothing).
        _thumbTimer.Tick += async (_, _) => await RefreshThumbsAsync();
        Loaded += (_, _) => _thumbTimer.Start();

        // Tray: closing the window doesn't close the app (it reports results); "Exit" does.
        _tray = new Tray(ShowFromTray, ExitApp);
        // New versions on GitHub: shortly after starting and then once a day.
        _tray.UpdateCheckChanged += on => { if (on) _ = CheckUpdateAsync(); else ShowUpdate(null); };
        _updateTimer.Tick += async (_, _) => { _updateTimer.Interval = TimeSpan.FromHours(24); await CheckUpdateAsync(); };
        _updateTimer.Start();
        // When signing out or shutting down the PC it must not hide: that would block the shutdown.
        Application.Current.SessionEnding += (_, _) => { _exiting = true; _tray.Dispose(); };
        Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            Hide();
            _timer.Interval = TimeSpan.FromSeconds(15);
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray.Notify(L.T("LumenBox is still in the tray"), L.T("I’ll let you know here when something finishes. To close it completely: right-click the icon › Exit."));
            }
        };
    }

    private readonly Tray _tray;
    private bool _exiting, _trayHintShown;

    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private UpdateCheck.Release? _update;

    private async Task CheckUpdateAsync()
    {
        var r = await UpdateCheck.CheckAsync();
        if (r is null) { if (!UpdateCheck.Enabled) ShowUpdate(null); return; }   // on a network error, whatever was found stays
        ShowUpdate(r);
        if (UpdateCheck.MarkNotified(r))
            _tray.Notify(L.T("LumenBox {0} is available", UpdateCheck.Format(r.Version)), L.T("Open LumenBox to see what’s new and download it."));
    }

    private void ShowUpdate(UpdateCheck.Release? r)
    {
        _update = r;
        _tray.SetUpdate(r);
        UpdateButton.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        if (r is not null) UpdateText.Text = L.T("LumenBox {0} is available", UpdateCheck.Format(r.Version));
    }

    private void NewVersion_Click(object sender, RoutedEventArgs e) => Tray.OpenUrl(_update?.Url ?? UpdateCheck.ReleasesPage);

    /// <summary>Start with Windows: no window, only the tray icon (and its notifications).</summary>
    public void StartHidden()
    {
        _trayHintShown = true;
        _timer.Interval = TimeSpan.FromSeconds(15);
        _timer.Start();
        _ = RefreshAsync();
    }

    public void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _timer.Interval = TimeSpan.FromSeconds(3);
        Activate();
        _ = RefreshAsync();
    }

    private void ExitApp()
    {
        _exiting = true;
        _tray.Dispose();
        foreach (var w in _rescue.Values.ToList()) w.Close();
        Close();
        Application.Current.Shutdown();
    }

    // Results already seen (to report only the new ones).
    private readonly Dictionary<string, DateTime> _seenResults = new(StringComparer.OrdinalIgnoreCase);
    private bool _firstApply = true;

    /// <summary>Reports in the tray the actions that just finished, if the window isn't in front.</summary>
    private void NotifyFinished(ListResult list)
    {
        var results = new List<(string Name, OperationResult R)>();
        foreach (var i in list.Instances) if (i.LastResult is { } lr) results.Add((i.Name, lr));
        if (list.SetupLastResult is { } sr) results.Add((L.T("Set up the PC"), sr));
        foreach (var (name, r) in results)
        {
            bool isNew = !_seenResults.TryGetValue(name, out var seen) || seen != r.FinishedUtc;
            _seenResults[name] = r.FinishedUtc;
            if (!isNew || _firstApply || (IsVisible && IsActive && WindowState != WindowState.Minimized)) continue;
            if (DateTime.UtcNow - r.FinishedUtc > TimeSpan.FromMinutes(5)) continue;   // old (e.g. after restarting the service)
            _tray.Notify($"{(r.Ok ? "✔" : "✖")} {name}", r.Message, error: !r.Ok);
        }
        _firstApply = false;
        var on = list.Instances.Count(i => !i.Placeholder && i.State == VmStates.Running);
        var busy = list.Instances.Count(i => i.Operation is not null) + (list.Setup is null ? 0 : 1);
        _tray.SetTooltip("LumenBox  ·  " + L.T("{0} on", on) + (busy > 0 ? L.T("  ·  {0} in progress", busy) : ""));
    }

    private readonly DispatcherTimer _thumbTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private static readonly System.Net.Http.HttpClient ThumbHttp = new(new System.Net.Http.SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(1.5) })
    { Timeout = TimeSpan.FromSeconds(3) };
    private bool _thumbsBusy;

    private async Task RefreshThumbsAsync()
    {
        if (_thumbsBusy || !IsVisible || WindowState == WindowState.Minimized) return;
        _thumbsBusy = true;
        try
        {
            var cards = _cards.Where(c => c.WantsThumb).ToList();
            var results = await Task.WhenAll(cards.Select(c => FetchThumbAsync(c.Ip!)));
            for (int i = 0; i < cards.Count; i++) cards[i].SetThumb(results[i].Img, results[i].Uptime, results[i].Desktop);
        }
        finally { _thumbsBusy = false; }
    }

    private static async Task<(ImageSource? Img, long? Uptime, string? Desktop)> FetchThumbAsync(string ip)
    {
        try
        {
            using var r = await ThumbHttp.GetAsync($"http://{ip}:47100/shot?w=480");
            if (!r.IsSuccessStatusCode) return (null, null, null);
            long? up = r.Headers.TryGetValues("X-Uptime", out var v) && long.TryParse(v.FirstOrDefault(), out var u) ? u : null;
            // Captured desktop (system LumenShot): "Default" = the user's; "Winlogon" = lock, sign-in, UAC or updates.
            string? desk = r.Headers.TryGetValues("X-Desktop", out var dv) ? dv.FirstOrDefault() : null;
            var bytes = await r.Content.ReadAsByteArrayAsync();
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();
            return (bmp, up, desk);
        }
        catch { return (null, null, null); }
    }

    private bool _serviceBusy;

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var svc = await Task.Run(ServiceControl.Query);
            UpdateServiceButtons(svc);
            if (svc is ServiceState.Stopped or ServiceState.NotInstalled or ServiceState.Starting or ServiceState.Stopping)
            {
                ClearCards();
                ShowService(svc == ServiceState.Starting, svc switch
                {
                    ServiceState.Stopped => L.T("Stopped (users stay on)"),
                    ServiceState.Starting => L.T("Starting…"),
                    ServiceState.Stopping => L.T("Stopping…"),
                    _ => L.T("Not installed: reinstall LumenBox."),
                }, svc == ServiceState.Starting || svc == ServiceState.Stopping);
                return;
            }
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.List), 6000);
            if (!r.Ok || r.List is null) { ShowService(false, L.T("Responded with an error: ") + (r.Error ?? L.T("no details"))); return; }
            Apply(r.List);
            ShowService(true, L.T("Running  ·  {0:HH:mm:ss}", DateTime.Now));
        }
        catch (ServiceUnavailableException ex)
        {
            // Without the service nothing is known: no made-up states are shown.
            ClearCards();
            ShowService(false, ex.Message);
        }
        finally { _refreshing = false; }
    }

    private void ClearCards()
    {
        _cards.Clear();
        EmptyBox.Visibility = Visibility.Collapsed;
        SetupBox.Visibility = Visibility.Collapsed;
        StatUsers.Text = StatRam.Text = StatCpu.Text = StatGpu.Text = StatDisk.Text = "—";
        StatRunning.Text = StatCpuSub.Text = StatGpuSub.Text = StatRamSub.Text = StatDiskSub.Text = " ";
        StatCpuBar.Value = StatGpuBar.Value = StatRamBar.Value = StatDiskBar.Value = 0;
        _lastList = null;
        UpdateWeb(null);
        NewUserButton.IsEnabled = false;
    }

    private void UpdateServiceButtons(ServiceState s)
    {
        SvcStart.IsEnabled = !_serviceBusy && s == ServiceState.Stopped;
        SvcStop.IsEnabled = !_serviceBusy && s == ServiceState.Running;
        SvcRestart.IsEnabled = !_serviceBusy && s == ServiceState.Running;
    }

    private void Apply(ListResult list)
    {
        UpdateWeb(list);
        UpdateWebPanelDot(list);
        var names = list.Instances.Select(i => i.Name).ToHashSet();
        for (int i = _cards.Count - 1; i >= 0; i--)
            if (!names.Contains(_cards[i].Name)) _cards.RemoveAt(i);
        foreach (var s in list.Instances)
        {
            var card = _cards.FirstOrDefault(c => c.Name == s.Name);
            if (card is null) { card = new InstanceCard(s.Name); _cards.Add(card); }
            card.Update(s, list.HostAddresses, list.HostCpuCount, _webInstalled, _webRunning);
        }
        UpdateSetup(list);
        NotifyFinished(list);
        EmptyBox.Visibility = _cards.Count == 0 && list.BaseImageReady ? Visibility.Visible : Visibility.Collapsed;
        NewUserButton.IsEnabled = list.BaseImageReady && list.Setup is null;
        _lastList = list;
        Drives = list.Drives;

        // Summary. If a value of any running user is unknown, "+?" says so.
        var real = list.Instances.Where(i => !i.Placeholder).ToList();
        StatUsers.Text = real.Count.ToString(Ui);
        var running = real.Where(i => i.State == VmStates.Running).ToList();
        StatRunning.Text = L.T("{0} on", running.Count);

        // CPU: % of the whole PC they use together.
        if (running.Count == 0) { StatCpu.Text = "0 %"; StatCpuBar.Value = 0; }
        else if (running.All(i => i.CpuPercent is null)) { StatCpu.Text = L.T("measuring…"); StatCpuBar.Value = 0; }
        else
        {
            var cpu = running.Sum(i => i.CpuPercent ?? 0);
            StatCpu.Text = cpu.ToString("0.0", Ui) + " %" + Unknown(running, i => i.CpuPercent);
            StatCpuBar.Value = Math.Clamp(cpu / 100, 0, 1);
        }
        StatCpuSub.Text = list.HostCpuCount > 0 ? L.T("of the PC ({0} CPUs)", list.HostCpuCount) : L.T("of the PC");

        // GPU: sum of what each one uses (it can go over 100 % if they use different engines; the bar stays full).
        if (running.Count == 0) { StatGpu.Text = "0 %"; StatGpuBar.Value = 0; StatGpuSub.Text = L.T("nobody is using it"); }
        else if (running.All(i => i.GpuPercent is null)) { StatGpu.Text = L.T("not available"); StatGpuBar.Value = 0; StatGpuSub.Text = " "; }
        else
        {
            var gpu = running.Sum(i => i.GpuPercent ?? 0);
            StatGpu.Text = gpu.ToString("0", Ui) + " %" + Unknown(running, i => i.GpuPercent);
            StatGpuBar.Value = Math.Clamp(gpu / 100, 0, 1);
            var vram = running.Where(i => i.GpuMemMB is not null).Sum(i => i.GpuMemMB ?? 0) / 1024.0;
            StatGpuSub.Text = L.T("{0} GB VRAM", vram.ToString("0.0", Ui));
        }

        // RAM: what they take on the PC against the PC's RAM.
        var hostRamGB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        if (running.Count == 0) { StatRam.Text = L.T("{0} GB", 0); StatRamBar.Value = 0; }
        else if (running.All(i => i.RamUsedMB is null)) { StatRam.Text = L.T("not available"); StatRamBar.Value = 0; }
        else
        {
            var gb = running.Sum(i => i.RamUsedMB ?? 0) / 1024.0;
            StatRam.Text = L.T("{0} GB", gb.ToString("0.0", Ui)) + (running.Any(i => i.RamUsedMB is null) ? " +?" : "");
            StatRamBar.Value = hostRamGB > 0 ? Math.Clamp(gb / hostRamGB, 0, 1) : 0;
        }
        StatRamSub.Text = hostRamGB > 0 ? L.T("of {0:0} GB on the PC", hostRamGB) : " ";

        // Disk: used space of all the C: drives against their size, and the free space on the PC's disk.
        var withSize = real.Where(i => i.DiskSizeGB is not null).ToList();
        var withUse = withSize.Where(i => i.DiskFreeGB is not null).ToList();
        if (withUse.Count == 0)
        {
            StatDisk.Text = withSize.Count > 0 ? $"{withSize.Sum(i => i.DiskSizeGB ?? 0):0} GB" : L.T("unknown");
            StatDiskBar.Value = 0;
        }
        else
        {
            var used = withUse.Sum(i => Math.Max(0, (i.DiskSizeGB ?? 0) - (i.DiskFreeGB ?? 0)));
            var size = withUse.Sum(i => i.DiskSizeGB ?? 0);
            StatDisk.Text = L.T("{0} / {1} GB", used.ToString("0", Ui), size.ToString("0", Ui)) + (withUse.Count < real.Count ? " +?" : "");
            StatDiskBar.Value = size > 0 ? Math.Clamp(used / size, 0, 1) : 0;
        }
        var onHost = real.Where(i => i.DiskFileGB is not null).Sum(i => i.DiskFileGB ?? 0) + (list.ZygoteFileGB ?? 0);
        StatDiskSub.Text = list.StorageFreeGB is double free
            ? L.T("use {0} GB · {1} {2} free", onHost.ToString("0", Ui), list.StorageDrive, free.ToString("0", Ui))
            : L.T("take {0} GB on the PC", onHost.ToString("0", Ui));
        var diskTip = L.T("Used and size of all users’ C: drives (read while each one is on).\n") +
                      L.T("On the PC they take {0} GB: their disks {1} GB + the shared base (Zygote) {2} GB.", onHost.ToString("0.0", Ui), (onHost - (list.ZygoteFileGB ?? 0)).ToString("0.0", Ui), (list.ZygoteFileGB ?? 0).ToString("0.0", Ui));
        if (list.StorageFreeGB is double f2 && list.StorageTotalGB is double t2)
            diskTip += L.T("\n{0} has {1} GB free of {2} GB.", list.StorageDrive, f2.ToString("0.0", Ui), t2.ToString("0", Ui));
        // Other drives with users: their free space too.
        foreach (var d in list.Drives.Where(d => !d.IsDataDrive && real.Any(i => i.Drive == d.Letter)))
        {
            StatDiskSub.Text += L.T(" · {0} {1} free", d.Letter, d.FreeGB.ToString("0", Ui));
            diskTip += L.T("\n{0} has {1} GB free of {2} GB.", d.Letter, d.FreeGB.ToString("0.0", Ui), d.TotalGB.ToString("0", Ui));
        }
        StatDiskSub.ToolTip = StatDisk.ToolTip = diskTip;
    }

    private ListResult? _lastList;

    /// <summary>Drives that can hold users (from the last list), for the windows that pick one.</summary>
    public static IReadOnlyList<StorageDriveInfo> Drives { get; private set; } = [];

    // ── Prepare the PC (first time) ──

    private string? _setupLogPath;
    private bool _setupSending;

    private void UpdateSetup(ListResult list)
    {
        var show = !list.BaseImageReady || list.Setup is not null;
        SetupBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        // The ISO: if there is one in <data>\iso it is suggested by itself.
        if (string.IsNullOrEmpty(SetupIso.Text) && list.StorageRoot is { } root)
        {
            try
            {
                var iso = Directory.Exists(Path.Combine(root, "iso"))
                    ? Directory.EnumerateFiles(Path.Combine(root, "iso"), "*.iso").OrderByDescending(File.GetLastWriteTime).FirstOrDefault() : null;
                if (iso is not null) SetupIso.Text = iso;
            }
            catch { }
        }
        SetupStorage.Text = list.StorageRoot is null ? "" :
            L.T("Users are stored in {0}", list.StorageRoot) + (list.StorageFreeGB is double f ? L.T(" ({0} GB free on {1}).", f.ToString("0", Ui), list.StorageDrive) : ".") +
            L.T(" Each user only takes what changes from the base image.");
        var running = list.Setup is not null;
        SetupBrowse.IsEnabled = !running && !_setupSending;
        SetupGo.IsEnabled = !running && !_setupSending && File.Exists(SetupIso.Text);
        if (running)
        {
            var mins = (int)(DateTime.UtcNow - list.Setup!.StartedUtc).TotalMinutes;
            SetupStatus.Text = L.T("Setting up… {0} min so far. You can close the window: it keeps going in the background.", mins);
            SetupStatus.Foreground = (Brush)FindResource("Cyan");
            _setupLogPath = list.Setup.LogPath;
        }
        else if (list.SetupLastResult is { Ok: false } bad)
        {
            SetupStatus.Text = L.T("It didn’t work: ") + bad.Message;
            SetupStatus.Foreground = (Brush)FindResource("Danger");
            _setupLogPath = bad.LogPath;
        }
        else { SetupStatus.Text = ""; _setupLogPath = null; }
        SetupLog.Visibility = _setupLogPath is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetupBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Choose the Windows 11 ISO"),
            Filter = L.T("Disk image (*.iso)|*.iso"),
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        SetupIso.Text = dlg.FileName;
        if (_lastList is not null) UpdateSetup(_lastList);
    }

    private void SetupDownload_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://www.microsoft.com/software-download/windows11") { UseShellExecute = true }); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t open the browser"), ex.Message, L.T("OK")); }
    }

    private void SetupLog_Click(object sender, RoutedEventArgs e)
    {
        if (_setupLogPath is null || !File.Exists(_setupLogPath)) { DarkDialog.Show(this, L.T("Can’t find the log"), _setupLogPath ?? "", L.T("OK")); return; }
        new LogWindow(L.T("Set up the PC"), _setupLogPath) { Owner = this }.Show();
    }

    private async void SetupGo_Click(object sender, RoutedEventArgs e)
    {
        var iso = SetupIso.Text;
        if (!File.Exists(iso)) return;
        _setupSending = true;
        SetupGo.IsEnabled = SetupBrowse.IsEnabled = false;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Prepare) { IsoPath = iso, InputLocale = KeyboardLayout.Current() }, 10000);
            if (!r.Ok) { SetupStatus.Text = r.Error ?? L.T("The service did not accept the action."); SetupStatus.Foreground = (Brush)FindResource("Danger"); }
        }
        catch (ServiceUnavailableException ex) { SetupStatus.Text = ex.Message; SetupStatus.Foreground = (Brush)FindResource("Danger"); }
        finally { _setupSending = false; }
        await RefreshAsync();
    }

    // MoonlightWeb (linckosz) runs in this user's session: its state is checked here, not in the service.
    private bool _webInstalled, _webRunning;

    private void UpdateWeb(ListResult? l)
    {
        _webInstalled = MoonlightWebLocal.Installed;
        _webRunning = _webInstalled && MoonlightWebLocal.Running;
        WebButton.IsEnabled = _webInstalled;
        var (color, tip) = !_webInstalled ? ("#5A6384", L.T("MoonlightWeb is not installed (github.com/linckosz/moonlight-web)."))
                         : _webRunning ? ("#2EF2B8", L.T("MoonlightWeb: play the users from the browser.\n{0}\nAt home: https://<this PC’s IP>. Away from home: “Share”.", MoonlightWebLocal.LocalUrl))
                         : ("#FFB547", L.T("MoonlightWeb is stopped: clicking starts and opens it."));
        WebDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        WebButton.ToolTip = tip;
        ToolTipService.SetShowOnDisabled(WebButton, true);

        var shared = ShareTunnel.CurrentUrl();
        ShareDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(shared is null ? "#5A6384" : "#2EF2B8"));
        ShareButton.ToolTip = shared is null ? L.T("Share MoonlightWeb over the internet with a trycloudflare link and a PIN") : L.T("Shared at {0}", shared);
    }

    private async Task OpenWebAsync()
    {
        if (!MoonlightWebLocal.Installed) return;
        if (!MoonlightWebLocal.Running)
        {
            try { MoonlightWebLocal.Start(); } catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t start MoonlightWeb"), ex.Message, L.T("OK")); return; }
            for (int i = 0; i < 20 && !MoonlightWebLocal.Running; i++) await Task.Delay(500);
            await Task.Delay(2000);
        }
        try { Process.Start(new ProcessStartInfo(MoonlightWebLocal.LocalUrl) { UseShellExecute = true }); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t open the browser"), ex.Message, L.T("OK")); }
    }

    private async void Web_Click(object sender, RoutedEventArgs e) => await OpenWebAsync();

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        new ShareWindow { Owner = this }.ShowDialog();
        UpdateWeb(_lastList);
    }

    private async void OpenInBrowser_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard { Status: { Ip: { } ip, Port: int port } } card) return;
        var addr = $"{ip}:{port}";
        try { Clipboard.SetText(addr); } catch { }
        DarkDialog.Show(this, L.T("Add “{0}” to MoonlightWeb", card.Title),
            L.T("Copied: {0}\n\nIn MoonlightWeb, add a host and paste that address. It will give you a PIN: type it in “Pair” on this card.\n\nIf you already added it, there is no need to do it again.", addr), L.T("Open MoonlightWeb"));
        await OpenWebAsync();
    }

    private async void ChangePort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var others = (_lastList?.Instances ?? []).Where(i => i.Name != card.Name && i.Port is not null && !i.Placeholder)
                                                 .ToDictionary(i => i.Name, i => i.Port!.Value);
        var host = _lastList?.HostAddresses.FirstOrDefault();
        var w = new PortWindow(card.Name, card.Status?.Port, card.IsRunning, others, host) { Owner = this };
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    private async void Optimize_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is InstanceCard card) await SendActionAsync(card, Commands.Optimize);
    }

    private readonly Dictionary<string, RescueWindow> _rescue = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FriendsWindow> _friends = new(StringComparer.OrdinalIgnoreCase);

    private void Friends_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        if (_friends.TryGetValue(card.Name, out var open)) { open.Activate(); return; }
        // The window reads the card's state (which refreshes by itself) and whether the PC has WARP configured.
        var w = new FriendsWindow(card.Name, () => (card.Status, _lastList?.WarpConfigured ?? false, _lastList?.WarpBroker ?? false), RefreshAsync) { Owner = this };
        _friends[card.Name] = w;
        w.Closed += (_, _) => _friends.Remove(card.Name);
        w.Show();
    }

    private void Rescue_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard { Ip: { } ip } card) return;
        // One window per user: if it is already open, it is brought to the front.
        if (_rescue.TryGetValue(card.Name, out var open)) { open.Activate(); return; }
        var w = new RescueWindow(card.Name, ip) { Owner = this };
        _rescue[card.Name] = w;
        w.Closed += (_, _) => _rescue.Remove(card.Name);
        w.Show();
    }

    private async void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        card.Sending = true;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SetAutoStart, card.Name) { Enabled = !card.AutoStart }, 6000);
            card.SetLocalError(r.Ok ? null : r.Error ?? L.T("The service did not accept the change."));
        }
        catch (ServiceUnavailableException ex) { card.SetLocalError(ex.Message); }
        finally { card.Sending = false; }
        await RefreshAsync();
    }

    private static string Unknown(List<InstanceStatus> running, Func<InstanceStatus, double?> pick) =>
        running.Any(i => pick(i) is null) ? " +?" : "";

    private void ShowService(bool ok, string text, bool transitioning = false)
    {
        var c = (Color)ColorConverter.ConvertFromString(transitioning ? "#FFB547" : ok ? "#2EF2B8" : "#FF5C7A");
        ServicePill.ToolTip = text;
        ServiceDot.Fill = new SolidColorBrush(c);
        if (ServiceDot.Effect is DropShadowEffect glow) glow.Color = c;
        ServiceText.Text = text;
        ServiceText.Foreground = ok && !transitioning ? (Brush)FindResource("Muted") : new SolidColorBrush(c);
    }

    // ── Servicio ──

    private async Task ServiceActionAsync(string doing, Func<Task> action)
    {
        _serviceBusy = true;
        UpdateServiceButtons(ServiceState.Unknown);
        ShowService(true, doing, transitioning: true);
        try { await action(); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("LumenBox service"), ex.Message, L.T("OK")); }
        finally { _serviceBusy = false; }
        await RefreshAsync();
    }

    private string RunningWarning()
    {
        var busy = _cards.Where(c => c.HasOperation).Select(c => c.Name).ToList();
        return busy.Count == 0 ? "" : L.T("\n\nCareful: there are actions in progress ({0}). They will be cut off and their result may be left half done.", string.Join(", ", busy));
    }

    private async void SvcStart_Click(object sender, RoutedEventArgs e) =>
        await ServiceActionAsync(L.T("Starting…"), ServiceControl.StartAsync);

    private async void SvcStop_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialog.Show(this, L.T("Stop the service?"),
                L.T("Users that are on stay on (and you can keep playing), but the app won’t be able to start, stop or see them until you start it again.") + RunningWarning(),
                L.T("Stop service"), L.T("Cancel"), danger: true)) return;
        await ServiceActionAsync(L.T("Stopping…"), ServiceControl.StopAsync);
    }

    private async void SvcRestart_Click(object sender, RoutedEventArgs e)
    {
        var warn = RunningWarning();
        if (warn.Length > 0 && !DarkDialog.Show(this, L.T("Restart the service?"), L.T("Users that are on stay on.") + warn, L.T("Restart"), L.T("Cancel"), danger: true)) return;
        await ServiceActionAsync(L.T("Restarting…"), ServiceControl.RestartAsync);
    }

    // ── Create and delete ──


    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var text = DarkDialog.Prompt(this, L.T("Rename"),
            L.T("It is only the name shown in LumenBox and in new invitations. Internally it is still “{0}”, and Moonlight doesn’t need to be paired again. Leave it empty to go back to “{1}”.", card.Name, card.Name),
            L.T("Name"), card.Title, L.T("Save"));
        if (text is null || text == card.Title) return;
        card.Sending = true;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Rename, card.Name) { DisplayName = text }, 6000);
            card.SetLocalError(r.Ok ? null : r.Error ?? L.T("The service did not accept the change."));
        }
        catch (ServiceUnavailableException ex) { card.SetLocalError(ex.Message); }
        finally { card.Sending = false; }
        await RefreshAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var on = card.IsRunning ? L.T(" It is on now: it will be cut off at once, and anyone playing will lose what they haven’t saved.") : "";
        if (!DarkDialog.Show(this, L.T("Delete “{0}”?", card.Title),
                L.T("Its Windows, games, files, Moonlight pairing, network connection and firewall rules are deleted forever.{0}\n\nThis can’t be undone.", on),
                L.T("Delete forever"), L.T("Cancel"), danger: true, typeToConfirm: card.Name)) return;
        await SendActionAsync(card, Commands.Delete);
    }

    private async Task SendActionAsync(InstanceCard card, string cmd, int timeoutMs = 6000)
    {
        card.Sending = true;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(cmd, card.Name), timeoutMs);
            card.SetLocalError(r.Ok ? null : r.Error ?? L.T("The service did not accept the action."));
        }
        catch (ServiceUnavailableException ex) { card.SetLocalError(ex.Message); }
        finally { card.Sending = false; }
        await RefreshAsync();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is InstanceCard card) await SendActionAsync(card, Commands.Start);
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        bool yes = DarkDialog.Show(this, L.T("Shut down “{0}”?", card.Title),
            L.T("Its Windows shuts down cleanly. If someone is playing on it, their session will be cut off."),
            L.T("Shut down"), L.T("Cancel"), danger: true);
        if (yes) await SendActionAsync(card, Commands.Stop);
    }

    private async void ForceStop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var busy = card.HasOperation ? L.T(" Whatever it is doing now is cut off too.") : "";
        if (DarkDialog.Show(this, L.T("Force “{0}” to shut down?", card.Title),
                L.T("It is cut off at once, without waiting for its Windows, as if you unplugged it.{0} Anything unsaved is lost, and if Windows was updating, the next start may take longer.", busy),
                L.T("Force shutdown"), L.T("Cancel"), danger: true))
            await SendActionAsync(card, Commands.Kill, 30000);
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        if (DarkDialog.Show(this, L.T("Restart “{0}”?", card.Title),
                L.T("Its Windows shuts down cleanly and starts again (about a minute). If someone is playing on it, their session will be cut off."),
                L.T("Restart"), L.T("Cancel")))
            await SendActionAsync(card, Commands.Restart);
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var on = card.IsRunning
            ? L.T("It is on now: it shuts down cleanly, updates and starts again (about 3 minutes). If someone is playing, their session will be cut off.")
            : L.T("It is off: it updates and stays off (a couple of minutes).");
        if (DarkDialog.Show(this, L.T("Update “{0}”?", card.Title),
                L.T("This version’s LumenBox files and the GPU driver the PC has now are copied to it. Its games and files are not touched.\n\n{0}", on),
                L.T("Update"), L.T("Cancel")))
            await SendActionAsync(card, Commands.Update);
    }

    private async void Resize_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var w = new ResizeWindow(card.Name, card.Status?.DiskSizeGB, card.IsRunning, _lastList?.StorageFreeGB, _lastList?.StorageDrive) { Owner = this };
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    private async void Resources_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        var w = new ResourcesWindow(card.Name, card.Status?.MemoryGB, card.Status?.Cpu, card.IsRunning, _lastList?.HostCpuCount ?? 0) { Owner = this };
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        new PairWindow(card.Name, card.MoonlightAddress) { Owner = this }.ShowDialog();
        await RefreshAsync();
    }

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard { MoonlightAddress: { } addr } card) return;
        try { Clipboard.SetText(addr); card.FlashCopied(); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t copy"), ex.Message, L.T("OK")); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard { LogPath: { } path } card) return;
        if (!File.Exists(path)) { DarkDialog.Show(this, L.T("Can’t find the log"), path, L.T("OK")); return; }
        // Title: user and action (the file name is YYYYMMDD-HHMMSS-action.log).
        var parts = Path.GetFileNameWithoutExtension(path).Split('-');
        var what = parts.Length >= 3 && DateTime.TryParseExact(parts[0] + parts[1], "yyyyMMddHHmmss", Ui, DateTimeStyles.None, out var t)
            ? $"{card.Name} · {ActionName(parts[2])} · {t:dd/MM HH:mm}"
            : card.Name;
        new LogWindow(what, path) { Owner = this }.Show();
    }

    private static string ActionName(string kind) => kind switch
    {
        OperationKinds.Start => L.T("start"),
        OperationKinds.Stop => L.T("shut down"),
        OperationKinds.Restart => L.T("restart"),
        OperationKinds.Pair => L.T("pair Moonlight"),
        OperationKinds.Create => L.T("create"),
        OperationKinds.Delete => L.T("delete"),
        OperationKinds.Resize => L.T("enlarge disk"),
        OperationKinds.Port => L.T("change port"),
        OperationKinds.Optimize => L.T("free RAM"),
        OperationKinds.Kill => L.T("force shutdown"),
        OperationKinds.Resources => L.T("change RAM and CPU"),
        _ => kind,
    };

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    /// <summary>Language menu: the app restarts in the chosen language.</summary>
    private void Lang_Click(object sender, RoutedEventArgs e)
    {
        var bg = new SolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x27));
        var menu = new ContextMenu
        {
            PlacementTarget = LangButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Background = bg, Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x48)),
        };
        foreach (var (code, name) in L.Languages)
        {
            var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = code == L.Current, Foreground = Brushes.White, Background = bg };
            item.Click += (_, _) => Lang.Change(code);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
