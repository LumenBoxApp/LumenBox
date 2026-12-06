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
sealed class UsageMonitor(Settings settings, Operations ops, AutoStartStore store)
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private const int MaxPoints = 6 * 360;   // 6 h, one every 10 s
    public static readonly int[] WakePorts = [9, 47009];
    private const string WakeRule = "LumenBox Wake-on-LAN";

    private readonly ResourceProbe _probe = new();
    private readonly ConcurrentDictionary<string, Queue<HistoryPoint>> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UserWatch> _watch = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastWake = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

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

    private async Task TickAsync(CancellationToken ct)
    {
        var defs = InstanceStore.LoadAll(settings.StorageRoot)
            .Where(d => d.Error is null && d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)).ToList();
        var running = defs.Where(d => HcsProbe.GetState(d.VmId).State == VmStates.Running).ToList();
        var now = DateTime.UtcNow;

        // Users no longer running (or deleted) start from scratch next time.
        foreach (var name in _watch.Keys.Where(n => !running.Any(d => d.Name == n)).ToList()) _watch.TryRemove(name, out _);
        foreach (var name in _history.Keys.Where(n => !defs.Any(d => d.Name == n)).ToList()) _history.TryRemove(name, out _);

        var samples = _probe.Measure(running.ToDictionary(d => d.Name, d => d.VmId, StringComparer.OrdinalIgnoreCase));
        await Task.WhenAll(running.Select(d => PollStatusAsync(d, now, ct)));

        var onDemand = store.OnDemand();
        foreach (var d in defs)
        {
            var on = running.Contains(d);
            var w = on ? _watch[d.Name] : null;
            samples.TryGetValue(d.Name, out var x);
            var point = new HistoryPoint
            {
                T = now,
                Cpu = on ? x?.CpuPercent : 0,
                Gpu = on ? x?.GpuPercent : 0,
                RamMB = on ? RamProbe.GetVmmemMB(d.Name) : 0,
                Playing = w?.Stream is not null,
            };
            var q = _history.GetOrAdd(d.Name, _ => new Queue<HistoryPoint>());
            lock (q) { q.Enqueue(point); while (q.Count > MaxPoints) q.Dequeue(); }
            if (w is null) continue;

            ApplyPriority(d, w);

            // Idle: on for its minutes with nobody playing, and no action in progress → clean shutdown.
            if (onDemand.TryGetValue(d.Name, out var od) && od.IdleMinutes > 0 && ops.GetRunning(d.Name) is null
                && IdleStopUtc(d.Name, od.IdleMinutes) is DateTime when && now >= when && !IsEditingLibrary(d.Name))
            {
                Log.Info($"'{d.Name}' has been {od.IdleMinutes} min without anyone playing: shutting it down.");
                var error = ops.TryStart(d.Name, OperationKinds.Stop);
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
        try
        {
            using var p = Process.GetProcessesByName("vmmemLumenBox-" + d.Name).FirstOrDefault();
            if (p is null) return;
            p.PriorityClass = want;
            w.AppliedPriority = want;
        }
        catch (Exception ex)
        {
            w.PriorityFailed = true;
            Log.Warn($"I couldn't change the priority of '{d.Name}': {ex.Message}");
        }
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
        if (HcsProbe.GetState(def.VmId).State == VmStates.Running || ops.GetRunning(def.Name) is not null) return;
        Log.Info($"Wake-on-LAN for '{def.Name}' from {from.Address}: starting it.");
        var error = ops.TryStart(def.Name, OperationKinds.Start);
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
