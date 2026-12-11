using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Runs the actions (ops.ps1 with powershell.exe), one at a time per user.
/// All the output goes to &lt;StorageRoot&gt;\logs\&lt;user&gt;\YYYYMMDD-HHMMSS-&lt;action&gt;.log.
/// The last result of each user is saved in logs\&lt;user&gt;\last-result.json so it survives service restarts.
/// </summary>
sealed class Operations(Settings settings)
{
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(40);
    private readonly ConcurrentDictionary<string, OperationInfo> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, OperationResult> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancel = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _opBackend = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastBackend = new(StringComparer.OrdinalIgnoreCase);

    public string GetBackend(string name) =>
        _opBackend.TryGetValue(name, out var b) ? b : _lastBackend.TryGetValue(name, out b) ? b : Backends.Hcs;

    /// <summary>Actions that "Force shutdown" can cut (they touch neither the disk nor the user's configuration).</summary>
    public static readonly string[] Interruptible = [OperationKinds.Start, OperationKinds.Stop, OperationKinds.Restart, OperationKinds.Optimize, OperationKinds.Pair];

    /// <summary>Actions during which pairing can happen at the same time (Sunshine may already answer while the session is awaited).</summary>
    public static readonly string[] PairAlongside = [OperationKinds.Start, OperationKinds.Restart, OperationKinds.Create, OperationKinds.Optimize];

    /// <summary>Key of an action that runs alongside the user's main one (it doesn't hide it on the card).</summary>
    private static string SideKey(string name, string kind) => $"{name}|{kind}";

    public OperationInfo? GetRunning(string name) => _running.TryGetValue(name, out var o) ? o : null;

    // Users being shut down by the PC shutdown: only shut down and force shutdown are accepted.
    private readonly ConcurrentDictionary<string, string> _blocked = new(StringComparer.OrdinalIgnoreCase);

    public void Block(IEnumerable<string> names, string reason) { foreach (var n in names) _blocked[n] = reason; }
    public void Unblock(IEnumerable<string> names) { foreach (var n in names) _blocked.TryRemove(n, out _); }

