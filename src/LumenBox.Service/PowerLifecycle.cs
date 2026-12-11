using LumenBox.Core;
using Microsoft.Win32;

namespace LumenBox.Service;

/// <summary>
/// Shutting down and turning on the PC:
///   - On shutdown (Preshutdown), it cleanly shuts down every running user, all at once. HCS doesn't save the VMs: otherwise they are cut off.
///   - On start, it starts the ones marked "Start with Windows", staggered (30 s and then 20 s between each).
/// </summary>
sealed class PowerLifecycle(Settings settings, Operations ops, AutoStartStore autoStart, SessionEngine sessions)
{
    /// <summary>Maximum time to shut them all down. Install-App sets the service PreshutdownTimeout a bit above it.</summary>
    public static readonly TimeSpan ShutdownBudget = TimeSpan.FromMinutes(6);
    /// <summary>If the service starts later than this after the PC turns on, it is a service restart: nothing is started.</summary>
    private static readonly TimeSpan BootWindow = TimeSpan.FromMinutes(10);

    private int _shuttingDown;
    public bool ShuttingDown => Volatile.Read(ref _shuttingDown) == 1;

    // ───────────────────────── Shutdown ─────────────────────────

    /// <summary>
    /// Shuts down the running users. <paramref name="only"/> = null: all of them (PC shutdown); otherwise, only those (test).
    /// Never throws: returns a summary.
    /// </summary>
    public async Task<string> ShutdownAsync(IReadOnlyCollection<string>? only, string reason)
    {
        var started = DateTime.UtcNow;
        var defs = InstanceStore.LoadAll(settings.StorageRoot)
            .Where(d => d.Error is null && (d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase) || d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase)))
            .Where(d => only is null || only.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var names = defs.Select(d => d.Name).ToList();
        if (only is null) Interlocked.Exchange(ref _shuttingDown, 1);
        ops.Block(names, reason == "test" ? "shutdown test in progress." : "the PC is shutting down.");
        try
        {
            bool NeedsShutdown(InstanceDef d) => d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase)
                ? SessionProbe.GetState(d.WindowsUser).State != VmStates.Off || sessions.HasRuntime(d.Name)
                : HcsProbe.GetState(d.VmId).State != VmStates.Off;
            var targets = defs.Where(d => ops.GetRunning(d.Name) is not null || NeedsShutdown(d)).ToList();
            if (targets.Count == 0)
            {
                Log.Info($"Shutdown ({reason}): no user is on.");
                return "No user was on.";
            }
            Log.Info($"Shutdown ({reason}): shutting down {string.Join(", ", targets.Select(t => t.Name))} at once (max. {ShutdownBudget.TotalMinutes:0} min).");
            using var budget = new CancellationTokenSource(ShutdownBudget);
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            var tasks = targets.Select(d => (d.Name, Task: ShutdownOneAsync(d, budget.Token))).ToList();
            await Task.WhenAny(Task.WhenAll(tasks.Select(t => t.Task)), Task.Delay(ShutdownBudget, delayCts.Token)).ConfigureAwait(false);
            delayCts.Cancel();
            var lines = tasks.Select(t => $"{t.Name}: {(t.Task.IsCompletedSuccessfully ? t.Task.Result : "didn't finish in time")}").ToList();
            var summary = string.Join(" | ", lines);
            Log.Info($"Shutdown ({reason}) finished in {(DateTime.UtcNow - started).TotalSeconds:0} s. {summary}");
            return summary;
        }
        catch (Exception ex)
        {
            Log.Error($"Shutdown ({reason}): unexpected error: {ex}");
            return "Error: " + ex.Message;
        }
        finally
        {
            // On a real shutdown they stay blocked: the service is about to stop.
            if (only is not null) ops.Unblock(names);
        }
    }

    private async Task<string> ShutdownOneAsync(InstanceDef d, CancellationToken budget)
    {
        try
        {
            if (ops.GetRunning(d.Name) is { } op)
            {
                if (op.Kind is OperationKinds.Stop or OperationKinds.Kill)
                {
                    Log.Info($"'{d.Name}' was already shutting down ({Operations.Describe(op.Kind)}): waiting for it to finish.");
                    await ops.WaitAsync(d.Name, ShutdownBudget, budget).ConfigureAwait(false);
                }
                else if (Operations.Interruptible.Contains(op.Kind))
                {
                    Log.Info($"'{d.Name}' was in “{Operations.Describe(op.Kind)}”: cutting it off to shut it down.");
                    await ops.CancelAsync(d.Name, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                else
                {
                    // Create, delete, grow disk, change port or RAM: halfway through they would leave the user broken. It waits.
                    Log.Warn($"'{d.Name}' is in “{Operations.Describe(op.Kind)}”: waiting for it to finish before shutting it down.");
                    if (!await ops.WaitAsync(d.Name, ShutdownBudget - TimeSpan.FromSeconds(60), budget).ConfigureAwait(false))
                        return $"was still in “{Operations.Describe(op.Kind)}”; it was not shut down";
                }
            }
            await ops.CancelAsync(d.Name + "|" + OperationKinds.Pair, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ops.CancelAsync(d.Name + "|" + OperationKinds.Rescue, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            bool isSession = d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);
            bool alreadyOff = isSession
                ? SessionProbe.GetState(d.WindowsUser).State == VmStates.Off && !sessions.HasRuntime(d.Name)
                : HcsProbe.GetState(d.VmId).State == VmStates.Off;
            if (alreadyOff) return "off";
            Task<OperationResult>? task;
            var error = isSession
                ? ops.TryStartNative(d.Name, OperationKinds.Stop, (log, ct) => sessions.StopAsync(d, false, log, ct), out task)
                : ops.TryStart(d.Name, OperationKinds.Stop, null, out task);
            if (error is not null) return "could not be shut down: " + error;
            var r = await task!.WaitAsync(budget).ConfigureAwait(false);
            return r.Message;
        }
        catch (OperationCanceledException) { return "didn't finish in time"; }
        catch (Exception ex) { return "error: " + ex.Message; }
    }

    // ───────────────────────── Startup ─────────────────────────

    /// <summary>
    /// When the service starts: if the PC just turned on, it starts the marked ones.
    /// <paramref name="only"/> != null: test, without checking whether the PC just turned on.
    /// </summary>
    public async Task AutoStartAsync(IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        bool test = only is not null;
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var bootTime = DateTime.Now - uptime;
        if (!test)
        {
            LogFastStartup();
            if (uptime > BootWindow)
            {
                Log.Info($"The PC has been on for {uptime.TotalMinutes:0} min: this is a service restart, nobody is started automatically.");
                return;
            }
            // Only once per power-on, even if the service restarts in those minutes.
            var marker = Path.Combine(settings.StorageRoot, "logs", "autostart-boot.txt");
            try
            {
                if (File.Exists(marker) && DateTime.TryParse(File.ReadAllText(marker).Trim(), out var last) && Math.Abs((last - bootTime).TotalMinutes) < 2)
                {
                    Log.Info("The marked users were already started during this PC power-on.");
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, bootTime.ToString("o"));
            }
            catch (Exception ex) { Log.Warn("I couldn't read or write " + marker + ": " + ex.Message); }
        }

        var wanted = autoStart.Load().Where(n => only is null || only.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wanted.Count == 0)
        {
            Log.Info(test ? "Start test: none of those users is marked to start with Windows." : "PC power-on: no user is marked to start with Windows.");
            return;
        }
        Log.Info($"{(test ? "Start test" : $"PC power-on ({uptime.TotalSeconds:0} s ago)")}: will start {string.Join(", ", wanted)} (30 s wait and 20 s between each).");
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

        var pending = new List<Task>();
        for (int i = 0; i < wanted.Count; i++)
        {
            if (ct.IsCancellationRequested || ShuttingDown) return;
            if (i > 0) { try { await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; } }
            pending.Add(StartOneAsync(wanted[i], ct));
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private async Task StartOneAsync(string name, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var d = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (d is null) { Log.Warn($"Start with Windows: '{name}' no longer exists; removing it from the list."); autoStart.Set(name, false); return; }
            if (d.Error is not null) { Log.Warn($"Start with Windows: '{name}' can't be read: {d.Error}"); return; }
            bool isSession = d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);
            string StateNow() => isSession ? SessionProbe.GetState(d.WindowsUser).State : HcsProbe.GetState(d.VmId).State;
            if (StateNow() == VmStates.Running) { Log.Info($"Start with Windows: '{name}' was already on."); return; }
            Task<OperationResult>? task;
            var error = isSession
                ? ops.TryStartNative(name, OperationKinds.Start, (log, c) => sessions.StartAsync(d, log, c), out task)
                : ops.TryStart(name, OperationKinds.Start, null, out task);
            if (error is not null) { Log.Warn($"Start with Windows: couldn't start '{name}': {error}"); return; }
            var r = await task!.ConfigureAwait(false);
            if (r.Ok || ct.IsCancellationRequested || ShuttingDown) return;
            if (StateNow() == VmStates.Running) return;   // running even if it never got to "ready": not repeated
            if (attempt == 1)
            {
                Log.Warn($"Start with Windows: '{name}' didn't start ({r.Message}). Retrying in 60 s.");
                try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>With Fast Startup on, "Shut down" hibernates session 0 and the service might not get the Preshutdown.</summary>
    private static void LogFastStartup()
    {
        try
        {
            var v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", null);
            if (v is int i && i != 0) Log.Warn($"Windows Fast Startup is on (HiberbootEnabled={i}): when the PC shuts down, the notice to shut the users down cleanly may not arrive.");
            else Log.Info($"Windows Fast Startup: off (HiberbootEnabled={v ?? "no value"}).");
        }
        catch (Exception ex) { Log.Warn("I couldn't read HiberbootEnabled: " + ex.Message); }
    }
}
