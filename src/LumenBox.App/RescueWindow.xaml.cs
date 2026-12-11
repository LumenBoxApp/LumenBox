using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Rescue mode of a user: its live screen (LumenShot, without Sunshine) with mouse and keyboard, and fixes through WinRM
/// (restart Sunshine, sign out, restart Windows, see and close processes).
/// </summary>
public partial class RescueWindow : Window
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
    { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly CultureInfo Ui = L.Culture;
    private static Brush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    private static readonly Brush Ok = B("#2EF2B8"), Err = B("#FF5C7A"), Warn = B("#FFB547"), Muted = B("#8A93B2");

    private readonly string _name, _ip;
    private string? _key;
    private readonly CancellationTokenSource _cts = new();

    // Commands waiting to be sent to LumenShot (one per line). Consecutive moves are merged into the last one.
    private readonly List<string> _pending = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly HashSet<int> _keysDown = [];
    private readonly HashSet<string> _buttonsDown = [];
    private bool _keySynced;
    private volatile bool _closed;

    public sealed record ProcRow(int Id, string Name, string Detail, string Tip);

    public RescueWindow(string name, string ip)
    {
        InitializeComponent();
        _name = name;
        _ip = ip;
        Title = L.T("Rescue · {0}", name);
        TitleText.Text = L.T("Rescue · {0}", name);
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += async (_, _) =>
        {
            var senderTask = Task.Run(() => SenderLoopAsync(_cts.Token));
            var screenTask = ScreenLoopAsync(_cts.Token);
            _ = Task.WhenAll(senderTask, screenTask).ContinueWith(_ => { _cts.Dispose(); _signal.Dispose(); }, TaskScheduler.Default);
            await LoadKeyAsync();
            if (!_closed) Screen.Focus();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            // Whatever is still pressed is released before closing (otherwise a key would stay "stuck" inside).
            ReleaseAll();
            string body;
            lock (_pending) { body = string.Join("\n", _pending); _pending.Clear(); }
            try { _cts.Cancel(); } catch { }
            if (body.Length > 0 && _key is not null) _ = PostAsync(body, CancellationToken.None, retry: false);
        };
        Deactivated += (_, _) => ReleaseAll();
    }

    // ───────── Screen ─────────

    private async Task ScreenLoopAsync(CancellationToken ct)
    {
        int frames = 0; var since = DateTime.UtcNow; int fails = 0;
        while (!ct.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                using var r = await Http.GetAsync($"http://{_ip}:47100/shot?w=1600", ct);
                if (!r.IsSuccessStatusCode)
                {
                    var why = (await r.Content.ReadAsStringAsync(ct)).Trim();
                    ShowCenter(L.T("Its Windows responds, but gives no picture: {0}", why));
                    fails++;
                }
                else
                {
                    var bytes = await r.Content.ReadAsByteArrayAsync(ct);
                    var bmp = new BitmapImage();
                    using (var ms = new MemoryStream(bytes)) { bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = ms; bmp.EndInit(); }
                    bmp.Freeze();
                    Screen.Source = bmp;
                    CenterText.Visibility = Visibility.Collapsed;
                    string? desk = r.Headers.TryGetValues("X-Desktop", out var dv) ? dv.FirstOrDefault() : null;
                    var deskText = string.Equals(desk, "Winlogon", StringComparison.OrdinalIgnoreCase)
                        ? L.T("Windows screen (lock, sign-in, UAC or updates)") : L.T("User’s desktop");
                    StatusText.Text = $"{deskText}  ·  {bmp.PixelWidth}×{bmp.PixelHeight}";
                    frames++; fails = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch
            {
                fails++;
                ShowCenter(Screen.Source is null
                    ? L.T("LumenShot (the preview) isn’t responding.\nIts Windows may be starting, restarting or hung. Try the fixes on the right; if nothing responds, use “Force shutdown” on its card.")
                    : "");
                if (Screen.Source is not null) StatusText.Text = L.T("No new picture: its Windows isn’t responding right now");
            }
            if ((DateTime.UtcNow - since).TotalSeconds >= 2)
            {
                FpsText.Text = L.T("{0:0.0} frames/s", frames / (DateTime.UtcNow - since).TotalSeconds);
                frames = 0; since = DateTime.UtcNow;
            }
            // About 4 images per second at most; slower if it doesn't answer.
            var wait = fails > 0 ? 1500 : Math.Max(60, 250 - (int)(DateTime.UtcNow - started).TotalMilliseconds);
            try { await Task.Delay(wait, ct); } catch { return; }
        }
    }

    private void ShowCenter(string text)
    {
        CenterText.Text = text;
        CenterText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───────── Key ─────────

    private async Task LoadKeyAsync()
    {
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.RescueKey, _name), 6000);
            if (r.Ok) _key = r.Message;
            else SetAction(L.T("There is no key for mouse and keyboard: ") + r.Error, Err);
        }
        catch (ServiceUnavailableException ex) { SetAction(ex.Message, Err); }
    }

    // ───────── Mouse and keyboard ─────────

    private void Queue(string line)
    {
        if (_key is null) return;
        lock (_pending)
        {
            if (line.StartsWith("m ", StringComparison.Ordinal) && _pending.Count > 0 && _pending[^1].StartsWith("m ", StringComparison.Ordinal))
                _pending[^1] = line;
            else _pending.Add(line);
        }
        _signal.Release();
    }

    private async Task SenderLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(ct); } catch { return; }
            await Task.Delay(15, ct).ContinueWith(_ => { });   // batches whatever arrives at the same time
            string body;
            lock (_pending)
            {
                if (_pending.Count == 0) continue;
                body = string.Join("\n", _pending);
                _pending.Clear();
            }
            while (_signal.CurrentCount > 0) _signal.Wait(0);
            await PostAsync(body, ct, retry: true);
        }
    }

    private void OnUi(Action action)
    {
        if (_closed) return;
        try { Dispatcher.BeginInvoke(() => { if (!_closed) action(); }); }
        catch { }
    }

    private async Task PostAsync(string body, CancellationToken ct, bool retry)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{_ip}:47100/input") { Content = new StringContent(body, Encoding.ASCII, "text/plain") };
            req.Headers.Add("X-Key", _key);
            using var r = await Http.SendAsync(req, ct);
            if (r.IsSuccessStatusCode) return;
            var why = (await r.Content.ReadAsStringAsync(ct)).Trim();
            if ((int)r.StatusCode == 403 && retry && !_keySynced)
            {
                // The VM doesn't have the key (or has another one): the service copies it through WinRM and it is retried once.
                _keySynced = true;
                OnUi(() => SetAction(L.T("Copying the mouse and keyboard key to its Windows…"), Warn));
                var s = await PipeClient.SendAsync(new PipeRequest(Commands.Rescue, _name) { Action = RescueActions.SyncKey }, 90_000, ct);
                OnUi(() => SetAction(s.Ok ? L.T("Key copied: you can now use mouse and keyboard.") : L.T("I couldn’t copy the key: ") + s.Error, s.Ok ? Ok : Err));
                if (s.Ok) await PostAsync(body, ct, retry: false);
                return;
            }
            OnUi(() => SetAction(why switch
            {
                "no key" or "wrong key" => L.T("Its Windows doesn’t accept the app’s mouse and keyboard (key). Try closing and reopening this window."),
                "unknown command: m" or "this LumenShot is not the system one" => L.T("Its LumenShot is old: update its system to be able to control it from here."),
                _ => L.T("Mouse/keyboard: ") + why,
            }, Err));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServiceUnavailableException)
        {
            OnUi(() => StatusText.Text = L.T("Mouse and keyboard aren’t getting through: its Windows isn’t responding right now"));
        }
    }

    private (int X, int Y)? Norm(MouseEventArgs e)
    {
        if (Screen.ActualWidth < 1 || Screen.ActualHeight < 1 || Screen.Source is null) return null;
        var p = e.GetPosition(Screen);
        return ((int)Math.Clamp(p.X / Screen.ActualWidth * 65535, 0, 65535), (int)Math.Clamp(p.Y / Screen.ActualHeight * 65535, 0, 65535));
    }

    private void Screen_MouseMove(object sender, MouseEventArgs e)
    {
        if (Norm(e) is { } n) Queue($"m {n.X} {n.Y}");
    }

    private static string Btn(MouseButton b) => b switch { MouseButton.Right => "r", MouseButton.Middle => "m", _ => "l" };

    private void Screen_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Screen.Focus();
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right or MouseButton.Middle)) return;
        Screen.CaptureMouse();
        if (Norm(e) is { } n) Queue($"m {n.X} {n.Y}");
        Queue("d " + Btn(e.ChangedButton));
        _buttonsDown.Add(Btn(e.ChangedButton));
        e.Handled = true;
    }

    private void Screen_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right or MouseButton.Middle)) return;
        if (Norm(e) is { } n) Queue($"m {n.X} {n.Y}");
        Queue("u " + Btn(e.ChangedButton));
        _buttonsDown.Remove(Btn(e.ChangedButton));
        if (_buttonsDown.Count == 0) Screen.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Screen_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        Queue($"w {e.Delta}");
        e.Handled = true;
    }

    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);

    // Keys Windows marks as "extended" (otherwise, for example, the arrows come out as the numeric keypad).
    private static readonly HashSet<int> Extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5, 0x2C];

    private static string KeyLine(bool down, int vk) =>
        $"{(down ? "kd" : "ku")} {vk} {MapVirtualKey((uint)vk, 0)} {(Extended.Contains(vk) ? 1 : 0)}";

    private static int Vk(KeyEventArgs e)
    {
        var k = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, Key.DeadCharProcessed => e.DeadCharProcessedKey, _ => e.Key };
        return KeyInterop.VirtualKeyFromKey(k);
    }

    private void Screen_KeyDown(object sender, KeyEventArgs e)
    {
        int vk = Vk(e);
        if (vk is <= 0 or > 254) return;
        _keysDown.Add(vk);
        Queue(KeyLine(true, vk));
        e.Handled = true;   // also Alt, Tab, F10 or Alt+F4: they go to its Windows, not to this window
    }

    private void Screen_KeyUp(object sender, KeyEventArgs e)
    {
        int vk = Vk(e);
        if (vk is <= 0 or > 254) return;
        _keysDown.Remove(vk);
        Queue(KeyLine(false, vk));
        e.Handled = true;
    }

    private void Screen_GotFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        ScreenBorder.BorderBrush = (Brush)FindResource("Cyan");

    private void Screen_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        ScreenBorder.BorderBrush = (Brush)FindResource("Line");
        ReleaseAll();
    }

    /// <summary>Releases whatever is still pressed (when leaving the image or the window), so no key stays "stuck" inside.</summary>
    private void ReleaseAll()
    {
        foreach (var vk in _keysDown.ToList()) Queue(KeyLine(false, vk));
        foreach (var b in _buttonsDown.ToList()) Queue("u " + b);
        _keysDown.Clear(); _buttonsDown.Clear();
    }

    private void Combo(params int[] vks)
    {
        foreach (var v in vks) Queue(KeyLine(true, v));
        foreach (var v in Enumerable.Reverse(vks)) Queue(KeyLine(false, v));
        Screen.Focus();
    }

    private void Sas_Click(object sender, RoutedEventArgs e) { Queue("sas"); Screen.Focus(); }
    private void Win_Click(object sender, RoutedEventArgs e) => Combo(0x5B);
    private void AltTab_Click(object sender, RoutedEventArgs e) => Combo(0x12, 0x09);
    private void TaskMgr_Click(object sender, RoutedEventArgs e) => Combo(0x11, 0x10, 0x1B);
    private void Esc_Click(object sender, RoutedEventArgs e) => Combo(0x1B);

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { text = ""; }
        if (text.Length == 0) { SetAction(L.T("There is no text copied on the PC."), Warn); return; }
        if (text.Length > 2000) { SetAction(L.T("There is too much text copied (max. 2000 characters)."), Warn); return; }
        // In chunks, in UTF-16 hexadecimal (LumenShot only accepts ASCII in the body). Line breaks, as Enter.
        foreach (var part in text.Replace("\r\n", "\n").Split('\n').Select((s, i) => (s, i)))
        {
            if (part.i > 0) { Queue(KeyLine(true, 0x0D)); Queue(KeyLine(false, 0x0D)); }
            for (int i = 0; i < part.s.Length; i += 64)
            {
                var chunk = part.s.Substring(i, Math.Min(64, part.s.Length - i));
                if (chunk.Length > 0) Queue("t " + string.Join(' ', chunk.Select(c => ((int)c).ToString("x4"))));
            }
        }
        SetAction(L.T("Typed: {0} characters.", text.Length), Ok);
        Screen.Focus();
    }

    // ───────── Fixes through WinRM ─────────

    private void SetAction(string text, Brush brush) { ActionText.Text = text; ActionText.Foreground = brush; }

    private async Task<PipeResponse?> RescueAsync(string action, string doing, int? pid = null)
    {
        foreach (var b in new[] { SunshineBtn, LogoffBtn, RebootBtn, ProcsBtn }) b.IsEnabled = false;
        SetAction(doing, Warn);
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Rescue, _name) { Action = action, ProcessId = pid }, 90_000);
            if (!r.Ok) SetAction("✖  " + (r.Error ?? L.T("It didn’t work.")), Err);
            return r;
        }
        catch (Exception ex) { SetAction("✖  " + ex.Message, Err); return null; }
        finally { foreach (var b in new[] { SunshineBtn, LogoffBtn, RebootBtn, ProcsBtn }) b.IsEnabled = true; }
    }

    private async void Sunshine_Click(object sender, RoutedEventArgs e)
    {
        var r = await RescueAsync(RescueActions.Sunshine, L.T("Restarting Sunshine…"));
        if (r?.Ok == true) SetAction("✔  " + r.Message, Ok);
    }

    private async void Logoff_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialog.Show(this, L.T("Sign out “{0}”?", _name),
                L.T("All its programs close without saving. Windows signs in again by itself in a few seconds."), L.T("Sign out"), L.T("Cancel"), danger: true)) return;
        var r = await RescueAsync(RescueActions.Logoff, L.T("Signing it out…"));
        if (r?.Ok == true) SetAction("✔  " + r.Message, Ok);
    }

    private async void Reboot_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialog.Show(this, L.T("Restart the Windows of “{0}”?", _name),
                L.T("It restarts cleanly (as from its Start menu). If someone is playing, it will be cut off. It takes about a minute to come back."),
                L.T("Restart"), L.T("Cancel"), danger: true)) return;
        var r = await RescueAsync(RescueActions.Reboot, L.T("Restarting its Windows…"));
        if (r?.Ok == true) SetAction("✔  " + r.Message, Ok);
    }

    private async void Processes_Click(object sender, RoutedEventArgs e) => await LoadProcessesAsync();

    private async Task LoadProcessesAsync()
    {
        var r = await RescueAsync(RescueActions.Processes, L.T("Measuring its processes…"));
        if (r?.Ok != true) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<GuestProcess>>(r.Message ?? "[]", Protocol.Json) ?? [];
            ProcList.ItemsSource = list.Select(p => new ProcRow(p.Id, p.Name,
                $"{p.Cpu.ToString("0", Ui),3} %  {(p.MemMB >= 1024 ? L.T("{0} GB", (p.MemMB / 1024.0).ToString("0.0", Ui)) : L.T("{0} MB", p.MemMB)),7}",
                $"{p.Name} (PID {p.Id}{(p.Session is int s ? L.T(", session {0}", s) : "")})")).ToList();
            SetAction(L.T("Measured {0:HH:mm:ss}: CPU across all its CPUs for 1 s, and its memory.", DateTime.Now), Muted);
        }
        catch (JsonException ex) { SetAction(L.T("Invalid response: ") + ex.Message, Err); }
    }

    private async void Kill_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not ProcRow p) return;
        if (!DarkDialog.Show(this, L.T("Close “{0}”?", p.Name), L.T("It is closed by force (PID {0}) and unsaved work is lost. If it is a Windows process, its Windows may restart.", p.Id),
                L.T("Close"), L.T("Cancel"), danger: true)) return;
        var r = await RescueAsync(RescueActions.Kill, L.T("Closing {0}…", p.Name), p.Id);
        if (r?.Ok == true) { SetAction("✔  " + r.Message, Ok); await LoadProcessesAsync(); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Outside the image, Esc closes the window; inside, it goes to its Windows.
        if (e.Key == Key.Escape && !Screen.IsKeyboardFocused) { Close(); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }
}