    /// <summary>Waits for the user's main action to finish. False if it is still in progress when the time runs out.</summary>
    public async Task<bool> WaitAsync(string name, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(name, out var t)) return true;
        await Task.WhenAny(t, Task.Delay(timeout, ct)).ConfigureAwait(false);
        return t.IsCompleted;
    }

    /// <summary>Cuts the user's main action in progress (kills its PowerShell) and waits for it to finish. False if there was none.</summary>
    public async Task<bool> CancelAsync(string name, TimeSpan timeout)
    {
        if (!_cancel.TryGetValue(name, out var cts)) return false;
        Log.Info($"Cutting off the action in progress on '{name}'.");
        try { cts.Cancel(); } catch { }
        if (_tasks.TryGetValue(name, out var t)) await Task.WhenAny(t, Task.Delay(timeout));
        return true;
    }

    /// <summary>Actions in progress, per user (to show the ones being created or deleted).</summary>
    public IReadOnlyDictionary<string, OperationInfo> AllRunning => _running;

    /// <summary>Creations that failed recently (the user no longer exists: the module undoes what was created).</summary>
    public IEnumerable<(string Name, OperationResult Result)> RecentFailedCreates(TimeSpan window) =>
        _last.Where(kv => kv.Value.Kind == OperationKinds.Create && !kv.Value.Ok && DateTime.UtcNow - kv.Value.FinishedUtc < window)
             .Select(kv => (kv.Key, kv.Value));

    public OperationResult? GetLast(string name)
    {
        if (_last.TryGetValue(name, out var r)) return r;
        try
        {
            var f = Path.Combine(LogDir(name), "last-result.json");
            if (File.Exists(f) && JsonSerializer.Deserialize<OperationResult>(File.ReadAllText(f), Protocol.Json) is { } saved)
                return _last.GetOrAdd(name, saved);
        }
        catch { }
        return null;
    }

    /// <summary>Launches the action. Returns null if it started, or the reason why not.</summary>
    public string? TryStart(string name, string kind, IReadOnlyList<string>? extraArgs = null) => TryStart(name, kind, extraArgs, out _);

    /// <summary>Same, but gives the task to whoever wants to wait for the result (pairing).</summary>
    public string? TryStart(string name, string kind, IReadOnlyList<string>? extraArgs, out Task<OperationResult>? task, IReadOnlyDictionary<string, string>? env = null)
    {
        task = null;
        if (_blocked.TryGetValue(name, out var why) && kind is not (OperationKinds.Stop or OperationKinds.Kill))
            return $"'{name}' doesn't accept actions now: {why}";
        var logDir = LogDir(name);
        Directory.CreateDirectory(logDir);
        var info = new OperationInfo
        {
            Kind = kind,
            StartedUtc = DateTime.UtcNow,
            LogPath = Path.Combine(logDir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{kind}.log"),
        };
        var key = name;
        if (kind == OperationKinds.Rescue)
        {
            // Rescue always runs separately: it also works with another action stuck (for example, a start that never finishes),
            // and doesn't change the state or the last result of the card.
            key = SideKey(name, kind);
            if (!_running.TryAdd(key, info)) return $"'{name}' already has a rescue action in progress.";
        }
        else if (!_running.TryAdd(key, info))
        {
            // Pairing while starting: runs separately, without hiding the main action.
            var main = _running.TryGetValue(name, out var m) ? m : null;
            if (kind == OperationKinds.Pair && main is not null && PairAlongside.Contains(main.Kind) && _running.TryAdd(SideKey(name, kind), info))
                key = SideKey(name, kind);
            else
                return $"'{name}' already has an action in progress ({Describe(main?.Kind ?? kind)}).";
        }
        // A new user with the name of a deleted one doesn't inherit its disk reading.
        if (kind == OperationKinds.Create) try { File.Delete(Path.Combine(logDir, "disk.json")); } catch { }
        if (key == name) _opBackend[name] = Backends.Hcs;
        var cts = new CancellationTokenSource();
        var tcs = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancel[key] = cts;
        _tasks[key] = tcs.Task;
        task = tcs.Task;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await RunAsync(name, key, info, extraArgs ?? [], env, cts, tcs.Task);
                tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return null;
    }

    public static string Describe(string kind) => kind switch
    {
        OperationKinds.Start => "start",
        OperationKinds.Stop => "shut down",
        OperationKinds.Pair => "pair Moonlight",
        OperationKinds.Create => "create",
        OperationKinds.Delete => "delete",
        OperationKinds.Restart => "restart",
        OperationKinds.Resize => "enlarge the disk",
        OperationKinds.Port => "change the port",
        OperationKinds.Optimize => "free RAM",
        OperationKinds.Kill => "force the shutdown",
        OperationKinds.Resources => "change the RAM and CPUs",
        OperationKinds.Rescue => "rescue",
        OperationKinds.Prepare => "set up the PC",
        OperationKinds.Update => "update",
        OperationKinds.Remote => "turn on playing from outside",
        OperationKinds.RemoteOff => "turn off playing from outside",
        OperationKinds.Snapshot => "take a snapshot",
        OperationKinds.SnapshotRestore => "go back to a snapshot",
        OperationKinds.SnapshotDelete => "delete a snapshot",
        OperationKinds.Template => "save it as a template",
        OperationKinds.TemplateDelete => "delete a template",
        OperationKinds.Backup => "back it up",
        OperationKinds.Limits => "change the limits",
        OperationKinds.Move => "move it to another drive",
        OperationKinds.Library => "change the game library",
        OperationKinds.LibraryCreate => "create the game library",
        OperationKinds.LibraryDelete => "delete the game library",
        OperationKinds.LibraryEdit => "edit the game library",
        OperationKinds.LibraryDone => "finish editing the game library",
        OperationKinds.Display => "change the resolution",
        _ => kind,
    };

    public string LogDir(string name) => Path.Combine(settings.StorageRoot, "logs", name);

    private async Task<OperationResult> RunAsync(string name, string key, OperationInfo info, IReadOnlyList<string> extraArgs, IReadOnlyDictionary<string, string>? env, CancellationTokenSource cts, Task selfTask)
    {
        var cancel = cts.Token;
        Log.Info($"Starting '{Describe(info.Kind)}' on '{name}' (log: {info.LogPath}).");
        OperationResult result;
        try { result = await RunScriptAsync(name, info, extraArgs, env, cancel); }
        catch (Exception ex)
        {
            result = new OperationResult { Kind = info.Kind, Ok = false, Message = "Internal service error: " + ex.Message, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
        }
        var lastFile = Path.Combine(LogDir(name), "last-result.json");
        if (info.Kind == OperationKinds.Delete && result.Ok)
        {
            // Deleted: its last result isn't saved, so a new user with the same name starts clean. The logs stay.
            _last.TryRemove(name, out _);
            _lastBackend.TryRemove(name, out _);
            try { File.Delete(lastFile); } catch { }
            try { File.Delete(Path.Combine(LogDir(name), "disk.json")); } catch { }
        }
        else if (info.Kind == OperationKinds.Rescue || (key != name && _running.ContainsKey(name)))
        {
            // Side action (pairing while starting): whoever asked for it already sees its result; it doesn't hide the main action's.
        }
        else
        {
            _last[name] = result;
            _lastBackend[name] = Backends.Hcs;
            try { File.WriteAllText(lastFile, JsonSerializer.Serialize(result, Protocol.Json)); } catch { }
        }
        if (key == name) _opBackend.TryRemove(new KeyValuePair<string, string>(name, Backends.Hcs));
        _tasks.TryRemove(new KeyValuePair<string, Task>(key, selfTask));
        _cancel.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
        cts.Dispose();
        _running.TryRemove(new KeyValuePair<string, OperationInfo>(key, info));
        (result.Ok ? (Action<string>)Log.Info : Log.Warn)($"Finished '{Describe(info.Kind)}' on '{name}': {result.Message}");
        return result;
    }

    private async Task<OperationResult> RunScriptAsync(string name, OperationInfo info, IReadOnlyList<string> extraArgs, IReadOnlyDictionary<string, string>? env, CancellationToken cancel)
    {
        var script = Path.Combine(settings.ScriptsDir, "ops.ps1");
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = settings.ScriptsDir,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                                  "-Module", settings.ModulePath, "-Op", info.Kind, "-Name", name })
            psi.ArgumentList.Add(a);
        foreach (var a in extraArgs) psi.ArgumentList.Add(a);
        // Secrets (the backup password) go in the environment, never on the command line or in the log.
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        string? resultLine = null;
        var gate = new object();
        bool logClosed = false;
        await using var log = new StreamWriter(info.LogPath!, append: false, new UTF8Encoding(true)) { AutoFlush = true };
        void Write(string line) { lock (gate) { if (!logClosed) log.WriteLine(line); } }
        try
        {
            Write($"LumenBox: {Describe(info.Kind)} '{name}' — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Write($"Module: {settings.ModulePath}");

            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                if (e.Data.StartsWith("##RESULT ", StringComparison.Ordinal)) { resultLine = e.Data[9..]; return; }
                Write(e.Data);
            };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) Write("[stderr] " + e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            // The base image (prepare the PC) can take much longer on a slow disk.
            var max = info.Kind == OperationKinds.Prepare ? TimeSpan.FromMinutes(120) : MaxDuration;
            cts.CancelAfter(max);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.CancelOutputRead(); } catch { }
                try { p.CancelErrorRead(); } catch { }
                try { p.Kill(entireProcessTree: true); } catch { }
                if (cancel.IsCancellationRequested)
                {
                    Write("Action cut off: a shutdown was requested (force shutdown, or the PC is shutting down).");
                    return new OperationResult { Kind = info.Kind, Ok = false, Message = "Cut off to shut it down.", LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
                }
                Write($"The action exceeded {max.TotalMinutes} min and was stopped.");
                return new OperationResult { Kind = info.Kind, Ok = false, Message = $"The action took more than {max.TotalMinutes} minutes and was stopped.", LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
            }
            p.WaitForExit(); // flushes the pending output events
            Write($"PowerShell exit code: {p.ExitCode}");

            bool ok = false;
            string message = $"The action finished without a result (code {p.ExitCode}). Check the log.";
            if (resultLine is not null)
            {
                try
                {
                    using var d = JsonDocument.Parse(resultLine);
                    ok = d.RootElement.GetProperty("ok").GetBoolean();
                    message = d.RootElement.GetProperty("message").GetString() ?? "";
                }
                catch (Exception ex) { message = "Unreadable result: " + ex.Message; }
            }
            return new OperationResult { Kind = info.Kind, Ok = ok, Message = message, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
        }
        finally
        {
            lock (gate) logClosed = true;
        }
    }

    /// <summary>Launches a native C# action (e.g. Session backend) with the same locking, logging, and last-result tracking.</summary>
    public string? TryStartNative(string name, string kind, Func<Action<string>, CancellationToken, Task<(bool Ok, string Message)>> work)
        => TryStartNative(name, kind, work, out _);

    /// <summary>Same as TryStartNative, returning the task for callers that await completion.</summary>
    public string? TryStartNative(string name, string kind, Func<Action<string>, CancellationToken, Task<(bool Ok, string Message)>> work, out Task<OperationResult>? task)
    {
        task = null;
        if (_blocked.TryGetValue(name, out var why) && kind is not (OperationKinds.Stop or OperationKinds.Kill))
            return $"'{name}' doesn't accept actions now: {why}";
        var logDir = LogDir(name);
        Directory.CreateDirectory(logDir);
        var info = new OperationInfo
        {
            Kind = kind,
            StartedUtc = DateTime.UtcNow,
            LogPath = Path.Combine(logDir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{kind}.log"),
        };
        var key = name;
        if (kind == OperationKinds.Rescue)
        {
            key = SideKey(name, kind);
            if (!_running.TryAdd(key, info)) return $"'{name}' already has a rescue action in progress.";
        }
        else if (!_running.TryAdd(key, info))
        {
            var main = _running.TryGetValue(name, out var m) ? m : null;
            if (kind == OperationKinds.Pair && main is not null && PairAlongside.Contains(main.Kind) && _running.TryAdd(SideKey(name, kind), info))
                key = SideKey(name, kind);
            else
                return $"'{name}' already has an action in progress ({Describe(main?.Kind ?? kind)}).";
        }
        if (key == name) _opBackend[name] = Backends.Session;
        var cts = new CancellationTokenSource();
        var tcs = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancel[key] = cts;
        _tasks[key] = tcs.Task;
        task = tcs.Task;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await RunNativeAsync(name, key, info, work, cts, tcs.Task);
                tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return null;
    }

    private async Task<OperationResult> RunNativeAsync(string name, string key, OperationInfo info, Func<Action<string>, CancellationToken, Task<(bool Ok, string Message)>> work, CancellationTokenSource cts, Task selfTask)
    {
        var cancel = cts.Token;
        Log.Info($"Starting '{Describe(info.Kind)}' on '{name}' (log: {info.LogPath}).");
        OperationResult result;
        try
        {
            var gate = new object();
            bool logClosed = false;
            await using var log = new StreamWriter(info.LogPath!, append: false, new UTF8Encoding(true)) { AutoFlush = true };
            void Write(string line) { lock (gate) { if (!logClosed) log.WriteLine($"{DateTime.Now:HH:mm:ss} [INFO] {line}"); } }
            try
            {
                Write($"LumenBox (Session): {Describe(info.Kind)} '{name}' — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeoutCts.CancelAfter(MaxDuration);
                var (ok, msg) = await work(Write, timeoutCts.Token);
                Write($"[{(ok ? "OK" : "FAIL")}] {msg}");
                result = new OperationResult { Kind = info.Kind, Ok = ok, Message = msg, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Write("[FAIL] Action cut off: a shutdown was requested (force shutdown, or the PC is shutting down).");
                result = new OperationResult { Kind = info.Kind, Ok = false, Message = "Cut off to shut it down.", LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
            }
            catch (OperationCanceledException)
            {
                var msg = $"The action took more than {MaxDuration.TotalMinutes:0} minutes and was stopped.";
                Write($"[FAIL] {msg}");
                result = new OperationResult { Kind = info.Kind, Ok = false, Message = msg, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
            }
            catch (Exception ex)
            {
                Write($"[FAIL] Internal service error: {ex.Message}");
                result = new OperationResult { Kind = info.Kind, Ok = false, Message = "Internal service error: " + ex.Message, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
            }
            finally
            {
                lock (gate) logClosed = true;
            }
        }
        catch (Exception ex)
        {
            result = new OperationResult { Kind = info.Kind, Ok = false, Message = "Internal service error: " + ex.Message, LogPath = info.LogPath, FinishedUtc = DateTime.UtcNow };
        }

        var lastFile = Path.Combine(LogDir(name), "last-result.json");
        if (info.Kind == OperationKinds.Delete && result.Ok)
        {
            _last.TryRemove(name, out _);
            _lastBackend.TryRemove(name, out _);
            try { File.Delete(lastFile); } catch { }
        }
        else if (info.Kind == OperationKinds.Rescue || (key != name && _running.ContainsKey(name))) { }
        else
        {
            _last[name] = result;
            _lastBackend[name] = Backends.Session;
            try { File.WriteAllText(lastFile, JsonSerializer.Serialize(result, Protocol.Json)); } catch { }
        }
        if (key == name) _opBackend.TryRemove(new KeyValuePair<string, string>(name, Backends.Session));
        _tasks.TryRemove(new KeyValuePair<string, Task>(key, selfTask));
        _cancel.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
        cts.Dispose();
        _running.TryRemove(new KeyValuePair<string, OperationInfo>(key, info));
        (result.Ok ? (Action<string>)Log.Info : Log.Warn)($"Finished '{Describe(info.Kind)}' on '{name}': {result.Message}");
        return result;
    }

    /// <summary>Waits for the actions in progress (when stopping the service), at most the given time.</summary>
    public Task WaitAllAsync(TimeSpan timeout) => Task.WhenAny(Task.WhenAll(_tasks.Values.ToArray()), Task.Delay(timeout));
}
