using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Watches the running users every 10 s:
///  - usage history (CPU, GPU, RAM and whether someone plays), the last 6 hours, in memory;
///  - who is playing, asking each user's LumenShot (GET /status: Sunshine's session, resolution and fps);
///  - game mode: the VM of whoever is playing gets more priority on the PC (the guest pauses Windows Update by itself);
///  - the CPU priority chosen for each user (Low, Normal, High) on its vmmem process;
///  - shutting down when idle: on for the chosen minutes with nobody playing → clean shutdown.
/// And it listens for Moonlight's Wake-on-LAN (UDP 9 and 47009): a magic packet with a user's MAC starts it, if it has
/// "Start on demand" on.
/// </summary>
sealed class UsageMonitor(Settings settings, Operations ops, AutoStartStore store, SessionEngine sessions, GamepadIsolator gamepads) : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private const int MaxPoints = 6 * 360;   // 6 h, one every 10 s
    public static readonly int[] WakePorts = [9, 47009];
    private const string WakeRule = "LumenBox Wake-on-LAN";

    private readonly ResourceProbe _probe = new();
    private readonly ConcurrentDictionary<string, Queue<HistoryPoint>> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UserWatch> _watch = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastWake = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime WindowStartUtc, int Count, DateTime LastAttemptUtc)> _sessionRecoveries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public void Dispose() => _probe.Dispose();

    private sealed class UserWatch
    {
        public DateTime OnSinceUtc;          // first time seen running (or last action)
        public DateTime? LastPlayedUtc;
        public StreamStatus? Stream;
        public bool GameMode;
        public bool StatusKnown;             // its LumenShot answers /status
        public ProcessPriorityClass? AppliedPriority;
        public bool PriorityFailed;
    }

    public StreamStatus? Stream(string name) => _watch.TryGetValue(name, out var w) ? w.Stream : null;
    public bool GameMode(string name) => _watch.TryGetValue(name, out var w) && w.GameMode;

    /// <summary>When it will shut down for being idle (null = it won't, or it isn't known yet).</summary>
    public DateTime? IdleStopUtc(string name, int idleMinutes)
    {
        if (idleMinutes <= 0 || !_watch.TryGetValue(name, out var w) || !w.StatusKnown || w.Stream is not null) return null;
        var from = w.LastPlayedUtc is DateTime p && p > w.OnSinceUtc ? p : w.OnSinceUtc;
        return from.AddMinutes(idleMinutes);
    }

    public List<HistoryPoint> History(string name)
    {
        if (!_history.TryGetValue(name, out var q)) return [];
        lock (q) return q.ToList();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _ = Task.Run(() => WakeListenerAsync(ct));
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { Log.Warn("Monitor: " + ex.Message); }
            try { await Task.Delay(Every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private static bool IsSession(InstanceDef d) => d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);

    private async Task TickAsync(CancellationToken ct)
    {
        var defs = InstanceStore.LoadAll(settings.StorageRoot)
            .Where(d => d.Error is null && (d.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase) || IsSession(d)))
            .ToList();

        var running = new List<InstanceDef>();
        var runningVms = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var runningSessions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in defs)
        {
            if (IsSession(d))
            {
                var st = SessionProbe.GetState(d.WindowsUser);
                if (st.State == VmStates.Running && st.SessionId is int sid && sid > 0)
                {
                    running.Add(d);
                    runningSessions[d.Name] = sid;
                }
            }
            else if (HcsProbe.GetState(d.VmId).State == VmStates.Running)
            {
                running.Add(d);
                runningVms[d.Name] = d.VmId;
            }
        }
        var now = DateTime.UtcNow;

        // Users no longer running (or deleted) start from scratch next time.
        foreach (var name in _watch.Keys.Where(n => !running.Any(d => d.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList()) _watch.TryRemove(name, out _);
        foreach (var name in _history.Keys.Where(n => !defs.Any(d => d.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList()) _history.TryRemove(name, out _);

        // Session watchdog + late-install Steam auto-isolation.
        foreach (var d in defs)
        {
            if (!IsSession(d)) continue;
            if (runningSessions.ContainsKey(d.Name) && !string.IsNullOrWhiteSpace(d.WindowsUser)
                && !SteamIsolation.IsIsolatedForUser(d.Name, settings.StorageRoot) && SteamIsolation.HasHostSteam())
            {
                SteamIsolation.EnsureIsolated(d.Name, d.WindowsUser, settings.StorageRoot, msg => Log.Info($"[{d.Name}] {msg}"));
            }
            if (ops.GetRunning(d.Name) is not null || !sessions.NeedsRecovery(d)) continue;
            var rec = _sessionRecoveries.TryGetValue(d.Name, out var prev) ? prev : (WindowStartUtc: now, Count: 0, LastAttemptUtc: DateTime.MinValue);
            if (now - rec.WindowStartUtc > TimeSpan.FromMinutes(10)) rec = (now, 0, rec.LastAttemptUtc);
            if (rec.Count >= 2 || now - rec.LastAttemptUtc < TimeSpan.FromSeconds(60)) continue;
            _sessionRecoveries[d.Name] = (rec.WindowStartUtc, rec.Count + 1, now);
            Log.Warn($"Session watchdog: '{d.Name}' dropped its session or Sunshine; recovering (attempt {rec.Count + 1}/2)...");
            ops.TryStartNative(d.Name, OperationKinds.Start, (log, c) => sessions.StartAsync(d, log, c));
        }

        var samples = _probe.MeasureAll(runningVms, runningSessions);
        await Task.WhenAll(running.Select(d => IsSession(d) ? PollSessionStatusAsync(d, now, ct) : PollStatusAsync(d, now, ct)));

        // Reconcile per-session gamepad isolation (physical -> console, virtual ViGEmBus -> streaming Session).
        var streamingSessions = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in runningSessions)
        {
            if (_watch.TryGetValue(kv.Key, out var w) && w.Stream is not null)
                streamingSessions[kv.Key] = w.Stream.SinceUtc;
        }
        gamepads.Reconcile(runningSessions, streamingSessions);

        var onDemand = store.OnDemand();
        foreach (var d in defs)
        {
            bool isSession = IsSession(d);
            var on = running.Contains(d);
            var w = on && _watch.TryGetValue(d.Name, out var watch) ? watch : null;
            samples.TryGetValue(d.Name, out var x);
            long? ramMb = !on ? 0
                : isSession ? (runningSessions.TryGetValue(d.Name, out var sid) ? SessionProbe.GetSessionRamMB(sid) : null)
                : RamProbe.GetVmmemMB(d.Name);
            var point = new HistoryPoint
            {
                T = now,
                Cpu = on ? x?.CpuPercent : 0,
                Gpu = on ? x?.GpuPercent : 0,
                RamMB = ramMb,
                Playing = w?.Stream is not null,
            };
            var q = _history.GetOrAdd(d.Name, _ => new Queue<HistoryPoint>());
            lock (q) { q.Enqueue(point); while (q.Count > MaxPoints) q.Dequeue(); }
            if (w is null) continue;

            if (isSession) ApplySessionPriority(d, w);
            else ApplyPriority(d, w);

            // Idle: on for its minutes with nobody playing, and no action in progress → clean shutdown.
            if (onDemand.TryGetValue(d.Name, out var od) && od.IdleMinutes > 0 && ops.GetRunning(d.Name) is null
                && IdleStopUtc(d.Name, od.IdleMinutes) is DateTime when && now >= when && (isSession || !IsEditingLibrary(d.Name)))
            {
                Log.Info($"'{d.Name}' has been {od.IdleMinutes} min without anyone playing: shutting it down.");
                var error = isSession
                    ? ops.TryStartNative(d.Name, OperationKinds.Stop, (log, c) => sessions.StopAsync(d, false, log, c))
                    : ops.TryStart(d.Name, OperationKinds.Stop);
                if (error is not null) Log.Warn($"I couldn't shut '{d.Name}' down for being idle: {error}");
                else w.OnSinceUtc = now;   // doesn't try again every 10 s if the shutdown fails
            }
        }
    }

    private bool IsEditingLibrary(string name)
    {
        try
        {
            var f = Path.Combine(settings.StorageRoot, "library", "library.json");
            if (!File.Exists(f)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            return doc.RootElement.TryGetProperty("EditingBy", out var e) && e.ValueKind == JsonValueKind.String
                   && string.Equals(e.GetString(), name, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private async Task PollStatusAsync(InstanceDef d, DateTime now, CancellationToken ct)
    {
        var w = _watch.GetOrAdd(d.Name, _ => new UserWatch { OnSinceUtc = now });
        // While an action runs (start, restart...), the idle time counts from when it ends.
        if (ops.GetRunning(d.Name) is not null) w.OnSinceUtc = now;
        if (d.Ip is null) return;
        try
        {
            using var r = await Http.GetAsync($"http://{d.Ip}:47100/status", ct);
            if (!r.IsSuccessStatusCode) { w.StatusKnown = false; return; }
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            bool playing = root.TryGetProperty("playing", out var p) && p.ValueKind == JsonValueKind.True;
            w.StatusKnown = true;
            w.GameMode = root.TryGetProperty("gameMode", out var g) && g.ValueKind == JsonValueKind.True;
            if (!playing) { w.Stream = null; return; }
            string? Str(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            w.Stream = new StreamStatus
            {
                SinceUtc = DateTime.TryParse(Str("since"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var since) ? since.ToUniversalTime() : null,
                App = Str("app"),
                Resolution = Str("resolution"),
                Fps = root.TryGetProperty("fps", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : null,
            };
            w.LastPlayedUtc = now;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            // Old LumenShot (without /status), or Windows still starting: unknown, so it is never shut down for being idle.
            w.StatusKnown = false;
            w.Stream = null;
        }
    }

    /// <summary>
    /// Detects active Moonlight streams for a Session user by reading its isolated Sunshine log (same markers as LumenShot).
    /// Only considers entries after the most recent Sunshine startup banner so previous runs never bleed over.
    /// </summary>
    private async Task PollSessionStatusAsync(InstanceDef d, DateTime now, CancellationToken ct)
    {
        var w = _watch.GetOrAdd(d.Name, _ => new UserWatch { OnSinceUtc = now });
        if (ops.GetRunning(d.Name) is not null) w.OnSinceUtc = now;
        if (d.Port is not int port || !await NetProbe.TcpOpenAsync(d.Ip ?? "127.0.0.1", port, 600))
        {
            w.StatusKnown = false;
            w.Stream = null;
            w.GameMode = false;
            return;
        }
        if (ct.IsCancellationRequested) return;

        var logPath = Path.Combine(settings.StorageRoot, "logs", d.Name, "sunshine.log");
        if (!File.Exists(logPath))
        {
            w.StatusKnown = true;
            w.Stream = null;
            w.GameMode = false;
            return;
        }

        string text;
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - 512 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            text = await sr.ReadToEndAsync(ct);
        }
        catch
        {
            w.StatusKnown = false;
            w.Stream = null;
            return;
        }

        // Ignore lines prior to the latest Sunshine launch banner.
        int banner = text.LastIndexOf("Info: Sunshine version:", StringComparison.Ordinal);
        if (banner > 0)
        {
            int lineStart = text.LastIndexOf('\n', banner);
            text = lineStart >= 0 ? text[(lineStart + 1)..] : text[banner..];
        }

        bool playing = false;
        DateTime? since = null;
        string? app = null;
        string? resolution = null;
        int? fps = null;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length <= 25 || line[0] != '[') continue;
            if (!DateTime.TryParse(line.AsSpan(1, 23), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var when)) continue;

            if (line.Contains("CLIENT CONNECTED", StringComparison.Ordinal) || line.Contains("New streaming session started", StringComparison.Ordinal))
            {
                if (!playing) { playing = true; since = when.ToUniversalTime(); }
            }
            else if (line.Contains("CLIENT DISCONNECTED", StringComparison.Ordinal) || line.Contains("active sessions: 0]", StringComparison.Ordinal))
            {
                playing = false; since = null; resolution = null; fps = null;
            }
            int a = line.IndexOf("Executing [", StringComparison.Ordinal);
            if (a >= 0) { int b = line.IndexOf(']', a + 11); if (b > a) app = line.Substring(a + 11, b - a - 11); }
            if (!playing) continue;
            a = line.IndexOf("Desktop resolution [", StringComparison.Ordinal);
            if (a >= 0) { int b = line.IndexOf(']', a + 20); if (b > a) resolution = line.Substring(a + 20, b - a - 20); }
            a = line.IndexOf(" exactly ", StringComparison.Ordinal);
            if (a >= 0)
            {
                int b = line.IndexOf(" fps", a, StringComparison.Ordinal);
                if (b > a && double.TryParse(line.AsSpan(a + 9, b - a - 9), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f))
                    fps = (int)Math.Round(f);
            }
        }

        w.StatusKnown = true;
        w.GameMode = false;
        if (!playing) { w.Stream = null; return; }
        w.Stream = new StreamStatus { SinceUtc = since, App = app, Resolution = resolution, Fps = fps };
        w.LastPlayedUtc = now;
    }

    private void ApplySessionPriority(InstanceDef d, UserWatch w)
    {
        bool streaming = w.Stream is not null;
        var want = streaming ? ProcessPriorityClass.High : ProcessPriorityClass.Normal;
        w.GameMode = streaming;
        if (w.AppliedPriority == want || w.PriorityFailed) return;
        try
        {
            if (sessions.SetSunshinePriority(d, want))
                w.AppliedPriority = want;
        }
        catch (Exception ex)
        {
            w.PriorityFailed = true;
            Log.Warn($"I couldn't change Sunshine priority for '{d.Name}': {ex.Message}");
        }
    }

    /// <summary>
    /// Priority of its vmmem process (where its virtual CPUs run): the one chosen for the user, one step higher while
    /// someone plays (game mode).
    /// </summary>
    private void ApplyPriority(InstanceDef d, UserWatch w)
    {
        var want = (d.CpuPriority ?? "Normal") switch
        {
            "Low" => ProcessPriorityClass.BelowNormal,
            "High" => ProcessPriorityClass.AboveNormal,
            _ => ProcessPriorityClass.Normal,
        };
        if (w.Stream is not null)
            want = want switch
            {
                ProcessPriorityClass.BelowNormal => ProcessPriorityClass.Normal,
                ProcessPriorityClass.Normal => ProcessPriorityClass.AboveNormal,
                _ => ProcessPriorityClass.High,
            };
        if (w.AppliedPriority == want || w.PriorityFailed) return;
        Process[] procs;
        try { procs = Process.GetProcessesByName("vmmemLumenBox-" + d.Name); }
        catch { return; }
        try
        {
            if (procs.Length == 0) return;
            procs[0].PriorityClass = want;
            w.AppliedPriority = want;
        }
        catch (Exception ex)
        {
            w.PriorityFailed = true;
            Log.Warn($"I couldn't change the priority of '{d.Name}': {ex.Message}");
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    // ── Wake-on-LAN ──

    private async Task WakeListenerAsync(CancellationToken ct)
    {
        EnsureFirewallRule();
        var tasks = WakePorts.Select(port => ListenAsync(port, ct)).ToArray();
        await Task.WhenAll(tasks);
    }

    private async Task ListenAsync(int port, CancellationToken ct)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch (Exception ex)
        {
            Log.Warn($"I can't listen for Wake-on-LAN on UDP {port}: {ex.Message}");
            return;
        }
        using (udp)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(ct); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { continue; }
                if (ParseMagic(r.Buffer) is { } mac) OnWake(mac, r.RemoteEndPoint);
            }
        }
    }

    /// <summary>MAC of a magic packet (6 × FF and 16 times the MAC), as 12 uppercase hex digits. Null if it isn't one.</summary>
    public static string? ParseMagic(byte[] b)
    {
        for (int start = 0; start + 102 <= b.Length; start++)
        {
            int i = 0;
            while (i < 6 && b[start + i] == 0xFF) i++;
            if (i < 6) continue;
            var mac = b.AsSpan(start + 6, 6);
            bool ok = true;
            for (int k = 1; k < 16 && ok; k++)
                ok = b.AsSpan(start + 6 + 6 * k, 6).SequenceEqual(mac);
            if (ok) return Convert.ToHexString(mac);
        }
        return null;
    }

    private void OnWake(string mac, IPEndPoint from)
    {
        var def = InstanceStore.LoadAll(settings.StorageRoot)
            .FirstOrDefault(d => d.Mac is not null && d.Mac.Replace("-", "").Replace(":", "").Equals(mac, StringComparison.OrdinalIgnoreCase));
        if (def is null) return;   // another PC's
        if (!store.OnDemand().TryGetValue(def.Name, out var od) || !od.Wake)
        {
            Log.Info($"Wake-on-LAN for '{def.Name}' from {from.Address}, but it doesn't have “Start on demand” on.");
            return;
        }
        var now = DateTime.UtcNow;
        // Moonlight sends several packets to several ports: one start per minute is enough.
        if (_lastWake.TryGetValue(def.Name, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        _lastWake[def.Name] = now;
        bool isSession = IsSession(def);
        var state = isSession ? SessionProbe.GetState(def.WindowsUser).State : HcsProbe.GetState(def.VmId).State;
        if (state == VmStates.Running || ops.GetRunning(def.Name) is not null) return;
        Log.Info($"Wake-on-LAN for '{def.Name}' from {from.Address}: starting it.");
        var error = isSession
            ? ops.TryStartNative(def.Name, OperationKinds.Start, (log, ct) => sessions.StartAsync(def, log, ct))
            : ops.TryStart(def.Name, OperationKinds.Start);
        if (error is not null) Log.Warn($"I couldn't start '{def.Name}' on demand: {error}");
    }

    /// <summary>Lets the magic packets in (inbound UDP 9 and 47009, from the local network).</summary>
    private static void EnsureFirewallRule()
    {
        try
        {
            if (RunNetsh($"advfirewall firewall show rule name=\"{WakeRule}\"") == 0) return;
            var code = RunNetsh($"advfirewall firewall add rule name=\"{WakeRule}\" dir=in action=allow protocol=UDP localport={string.Join(',', WakePorts)} remoteip=localsubnet profile=any");
            if (code != 0) Log.Warn($"I couldn't create the firewall rule for Wake-on-LAN (netsh {code}).");
            else Log.Info("Firewall rule for Wake-on-LAN created.");
        }
        catch (Exception ex) { Log.Warn("Wake-on-LAN firewall rule: " + ex.Message); }
    }

    public static int RunNetsh(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return p.HasExited ? p.ExitCode : -1;
    }
}
