using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumenBox.Core;
using Microsoft.Win32;

namespace LumenBox.Service;

/// <summary>
/// Manages concurrent Windows user sessions on the host PC (Backend = "Session", DuoStream-style).
/// Each instance runs inside its own local Windows user session created via headless RDP loopback
/// hosted by asInvoker LumenBox.exe, with its own isolated Sunshine process bound to its SessionId
/// and its own Moonlight port block.
/// </summary>
sealed class SessionEngine(Settings settings)
{
    private readonly ConcurrentDictionary<string, RuntimeState> _runtime = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RdpPipeConnection> _rdpPipes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _extractGate = new(1, 1);
    private (DateTime At, List<DxgiAdapterInfo> Adapters) _gpuCache;
    private readonly object _gpuCacheLock = new();

    private sealed record DxgiAdapterInfo(string DisplayName, string Description, uint VendorId, uint DeviceId, uint SubSysId, long AdapterLuid);

    private sealed class RdpPipeConnection(NamedPipeServerStream pipe)
    {
        public NamedPipeServerStream Pipe { get; } = pipe;
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public TaskCompletionSource<(bool Ok, string Detail)>? PendingResize;
        public volatile int CurrentWidth;
        public volatile int CurrentHeight;
        public volatile int CurrentScale;

        public void UpdateDisplay(string spec)
        {
            // Format: WxH@Scale (or legacy WxH)
            var at = spec.IndexOf('@');
            var dimPart = at >= 0 ? spec[..at] : spec;
            var x = dimPart.IndexOf('x');
            if (x > 0 && int.TryParse(dimPart[..x], out int w) && int.TryParse(dimPart[(x + 1)..], out int h))
            {
                CurrentWidth = w;
                CurrentHeight = h;
            }
            if (at >= 0 && int.TryParse(spec[(at + 1)..], out int sc) && sc is >= 100 and <= 500)
                CurrentScale = sc;
        }

        public void CompleteResize(bool ok, string detail)
        {
            if (ok) UpdateDisplay(detail);
            Interlocked.Exchange(ref PendingResize, null)?.TrySetResult((ok, detail));
        }

        public void DisposeSafe()
        {
            CompleteResize(false, "RDP control pipe closed.");
            try { Pipe.Dispose(); } catch { }
            try { WriteLock.Dispose(); } catch { }
        }
    }

    public static int DefaultScaleForResolution(int width, int height)
    {
        if (width >= 3840 || height >= 2160) return 150;
        if (width >= 2560 || height >= 1440) return 125;
        return 100;
    }

    public bool HasRuntime(string name) => LoadRuntime(name) is not null || _rdpPipes.ContainsKey(name);

    /// <summary>
    /// Returns true if this Session user has an active runtime marker (expected running) but lost either
    /// its active WTS session or its in-session Sunshine process.
    /// </summary>
    public bool NeedsRecovery(InstanceDef def)
    {
        var rt = LoadRuntime(def.Name);
        if (rt is null || string.IsNullOrWhiteSpace(def.WindowsUser)) return false;
        int? activeSid = FindActiveSessionId(def.WindowsUser);
        if (activeSid is not int sid || sid <= 0) return true;
        if (rt.SunshinePid is int sunPid && IsProcessAliveInSession(sunPid, "sunshine", sid)) return false;
        foreach (var p in Process.GetProcessesByName("sunshine"))
        {
            try { if (p.SessionId == sid) return false; }
            catch { }
            finally { p.Dispose(); }
        }
        return true;
    }

    private static bool IsProcessAliveInSession(int pid, string expectedName, int sessionId)
    {
        if (pid <= 4) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.SessionId == sessionId && p.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private sealed class RuntimeState
    {
        public int? RdpPid { get; set; }
        public long? RdpStartTicksUtc { get; set; }
        public int? SunshinePid { get; set; }
        public int? SessionId { get; set; }
    }

    private sealed class RdpLaunchHandle(
        int pid,
        Process? process,
        Task readerTask,
        Func<string?> getLastError,
        Func<bool> isLoginComplete,
        Action detachOperationLog)
    {
        public int Pid { get; } = pid;
        public Process? Process { get; } = process;
        public Task ReaderTask { get; } = readerTask;
        public string? LastError => getLastError();
        public bool LoginComplete => isLoginComplete();
        public void DetachOperationLog() => detachOperationLog();

        public bool HasExited
        {
            get
            {
                if (Process is null) return true;
                try { return Process.HasExited; }
                catch { return true; }
            }
        }
    }

    private string InstanceDir(string name) => Path.Combine(settings.StorageRoot, "instances", name);
    private string SunshineRuntimeDir => Path.Combine(settings.StorageRoot, "session-sunshine");
    private string RuntimeFile(string name) => Path.Combine(InstanceDir(name), "runtime.json");

    /// <summary>Fast preflight check for concurrent Windows user sessions (TermService, LumenTermWrap/TermWrap/RDPWrap, Sunshine MSI).</summary>
    public SessionCapabilities GetCapabilities()
    {
        bool termRunning = false;
        try
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm != IntPtr.Zero)
            {
                try
                {
                    IntPtr svc = OpenServiceW(scm, "TermService", SERVICE_QUERY_STATUS);
                    if (svc != IntPtr.Zero)
                    {
                        try { termRunning = QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING; }
                        finally { CloseServiceHandle(svc); }
                    }
                }
                finally { CloseServiceHandle(scm); }
            }
        }
        catch { }

        bool concurrentRdp = TermSrvPatcher.IsConcurrentRdpReady();

        bool msiReady = FindSunshineMsi(out _) is not null ||
            (Directory.Exists(SunshineRuntimeDir) && Directory.EnumerateFiles(SunshineRuntimeDir, "sunshine.exe", SearchOption.AllDirectories).Any());

        return new SessionCapabilities
        {
            TermServiceRunning = termRunning,
            ConcurrentRdpReady = concurrentRdp,
            SunshineMsiReady = msiReady,
        };
    }

    // ───────────────────────── Creation ─────────────────────────

    public async Task<(bool Ok, string Message)> CreateAsync(
        string name, string? existingWindowsUser, string? existingWindowsPassword, Action<string> log, CancellationToken ct, int? reservedPort = null, string? renderAdapter = null)
    {
        var adapter = string.IsNullOrWhiteSpace(renderAdapter) ? null : renderAdapter.Trim();
        var dir = InstanceDir(name);
        if (Directory.Exists(dir)) return (false, $"A user called '{name}' already exists.");

        var targetWindowsUser = string.IsNullOrWhiteSpace(existingWindowsUser) ? name : existingWindowsUser.Trim();
        var preCheck = InstanceStore.LoadAll(settings.StorageRoot);
        if (preCheck.FirstOrDefault(d => d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.WindowsUser, targetWindowsUser, StringComparison.OrdinalIgnoreCase)) is { } dupPre)
            return (false, $"Windows user '{targetWindowsUser}' is already linked to session user '{dupPre.Name}'.");

        if (!string.IsNullOrWhiteSpace(existingWindowsUser) && string.IsNullOrEmpty(existingWindowsPassword))
            return (false, "Enter the password for the existing Windows account.");

        string sunshineExe;
        try
        {
            sunshineExe = await EnsureSunshineExtractedAsync(log, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "Could not prepare Sunshine for host sessions: " + ex.Message);
        }

        string windowsUser;
        string windowsPassword;
        bool managedUser;

        if (string.IsNullOrWhiteSpace(existingWindowsUser))
        {
            windowsUser = name;
            windowsPassword = GeneratePassword(20);
            managedUser = true;
            log($"Creating local Windows account '{windowsUser}'...");
            var (uOk, uErr) = CreateLocalUser(windowsUser, windowsPassword, log);
            if (!uOk) return (false, uErr!);
        }
        else
        {
            windowsUser = targetWindowsUser;
            windowsPassword = existingWindowsPassword!;
            managedUser = false;
            log($"Verifying existing local Windows account '{windowsUser}'...");
            if (!ValidateLocalCredentials(windowsUser, windowsPassword, out _))
                return (false, $"The password for Windows user '{windowsUser}' is not valid.");
            EnsureRemoteDesktopUser(windowsUser, log);
        }

        bool createdDir = false;
        bool createdFirewall = false;
        try
        {
            string sunUser = "lumenbox";
            string sunPass = GeneratePassword(20);
            int port;
            string loopbackIp;
            var sunDir = Path.Combine(dir, "sunshine");
            var credsDir = Path.Combine(sunDir, "credentials");

            // Coordinate port/loopback allocation with PowerShell New-LumenBox via the shared Global\LumenBoxAllocate mutex.
            using (var allocMutex = new Mutex(false, @"Global\LumenBoxAllocate"))
            {
                bool acquired = false;
                try
                {
                    try { acquired = allocMutex.WaitOne(TimeSpan.FromSeconds(30)); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) throw new TimeoutException("Timed out waiting for resource allocation lock.");

                    if (Directory.Exists(dir))
                        throw new InvalidOperationException($"A user called '{name}' already exists.");

                    var all = InstanceStore.LoadAll(settings.StorageRoot);
                    if (all.FirstOrDefault(d => d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(d.WindowsUser, windowsUser, StringComparison.OrdinalIgnoreCase)) is { } dup)
                        throw new InvalidOperationException($"Windows user '{windowsUser}' is already linked to session user '{dup.Name}'.");

                    port = AllocatePort(all, reservedPort);
                    if (port < 0) throw new InvalidOperationException("No free Moonlight ports left below 49100.");
                    loopbackIp = AllocateLoopbackIp(all);

                    Directory.CreateDirectory(dir);
                    createdDir = true;
                    EnsureAdminOnlyDirectory(sunDir);
                    EnsureAdminOnlyDirectory(credsDir);
                    Directory.CreateDirectory(Path.Combine(settings.StorageRoot, "logs", name));

                    var instanceFile = Path.Combine(dir, "instance.json");
                    var json = new JsonObject
                    {
                        ["Name"] = name,
                        ["Backend"] = Backends.Session,
                        ["Ip"] = "127.0.0.1",
                        ["LoopbackIp"] = loopbackIp,
                        ["Port"] = port,
                        ["WindowsUser"] = windowsUser,
                        ["ManagedWindowsUser"] = managedUser,
                        ["UserPassword"] = Dpapi.Protect(windowsPassword),
                        ["SunshineUser"] = sunUser,
                        ["SunshinePassword"] = Dpapi.Protect(sunPass),
                        ["CreatedUtc"] = DateTime.UtcNow.ToString("o"),
                    };
                    if (adapter is not null) json["RenderAdapter"] = adapter;
                    WriteAdminOnlyFile(instanceFile, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
                finally
                {
                    if (acquired) try { allocMutex.ReleaseMutex(); } catch { }
                }
            }

            var confPath = Path.Combine(sunDir, "sunshine.conf");
            var appsPath = Path.Combine(sunDir, "apps.json");
            WriteSunshineConfig(name, port, sunDir, confPath, appsPath, adapter);
            WriteDefaultApps(appsPath);

            log($"Initializing isolated Sunshine credentials (port {port})...");
            var statePath = Path.Combine(sunDir, "sunshine_state.json");
            var (cOk, cErr) = await RunProcessAsync(sunshineExe, [confPath, "--creds", sunUser, sunPass], Path.GetDirectoryName(sunshineExe)!, ct);
            if (!cOk)
            {
                var safeErr = string.IsNullOrEmpty(sunPass) ? cErr : cErr.Replace(sunPass, "***");
                if (!File.Exists(statePath))
                    throw new InvalidOperationException($"Could not initialize Sunshine credentials: {safeErr}");
                log($"Warning: Sunshine --creds returned: {safeErr}");
            }

            SetFirewallRules(name, port, log);
            createdFirewall = true;
            log($"Session user '{name}' created (Windows account: {windowsUser}, Moonlight port: {port}).");

            var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
            if (def is null) return (false, "instance.json could not be read after creation.");

            var (sOk, sMsg) = await StartAsync(def, log, ct);
            return sOk
                ? (true, $"Created and started (port {port}).")
                : (true, $"Created (port {port}), but starting it reported: {sMsg}");
        }
        catch (Exception ex)
        {
            if (createdFirewall) RemoveFirewallRules(name);
            if (createdDir) try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            if (managedUser) TryDeleteLocalUser(windowsUser, log);
            if (ct.IsCancellationRequested) throw;
            return (false, ex.Message);
        }
    }

    // ───────────────────────── Start / Stop / Restart ─────────────────────────

    public async Task<(bool Ok, string Message)> StartAsync(InstanceDef def, Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(def.WindowsUser) || def.Port is not int port)
            return (false, "Missing WindowsUser or Port in instance.json.");

        var password = InstanceStore.ReadUserPassword(settings.StorageRoot, def.Name);
        if (password is null)
            return (false, "Cannot read the Windows account password for this user.");

        string sunshineExe;
        try { sunshineExe = await EnsureSunshineExtractedAsync(log, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "Sunshine is not available: " + ex.Message);
        }

        EnsureHostRdpConfigured(log);
        EnsureTermServiceRunning(log);
        // Ensure local group membership by well-known SID (repairs accounts created before localized SID lookup).
        if (def.ManagedWindowsUser)
        {
            EnsureLocalGroupMembership(def.WindowsUser, WellKnownSidType.BuiltinUsersSid, "Users", log);
            EnsureLocalGroupMembership(def.WindowsUser, WellKnownSidType.BuiltinAdministratorsSid, "Administrators", log);
        }
        EnsureRemoteDesktopUser(def.WindowsUser, log);
        EnsureFirewallRules(def.Name, port, log);

        var prev = LoadRuntime(def.Name);
        int sessionId = 0;
        int? rdpPid = null;
        long? rdpStartTicksUtc = null;
        int? sunPid = null;
        RdpLaunchHandle? rdpHandle = null;
        bool launchedNewRdp = false;

        try
        {
            int? existingActiveSid = FindActiveSessionId(def.WindowsUser);
            if (existingActiveSid is int activeSid && activeSid > 0)
            {
                sessionId = activeSid;
                rdpPid = prev?.RdpPid;
                rdpStartTicksUtc = prev?.RdpStartTicksUtc;
                log($"Windows session {sessionId} for '{def.WindowsUser}' is already active.");
            }
            else
            {
                // Ensure any previous RDP loopback helper (e.g. from before a service restart) is closed first.
                await CleanupRdpHelperAsync(def.Name, prev?.RdpPid, prev?.RdpStartTicksUtc, log, gracefulMs: 500);

                // Prefer LumenRds custom RDS protocol listener when available; fall back to RDP loopback on any failure.
                if (EnsureLumenRdsRegistered(log) && IsLumenRdsListening())
                {
                    int? ldsSid = await TryStartSessionViaLumenRdsAsync(
                        def.WindowsUser, password, def.SessionWidth, def.SessionHeight, log, ct);
                    if (ldsSid is int newLdsSid && newLdsSid > 0)
                    {
                        sessionId = newLdsSid;
                        launchedNewRdp = true;
                        log($"Windows session {sessionId} is active via LumenRds.");
                        SaveRuntime(def.Name, new RuntimeState { RdpPid = null, RdpStartTicksUtc = null, SunshinePid = prev?.SunshinePid, SessionId = sessionId });

                        log($"Waiting for desktop shell initialization inside session {sessionId}...");
                        bool ldsShellReady = await WaitForSessionDesktopAsync(sessionId, null, TimeSpan.FromSeconds(20), ct);
                        log(ldsShellReady
                            ? $"Desktop shell is ready inside session {sessionId}."
                            : $"Desktop shell not detected within 20 s inside session {sessionId}; proceeding with Sunshine startup.");

                        await WaitForSessionDisplayReadyAsync(sessionId, null, TimeSpan.FromSeconds(5), ct);
                    }
                }

                if (sessionId <= 0)
                {
                    var loopback = def.LoopbackIp ?? "127.0.0.10";
                    log($"Starting headless RDP loopback session for '{def.WindowsUser}' on {loopback}...");
                    rdpHandle = await StartRdpLoopbackAsync(def.Name, loopback, def.WindowsUser, password,
                        def.SessionWidth, def.SessionHeight, def.SessionScale, log, ct);
                    if (rdpHandle is null)
                        return (false, "Could not launch the headless RDP loopback helper.");

                    launchedNewRdp = true;
                    rdpPid = rdpHandle.Pid;
                    rdpStartTicksUtc = TryGetProcessStartTicksUtc(rdpHandle.Process);
                    // Persist RdpPid immediately so Stop/Kill can always clean it up if cancelled mid-start.
                    SaveRuntime(def.Name, new RuntimeState { RdpPid = rdpPid, RdpStartTicksUtc = rdpStartTicksUtc, SunshinePid = prev?.SunshinePid, SessionId = prev?.SessionId });

                    sessionId = 0;
                    var deadline = DateTime.UtcNow.AddSeconds(60);
                    while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(500, ct);
                        if (FindActiveSessionId(def.WindowsUser) is int sid && sid > 0)
                        {
                            sessionId = sid;
                            break;
                        }
                        if (rdpHandle.HasExited)
                        {
                            await Task.WhenAny(rdpHandle.ReaderTask, Task.Delay(1000, ct));
                            var reason = rdpHandle.LastError;
                            await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                            if (SessionProbe.GetState(def.WindowsUser).SessionId is int partialSid && partialSid > 0)
                                TryLogoffSessionSafe(partialSid, def.WindowsUser, log);
                            ClearRuntime(def.Name);
                            var detail = string.IsNullOrWhiteSpace(reason)
                                ? "Make sure concurrent RDP sessions (TermWrap/RDPWrap) are enabled on this PC."
                                : reason;
                            return (false, $"The RDP loopback client disconnected before the Windows session became active: {detail}{NoteSingleSessionLimit(reason, log)}");
                        }
                    }

                    ct.ThrowIfCancellationRequested();

                    if (sessionId <= 0)
                    {
                        var reason = rdpHandle.LastError;
                        await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                        if (SessionProbe.GetState(def.WindowsUser).SessionId is int partialSid && partialSid > 0)
                            TryLogoffSessionSafe(partialSid, def.WindowsUser, log);
                        ClearRuntime(def.Name);
                        var extra = string.IsNullOrWhiteSpace(reason)
                            ? "On Windows 11 Pro/Home, concurrent sessions require multi-session RDP (TermWrap)."
                            : $"Last RDP status: {reason}";
                        return (false, $"Timed out after 60 s waiting for Windows to open an active session for '{def.WindowsUser}'. {extra}{NoteSingleSessionLimit(null, log)}");
                    }

                    log($"Windows session {sessionId} is active.");
                    TermSrvPatcher.ClearExternalWrapperFailed();
                    SaveRuntime(def.Name, new RuntimeState { RdpPid = rdpPid, RdpStartTicksUtc = rdpStartTicksUtc, SunshinePid = prev?.SunshinePid, SessionId = sessionId });

                    // Wait for Windows shell initialization (especially important on first logon while profsvc creates the profile).
                    log($"Waiting for desktop shell initialization inside session {sessionId}...");
                    bool shellReady = await WaitForSessionDesktopAsync(sessionId, rdpHandle, TimeSpan.FromSeconds(20), ct);
                    if (rdpHandle.HasExited)
                    {
                        await Task.WhenAny(rdpHandle.ReaderTask, Task.Delay(1000, ct));
                        var reason = rdpHandle.LastError;
                        await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                        TryLogoffSessionSafe(sessionId, def.WindowsUser, log);
                        ClearRuntime(def.Name);
                        var detail = string.IsNullOrWhiteSpace(reason) ? "RDP helper exited unexpectedly." : reason;
                        return (false, $"The RDP loopback client disconnected while initializing session {sessionId}: {detail}");
                    }
                    log(shellReady
                        ? $"Desktop shell is ready inside session {sessionId}."
                        : $"Desktop shell not detected within 20 s inside session {sessionId}; proceeding with Sunshine startup.");

                    // Wait for dwm.exe and WDDM display readiness (up to 5 s).
                    await WaitForSessionDisplayReadyAsync(sessionId, rdpHandle, TimeSpan.FromSeconds(5), ct);
                }
            }

            // For LumenBox-managed accounts, hide Shut down / Restart from Windows Start menu (keep Disconnect & Sign out).
            if (def.ManagedWindowsUser)
                EnsureManagedUserNoShutdownPolicy(def.WindowsUser, log);

            // Apply per-user DirectX preferred GPU when a specific Render Adapter is configured (or clear if Automatic).
            ApplyUserRenderAdapterPolicy(def.WindowsUser, def.RenderAdapter, log);

            // Clear legacy Windows 8 custom scaling (Win8DpiScaling=1) so native RDP Per-Monitor V2 DPI scaling applies cleanly.
            EnsureNativeDpiScaling(def.WindowsUser, log);

            // Stop any stale Sunshine process from a previous run of this instance.
            if (prev?.SunshinePid is int oldSun) TryKillPid(oldSun, log, "sunshine");
            KillSessionSunshineProcesses(sessionId, log);

            var sunDir = Path.Combine(InstanceDir(def.Name), "sunshine");
            EnsureAdminOnlyDirectory(sunDir);
            EnsureAdminOnlyDirectory(Path.Combine(sunDir, "credentials"));
            var confPath = Path.Combine(sunDir, "sunshine.conf");
            var appsPath = Path.Combine(sunDir, "apps.json");
            if (!File.Exists(confPath))
            {
                WriteSunshineConfig(def.Name, port, sunDir, confPath, appsPath, def.RenderAdapter);
                WriteDefaultApps(appsPath);
            }
            else
            {
                EnsureSunshineConfigDefaults(confPath, def.Name, def.RenderAdapter);
            }

            // Isolate Steam per Session user so multiple Steam accounts can run and play concurrently.
            SteamIsolation.EnsureIsolated(def.Name, def.WindowsUser, settings.StorageRoot, log);

            log($"Launching isolated Sunshine inside session {sessionId} on port {port}...");
            try
            {
                sunPid = LaunchInSessionAsSystem(sessionId, sunshineExe, $"\"{confPath}\"", Path.GetDirectoryName(sunshineExe)!);
            }
            catch (Exception ex)
            {
                if (launchedNewRdp)
                {
                    await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                    TryLogoffSessionSafe(sessionId, def.WindowsUser, log);
                    ClearRuntime(def.Name);
                }
                return (false, "Could not start Sunshine in the user session: " + ex.Message);
            }

            SaveRuntime(def.Name, new RuntimeState { RdpPid = rdpPid ?? prev?.RdpPid, RdpStartTicksUtc = rdpStartTicksUtc ?? prev?.RdpStartTicksUtc, SunshinePid = sunPid, SessionId = sessionId });

            var sunLogPath = Path.Combine(settings.StorageRoot, "logs", def.Name, "sunshine.log");
            var sunDeadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < sunDeadline && !ct.IsCancellationRequested)
            {
                if (await NetProbe.TcpOpenAsync("127.0.0.1", port, 600))
                {
                    log($"Sunshine is listening on port {port} (PID {sunPid.Value}).");
                    return (true, $"On and ready (session {sessionId}, port {port}).");
                }
                if (!IsProcessRunning(sunPid.Value, "sunshine"))
                {
                    var tail = ReadLogTail(sunLogPath, 6);
                    if (!string.IsNullOrWhiteSpace(tail))
                        log($"Last lines of sunshine.log:\n{tail}");
                    if (launchedNewRdp)
                    {
                        await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                        TryLogoffSessionSafe(sessionId, def.WindowsUser, log);
                        ClearRuntime(def.Name);
                    }
                    else
                    {
                        SaveRuntime(def.Name, new RuntimeState { RdpPid = rdpPid ?? prev?.RdpPid, RdpStartTicksUtc = rdpStartTicksUtc ?? prev?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
                    }
                    return (false, $"Sunshine (PID {sunPid.Value}) exited before listening on port {port} (check logs\\{def.Name}\\sunshine.log).");
                }
                await Task.Delay(500, ct);
            }

            ct.ThrowIfCancellationRequested();

            var timeoutTail = ReadLogTail(sunLogPath, 6);
            if (!string.IsNullOrWhiteSpace(timeoutTail))
                log($"Last lines of sunshine.log:\n{timeoutTail}");
            TryKillPid(sunPid, log, "sunshine");
            if (launchedNewRdp)
            {
                await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                TryLogoffSessionSafe(sessionId, def.WindowsUser, log);
                ClearRuntime(def.Name);
            }
            else
            {
                SaveRuntime(def.Name, new RuntimeState { RdpPid = rdpPid ?? prev?.RdpPid, RdpStartTicksUtc = rdpStartTicksUtc ?? prev?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
            }
            return (false, $"Session {sessionId} started, but Sunshine did not respond on port {port} within 60 s (check logs\\{def.Name}\\sunshine.log).");
        }
        catch (OperationCanceledException)
        {
            if (sunPid is int cancelSunPid)
                TryKillPid(cancelSunPid, log, "sunshine");
            if (launchedNewRdp)
            {
                await CleanupRdpHelperAsync(def.Name, rdpPid, rdpStartTicksUtc, log);
                int? cancelSid = sessionId > 0 ? sessionId : SessionProbe.GetState(def.WindowsUser).SessionId;
                if (cancelSid is int sidToLogoff && sidToLogoff > 0)
                    TryLogoffSessionSafe(sidToLogoff, def.WindowsUser, log);
                ClearRuntime(def.Name);
            }
            throw;
        }
        finally
        {
            rdpHandle?.DetachOperationLog();
            rdpHandle?.Process?.Dispose();
        }
    }

    public async Task<(bool Ok, string Message)> StopAsync(InstanceDef def, bool force, Action<string> log, CancellationToken ct)
    {
        var rt = LoadRuntime(def.Name);
        var st = SessionProbe.GetState(def.WindowsUser);
        int? verifiedRtSid = rt?.SessionId is int rtSid && rtSid > 0
            && string.Equals(GetSessionUserName(rtSid), def.WindowsUser, StringComparison.OrdinalIgnoreCase)
            ? rtSid
            : null;
        int? sid = st.SessionId ?? verifiedRtSid;

        if (rt?.SunshinePid is int sunPid)
        {
            log($"Stopping Sunshine (PID {sunPid})...");
            TryKillPid(sunPid, log, "sunshine");
        }
        if (sid is int sunSid && sunSid > 0)
            KillSessionSunshineProcesses(sunSid, log);

        await CleanupRdpHelperAsync(def.Name, rt?.RdpPid, rt?.RdpStartTicksUtc, log, gracefulMs: force ? 400 : 1500);
        if (rt?.RdpPid is null && sid is int ldsSid && ldsSid > 0)
            await TryDisconnectLumenRdsAsync(ldsSid, log, ct);

        // Re-query session ID after disconnecting RDP loopback.
        var latest = SessionProbe.GetState(def.WindowsUser);
        int? logoffSid = latest.SessionId ?? sid;
        if (logoffSid is int targetSid && targetSid > 0)
        {
            uint consoleSid = WTSGetActiveConsoleSessionId();
            if (consoleSid != 0xFFFFFFFF && (uint)targetSid == consoleSid)
            {
                log($"Warning: Refusing to log off session {targetSid} because it is the active console session.");
            }
            else
            {
                // Clear legacy Windows custom scaling while the user's hive is still loaded so the next sign-in uses native RDP DPI cleanly.
                if (!string.IsNullOrWhiteSpace(def.WindowsUser))
                    EnsureNativeDpiScaling(def.WindowsUser, log);
                log($"Logging off Windows session {targetSid} ({def.WindowsUser})...");
                if (!WTSLogoffSession(IntPtr.Zero, targetSid, false))
                {
                    int err = Marshal.GetLastWin32Error();
                    // 7022 = ERROR_CTX_WINSTATION_NOT_FOUND (already logged off)
                    if (err != 7022 && err != 2)
                        log($"Warning: WTSLogoffSession({targetSid}) returned Win32 error {err}.");
                }
                else
                {
                    var waitDeadline = DateTime.UtcNow.AddSeconds(force ? 2 : 5);
                    while (DateTime.UtcNow < waitDeadline && !ct.IsCancellationRequested)
                    {
                        if (SessionProbe.GetState(def.WindowsUser).State == VmStates.Off) break;
                        try { await Task.Delay(300, ct); } catch (OperationCanceledException) { break; }
                    }
                }
            }
        }

        ClearRuntime(def.Name);
        return (true, force ? "Forced session stop completed." : "Session logged off cleanly.");
    }

    public async Task<(bool Ok, string Message)> RestartAsync(InstanceDef def, Action<string> log, CancellationToken ct)
    {
        await StopAsync(def, false, log, ct);
        await Task.Delay(1500, ct);
        return await StartAsync(def, log, ct);
    }

    /// <summary>Restarts isolated Sunshine inside an already-running session (disconnects Moonlight without closing games or logging off).</summary>
    public async Task<(bool Ok, string Message)> RestartSunshineAsync(InstanceDef def, Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(def.WindowsUser) || def.Port is not int port)
            return (false, "Missing WindowsUser or Port in instance.json.");

        var st = SessionProbe.GetState(def.WindowsUser);
        if (st.State != VmStates.Running || st.SessionId is not int sessionId || sessionId <= 0)
            return (false, $"'{def.Name}' is off.");

        string sunshineExe;
        try { sunshineExe = await EnsureSunshineExtractedAsync(log, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "Sunshine is not available: " + ex.Message);
        }

        var rt = LoadRuntime(def.Name);
        if (rt?.SunshinePid is int oldSun)
            TryKillPid(oldSun, log, entireProcessTree: false, "sunshine");
        KillSessionSunshineProcesses(sessionId, log, entireProcessTree: false);

        await Task.Delay(500, ct);

        var sunDir = Path.Combine(InstanceDir(def.Name), "sunshine");
        EnsureAdminOnlyDirectory(sunDir);
        EnsureAdminOnlyDirectory(Path.Combine(sunDir, "credentials"));
        var confPath = Path.Combine(sunDir, "sunshine.conf");
        var appsPath = Path.Combine(sunDir, "apps.json");
        if (!File.Exists(confPath))
        {
            WriteSunshineConfig(def.Name, port, sunDir, confPath, appsPath, def.RenderAdapter);
            WriteDefaultApps(appsPath);
        }
        else
        {
            EnsureSunshineConfigDefaults(confPath, def.Name, def.RenderAdapter);
        }

        int sunPid;
        try
        {
            log($"Restarting Sunshine inside session {sessionId} on port {port}...");
            sunPid = LaunchInSessionAsSystem(sessionId, sunshineExe, $"\"{confPath}\"", Path.GetDirectoryName(sunshineExe)!);
        }
        catch (Exception ex)
        {
            SaveRuntime(def.Name, new RuntimeState { RdpPid = rt?.RdpPid, RdpStartTicksUtc = rt?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
            return (false, "Could not restart Sunshine: " + ex.Message);
        }

        SaveRuntime(def.Name, new RuntimeState { RdpPid = rt?.RdpPid, RdpStartTicksUtc = rt?.RdpStartTicksUtc, SunshinePid = sunPid, SessionId = sessionId });

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (await NetProbe.TcpOpenAsync("127.0.0.1", port, 600))
                {
                    log($"Sunshine restarted and listening on port {port} (PID {sunPid}).");
                    return (true, "Sunshine restarted.");
                }
                if (!IsProcessRunning(sunPid, "sunshine"))
                {
                    SaveRuntime(def.Name, new RuntimeState { RdpPid = rt?.RdpPid, RdpStartTicksUtc = rt?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
                    return (false, $"Sunshine exited before listening on port {port} (check logs\\{def.Name}\\sunshine.log).");
                }
                await Task.Delay(500, ct);
            }
            ct.ThrowIfCancellationRequested();
            TryKillPid(sunPid, log, entireProcessTree: false, "sunshine");
            SaveRuntime(def.Name, new RuntimeState { RdpPid = rt?.RdpPid, RdpStartTicksUtc = rt?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
            return (false, $"Sunshine did not respond on port {port} within 60 s.");
        }
        catch (OperationCanceledException)
        {
            TryKillPid(sunPid, log, entireProcessTree: false, "sunshine");
            SaveRuntime(def.Name, new RuntimeState { RdpPid = rt?.RdpPid, RdpStartTicksUtc = rt?.RdpStartTicksUtc, SunshinePid = null, SessionId = sessionId });
            throw;
        }
    }

    public async Task<(bool Ok, string Message)> DeleteAsync(InstanceDef def, Action<string> log, CancellationToken ct)
    {
        await StopAsync(def, true, log, ct);
        RemoveFirewallRules(def.Name);

        // Wait briefly for Windows to finish tearing down the logged-off session so handles are released.
        if (!string.IsNullOrWhiteSpace(def.WindowsUser))
        {
            var waitUntil = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < waitUntil && !ct.IsCancellationRequested)
            {
                if (SessionProbe.GetState(def.WindowsUser).State == VmStates.Off) break;
                await Task.Delay(300, ct);
            }
        }

        if (def.ManagedWindowsUser && !string.IsNullOrWhiteSpace(def.WindowsUser))
        {
            string? userSid = TryResolveLocalUserSid(def.WindowsUser);
            bool sessionStillOn = SessionProbe.GetState(def.WindowsUser).State != VmStates.Off;
            log($"Deleting managed local Windows account '{def.WindowsUser}'...");
            TryDeleteLocalUser(def.WindowsUser, log);
            if (!sessionStillOn && userSid is not null && IsSafeManagedProfileSid(userSid))
            {
                if (!DeleteProfileW(userSid, null, null))
                {
                    int err = Marshal.GetLastWin32Error();
                    // 2 = ERROR_FILE_NOT_FOUND (profile was never created)
                    if (err != 2)
                        log($"Warning: could not remove Windows profile for '{def.WindowsUser}' (Win32 error {err}).");
                }
            }
        }

        var dir = InstanceDir(def.Name);
        if (Directory.Exists(dir))
        {
            SteamIsolation.CleanupJunctions(dir);
            Exception? lastEx = null;
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    Directory.Delete(dir, true);
                    lastEx = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (attempt < 5) await Task.Delay(500, ct);
                }
            }
            if (lastEx is not null)
                return (false, "Session stopped, but its folder could not be deleted: " + lastEx.Message);
        }
        SteamIsolation.RemoveIfeoProxyIfNoSessions(settings.StorageRoot);
        return (true, $"Deleted '{def.Name}'.");
    }

    /// <summary>
    /// Resizes a running Session user's RDP desktop and/or native DPI scale live over the active control pipe
    /// via MS-RDPEDISP (UpdateSessionDisplaySettings), without disconnecting the Windows session.
    /// </summary>
    public async Task<(bool Ok, string Message)> ResizeLiveAsync(string name, int width, int height, CancellationToken ct, int? scaleOverride = null)
    {
        int w = Math.Clamp(width & ~1, 800, 7680);
        int h = Math.Clamp(height & ~1, 600, 4320);

        if (!_rdpPipes.TryGetValue(name, out var conn) || !conn.Pipe.IsConnected)
            return (false, $"No active RDP control connection for '{name}'.");

        int? configuredScale = scaleOverride;
        if (configuredScale is null)
        {
            var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
            configuredScale = def?.SessionScale;
        }
        int targetScale = configuredScale is int s && s is >= 100 and <= 500
            ? s
            : DefaultScaleForResolution(w, h);

        if (conn.CurrentWidth == w && conn.CurrentHeight == h && conn.CurrentScale == targetScale)
            return (true, $"Already {w}x{h}@{targetScale}.");

        await conn.WriteLock.WaitAsync(ct);
        try
        {
            if (!conn.Pipe.IsConnected)
                return (false, $"RDP control pipe for '{name}' is closed.");

            if (conn.CurrentWidth == w && conn.CurrentHeight == h && conn.CurrentScale == targetScale)
                return (true, $"Already {w}x{h}@{targetScale}.");

            var tcs = new TaskCompletionSource<(bool Ok, string Detail)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prev = Interlocked.Exchange(ref conn.PendingResize, tcs);
            prev?.TrySetResult((false, "Superseded by newer resize request."));

            var cmd = Encoding.UTF8.GetBytes($"RESIZE {w} {h} {targetScale}\n");
            await conn.Pipe.WriteAsync(cmd, ct);
            await conn.Pipe.FlushAsync(ct);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var (ok, detail) = await tcs.Task.WaitAsync(waitCts.Token);
                if (ok)
                {
                    Log.Info($"[rdp:{name}] Live display updated to {detail}.");
                    return (true, $"Resized to {detail}.");
                }
                Log.Warn($"[rdp:{name}] Live display update to {w}x{h}@{targetScale}% failed: {detail}");
                return (false, detail);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref conn.PendingResize, null, tcs);
                return (false, "Timed out waiting for RDP display resize.");
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return (false, "RDP control pipe closed during resize.");
        }
        finally
        {
            try { conn.WriteLock.Release(); } catch { }
        }
    }

    public async Task<(bool Ok, string Message)> SetDisplayAsync(InstanceDef def, int? width, int? height, int? scale, string? renderAdapter, Action<string> log, CancellationToken ct)
    {
        string? adapter = string.IsNullOrWhiteSpace(renderAdapter) ? null : renderAdapter.Trim();
        int? normScale = scale is int sc && sc is >= 100 and <= 500 ? sc : null;
        bool resChanged = def.SessionWidth != width || def.SessionHeight != height;
        bool scaleChanged = def.SessionScale != normScale;
        bool gpuChanged = !string.Equals(def.RenderAdapter, adapter, StringComparison.OrdinalIgnoreCase);

        var file = Path.Combine(InstanceDir(def.Name), "instance.json");
        var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (width is int w && height is int h)
        {
            node["SessionWidth"] = w & ~1;
            node["SessionHeight"] = h & ~1;
        }
        else
        {
            node.Remove("SessionWidth");
            node.Remove("SessionHeight");
        }
        if (normScale is int ns) node["SessionScale"] = ns;
        else node.Remove("SessionScale");
        if (adapter is not null) node["RenderAdapter"] = adapter;
        else node.Remove("RenderAdapter");
        WriteAdminOnlyFile(file, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var sunDir = Path.Combine(InstanceDir(def.Name), "sunshine");
        var confPath = Path.Combine(sunDir, "sunshine.conf");
        if (File.Exists(confPath))
            EnsureSunshineConfigDefaults(confPath, def.Name, adapter);

        bool isOn = SessionProbe.GetState(def.WindowsUser).State == VmStates.Running;
        var updated = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == def.Name) ?? def;

        if (isOn)
        {
            if (gpuChanged && !string.IsNullOrWhiteSpace(def.WindowsUser))
                ApplyUserRenderAdapterPolicy(def.WindowsUser, adapter, log);

            bool clearedLegacyDpi = !string.IsNullOrWhiteSpace(def.WindowsUser) && EnsureNativeDpiScaling(def.WindowsUser, log);
            bool fullRestarted = false;
            if (resChanged || scaleChanged || clearedLegacyDpi)
            {
                int? liveW = width, liveH = height;
                if ((liveW is null || liveH is null) && _rdpPipes.TryGetValue(def.Name, out var activeConn)
                    && activeConn.CurrentWidth >= 800 && activeConn.CurrentHeight >= 600)
                {
                    liveW = activeConn.CurrentWidth;
                    liveH = activeConn.CurrentHeight;
                }

                if (clearedLegacyDpi)
                {
                    // Clearing Windows' legacy Win8DpiScaling custom scaling requires signing out once to restore native Per-Monitor V2 DPI.
                    log("Restarting Windows session once to turn off legacy custom scaling and activate native DPI scaling...");
                    await StopAsync(def, false, log, ct);
                    var (sOk, sMsg) = await StartAsync(updated, log, ct);
                    fullRestarted = true;
                    if (!sOk) return (false, $"Display settings saved, but restarting failed: {sMsg}");
                }
                else if (liveW is int rw && liveH is int rh)
                {
                    int effScale = normScale ?? DefaultScaleForResolution(rw, rh);
                    log($"Applying live display mode {rw}x{rh} @ {effScale}%...");
                    var (liveOk, liveMsg) = await ResizeLiveAsync(def.Name, rw, rh, ct, effScale);
                    if (!liveOk)
                    {
                        log($"Live display update unavailable ({liveMsg}); restarting session to apply display settings...");
                        await StopAsync(def, false, log, ct);
                        var (sOk, sMsg) = await StartAsync(updated, log, ct);
                        fullRestarted = true;
                        if (!sOk) return (false, $"Display settings saved, but restarting failed: {sMsg}");
                    }
                }
            }

            if (gpuChanged && !fullRestarted)
            {
                log(adapter is null
                    ? "Switching Sunshine render adapter to Automatic..."
                    : $"Switching Sunshine render adapter to '{adapter}'...");
                var (rOk, rMsg) = await RestartSunshineAsync(updated, log, ct);
                if (!rOk) return (false, $"Display settings saved, but restarting Sunshine failed: {rMsg}");
            }
        }

        return (true, "Display settings saved.");
    }

    public void SyncSunshineName(string name, string? displayName)
    {
        try
        {
            var confPath = Path.Combine(InstanceDir(name), "sunshine", "sunshine.conf");
            if (!File.Exists(confPath)) return;
            var sunName = string.IsNullOrWhiteSpace(displayName) ? $"LumenBox-{name}" : $"LumenBox-{displayName}";
            SetSunshineConfigValue(confPath, "sunshine_name", sunName);
        }
        catch { }
    }

    public async Task<(bool Ok, string Message)> SetPortAsync(InstanceDef def, int newPort, Action<string> log, CancellationToken ct)
    {
        bool wasOn = SessionProbe.GetState(def.WindowsUser).State == VmStates.Running;
        if (wasOn) await StopAsync(def, false, log, ct);

        var file = Path.Combine(InstanceDir(def.Name), "instance.json");
        var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        node["Port"] = newPort;
        var tmpFile = file + ".tmp";
        WriteAdminOnlyFile(tmpFile, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmpFile, file, overwrite: true);
        RestrictFileToAdmins(file);

        var sunDir = Path.Combine(InstanceDir(def.Name), "sunshine");
        EnsureAdminOnlyDirectory(sunDir);
        EnsureAdminOnlyDirectory(Path.Combine(sunDir, "credentials"));
        var confPath = Path.Combine(sunDir, "sunshine.conf");
        var appsPath = Path.Combine(sunDir, "apps.json");
        if (File.Exists(confPath))
        {
            UpdateSunshinePortInConfig(confPath, newPort);
            EnsureSunshineConfigDefaults(confPath, def.Name, def.RenderAdapter);
        }
        else
        {
            Directory.CreateDirectory(sunDir);
            WriteSunshineConfig(def.Name, newPort, sunDir, confPath, appsPath, def.RenderAdapter);
            WriteDefaultApps(appsPath);
        }
        SetFirewallRules(def.Name, newPort, log);

        if (wasOn)
        {
            var updated = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == def.Name) ?? def;
            var (ok, msg) = await StartAsync(updated, log, ct);
            return (ok, ok ? $"Port changed to {newPort}. {msg}" : $"Port changed to {newPort}, but restarting failed: {msg}");
        }
        return (true, $"Port changed to {newPort}.");
    }

    public async Task<(bool Ok, string Message)> PairAsync(InstanceDef def, string pin, string clientName, CancellationToken ct)
    {
        if (def.Port is not int port) return (false, "No port configured.");
        if (SessionProbe.GetState(def.WindowsUser).State != VmStates.Running)
            return (false, $"'{def.Name}' is off: start it before pairing.");
        var login = InstanceStore.ReadSunshineLogin(settings.StorageRoot, def.Name);
        if (login is null) return (false, "Could not read Sunshine credentials.");
        try
        {
            using var api = new SunshineApi("127.0.0.1", port, login);
            var pending = await api.GetPendingAsync(ct);
            if (pending.Count == 0) return (false, "No pending Moonlight pairing request. Start pairing in Moonlight first.");
            var target = pending[^1];
            bool ok = await api.SendPinAsync(target.Id, pin, clientName, ct);
            return ok ? (true, $"Paired with {clientName}.") : (false, "Sunshine rejected the PIN (wrong PIN or pairing expired).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return (false, $"Sunshine is not responding on port {port}: {ex.Message}");
        }
    }

    // ───────────────────────── Helpers ─────────────────────────

    private static int AllocatePort(List<InstanceDef> all, int? reservedPort = null)
    {
        var used = all.Where(d => d.Port is int).Select(d => d.Port!.Value).ToList();
        for (int p = 42989; p <= ServiceCore.MaxPort; p += 100)
        {
            if (Math.Abs(p - 47989) < 30) continue;
            if (reservedPort is int rp && Math.Abs(p - rp) < 30) continue;
            if (used.All(u => Math.Abs(u - p) >= 30)) return p;
        }
        return -1;
    }

    private static string AllocateLoopbackIp(List<InstanceDef> all)
    {
        var used = all.Where(d => d.LoopbackIp is not null).Select(d => d.LoopbackIp!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 10; i < 250; i++)
        {
            var ip = $"127.0.0.{i}";
            if (!used.Contains(ip)) return ip;
        }
        return "127.0.0.250";
    }

    private static string GeneratePassword(int length)
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*";
        const string all = upper + lower + digits + symbols;
        var chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
        for (int i = 4; i < length; i++) chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        RandomNumberGenerator.Shuffle(chars);
        return new string(chars);
    }

    /// <summary>
    /// Session users run Sunshine from an administrative extraction of the payload MSI. Each MSI build gets its own
    /// folder (session-sunshine\v-&lt;sha256 prefix&gt;), so a new MSI is picked up at the next start of each user while
    /// users still running the previous build keep their files unlocked-free. Older folders are removed when unused.
    /// </summary>
    private async Task<string> EnsureSunshineExtractedAsync(Action<string> log, CancellationToken ct)
    {
        static string? FindExeIn(string dir) => Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "sunshine.exe", SearchOption.AllDirectories).FirstOrDefault()
            : null;

        var msi = FindSunshineMsi(out var searched);
        if (msi is null)
        {
            // No payload MSI: keep using whatever was extracted before (any layout).
            if (FindExeIn(SunshineRuntimeDir) is { } legacy) return legacy;
            throw new FileNotFoundException($"Sunshine installer not found. Checked: {string.Join(", ", searched)}.");
        }

        string hash;
        using (var fs = File.OpenRead(msi))
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct))[..12];
        var target = Path.Combine(SunshineRuntimeDir, "v-" + hash);
        var inProgressMarker = Path.Combine(target, ".extracting");
        if (!File.Exists(inProgressMarker) && FindExeIn(target) is { } fastExisting)
            return fastExisting;

        await _extractGate.WaitAsync(ct);
        try
        {
            if (!File.Exists(inProgressMarker) && FindExeIn(target) is { } existing)
                return existing;

            EnsureAdminOnlyDirectory(SunshineRuntimeDir);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);   // a half-finished extraction
            Directory.CreateDirectory(target);
            File.WriteAllText(inProgressMarker, DateTime.UtcNow.ToString("o"));
            log($"Extracting Sunshine for Windows users from {Path.GetFileName(msi)} ({hash})...");
            var (ok, err) = await RunProcessAsync(
                Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                ["/a", msi, "/qn", $"TARGETDIR={target}"],
                target, ct);
            if (!ok) throw new InvalidOperationException("msiexec extract failed: " + err);

            var exe = FindExeIn(target) ?? throw new FileNotFoundException("sunshine.exe not found after extracting MSI.");
            try { File.Delete(inProgressMarker); } catch { }
            RemoveOldSunshineExtractions(target, log);
            return exe;
        }
        finally
        {
            _extractGate.Release();
        }
    }

    /// <summary>Deletes earlier extractions (old flat layout and other v-* folders) whose files are not in use.</summary>
    private void RemoveOldSunshineExtractions(string keep, Action<string> log)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(SunshineRuntimeDir))
            {
                if (string.Equals(entry, keep, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (Directory.Exists(entry))
                    {
                        // Renaming fails while a sunshine.exe inside is running, so a user still on that build keeps all its files.
                        var trash = entry.TrimEnd('\\') + ".old-" + Guid.NewGuid().ToString("N")[..6];
                        Directory.Move(entry, trash);
                        Directory.Delete(trash, recursive: true);
                    }
                    else File.Delete(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Still used by a running user: removed at a later extraction.
                }
            }
        }
        catch (Exception ex) { log("Could not clean old Sunshine extractions: " + ex.Message); }
    }

    private string? FindSunshineMsi(out List<string> searched)
    {
        const string fileName = "Sunshine-Windows-AMD64-installer.msi";
        var candidates = new List<string>
        {
            Path.Combine(settings.StorageRoot, "payload", fileName),
            Path.Combine(AppContext.BaseDirectory, "payload", fileName),
        };
        try
        {
            var moduleDir = Path.GetDirectoryName(settings.ModulePath);
            if (!string.IsNullOrEmpty(moduleDir))
            {
                var cfg = Path.Combine(moduleDir, "config.json");
                if (File.Exists(cfg))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
                    if (doc.RootElement.TryGetProperty("PayloadDir", out var pd) && pd.ValueKind == JsonValueKind.String
                        && pd.GetString() is { Length: > 0 } payloadDir)
                        candidates.Add(Path.Combine(payloadDir, fileName));
                }
                candidates.Add(Path.GetFullPath(Path.Combine(moduleDir, "..", "payload", fileName)));
            }
        }
        catch { }

        searched = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return searched.FirstOrDefault(File.Exists);
    }

    private static string ResolveHelperExePath()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        return Path.Combine(dir, "LumenBox.exe");
    }

    private static string BuildGlobalPrepCmdValue(string instanceName, string? existingJson = null)
    {
        var arr = new JsonArray();
        var doCmd = $"\"{ResolveHelperExePath()}\" --session-resize {instanceName}";
        arr.Add(new JsonObject
        {
            ["do"] = doCmd,
            ["undo"] = "",
            ["elevated"] = true,
        });
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            try
            {
                if (JsonNode.Parse(existingJson) is JsonArray prev)
                {
                    foreach (var item in prev)
                    {
                        if (item is not JsonObject obj) continue;
                        var prevDo = obj["do"]?.GetValue<string>() ?? "";
                        if (prevDo.Contains("--session-resize", StringComparison.OrdinalIgnoreCase)) continue;
                        arr.Add(obj.DeepClone());
                    }
                }
            }
            catch { }
        }
        return arr.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private void WriteSunshineConfig(string name, int port, string sunDir, string confPath, string appsPath, string? renderAdapter = null)
    {
        var statePath = Path.Combine(sunDir, "sunshine_state.json");
        var pkeyPath = Path.Combine(sunDir, "credentials", "cakey.pem");
        var certPath = Path.Combine(sunDir, "credentials", "cacert.pem");
        var logPath = Path.Combine(settings.StorageRoot, "logs", name, "sunshine.log");
        string Esc(string p) => p.Replace('\\', '/');

        var sb = new StringBuilder();
        sb.AppendLine($"port = {port}");
        sb.AppendLine($"sunshine_name = LumenBox-{name}");
        sb.AppendLine($"file_state = {Esc(statePath)}");
        sb.AppendLine($"credentials_file = {Esc(statePath)}");
        sb.AppendLine($"pkey = {Esc(pkeyPath)}");
        sb.AppendLine($"cert = {Esc(certPath)}");
        sb.AppendLine($"file_apps = {Esc(appsPath)}");
        sb.AppendLine($"log_path = {Esc(logPath)}");
        sb.AppendLine("min_log_level = info");
        sb.AppendLine("origin_web_ui_allowed = lan");
        sb.AppendLine("upnp = disabled");
        // Keep per-session Sunshine out of SYSTEM tray and host audio drivers.
        sb.AppendLine("system_tray = disabled");
        sb.AppendLine("notify_pre_releases = disabled");
        sb.AppendLine("install_steam_audio_drivers = disabled");
        // RDPUDD rejects in-session SetDisplayConfig (error 1610); disable Sunshine's dd_* switching and
        // resize the RDP display natively via MS-RDPEDISP in global_prep_cmd before capture starts.
        sb.AppendLine("dd_configuration_option = disabled");
        sb.AppendLine($"global_prep_cmd = {BuildGlobalPrepCmdValue(name)}");
        if (!string.IsNullOrWhiteSpace(renderAdapter))
            sb.AppendLine($"adapter_name = {renderAdapter.Trim()}");
        // Low-latency NVENC defaults so 1440p/4K streams sustain 240 FPS without exceeding the 4.16 ms frame budget.
        sb.AppendLine("nvenc_preset = 1");
        sb.AppendLine("nvenc_twopass = quarter_res");
        sb.AppendLine("nvenc_spatial_aq = disabled");
        sb.AppendLine("nvenc_latency_over_power = enabled");
        File.WriteAllText(confPath, sb.ToString(), new UTF8Encoding(false));
    }

    private static void UpdateSunshinePortInConfig(string confPath, int newPort)
    {
        var lines = File.ReadAllLines(confPath);
        bool updated = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("port", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4 && (trimmed[4] == '=' || char.IsWhiteSpace(trimmed[4])))
            {
                lines[i] = $"port = {newPort}";
                updated = true;
            }
        }
        var output = updated ? lines : [$"port = {newPort}", .. lines];
        File.WriteAllLines(confPath, output, new UTF8Encoding(false));
    }

    private static void SetSunshineConfigValue(string confPath, string key, string value)
    {
        var lines = File.ReadAllLines(confPath).ToList();
        bool replaced = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith(key, StringComparison.OrdinalIgnoreCase) && t.Length > key.Length && (t[key.Length] == ' ' || t[key.Length] == '='))
            {
                lines[i] = $"{key} = {value}";
                replaced = true;
                break;
            }
        }
        if (!replaced) lines.Add($"{key} = {value}");
        WriteAdminOnlyFile(confPath, string.Join(Environment.NewLine, lines) + Environment.NewLine);
    }

    private static void EnsureSunshineConfigDefaults(string confPath, string instanceName, string? renderAdapter)
    {
        try
        {
            var lines = File.ReadAllLines(confPath).ToList();
            bool changed = false;

            int FindKeyIndex(string key)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    var t = lines[i].TrimStart();
                    if (t.StartsWith(key, StringComparison.OrdinalIgnoreCase)
                        && t.Length > key.Length
                        && (t[key.Length] == ' ' || t[key.Length] == '='))
                        return i;
                }
                return -1;
            }

            void SetOrAdd(string key, string value)
            {
                string desired = $"{key} = {value}";
                int idx = FindKeyIndex(key);
                if (idx >= 0)
                {
                    if (!string.Equals(lines[idx].Trim(), desired, StringComparison.Ordinal))
                    {
                        lines[idx] = desired;
                        changed = true;
                    }
                }
                else
                {
                    lines.Add(desired);
                    changed = true;
                }
            }

            void AddIfMissing(string key, string value)
            {
                if (FindKeyIndex(key) < 0)
                {
                    lines.Add($"{key} = {value}");
                    changed = true;
                }
            }

            void RemoveKey(string key)
            {
                int removed = lines.RemoveAll(l =>
                {
                    var t = l.TrimStart();
                    return t.StartsWith(key, StringComparison.OrdinalIgnoreCase)
                        && t.Length > key.Length
                        && (t[key.Length] == ' ' || t[key.Length] == '=');
                });
                if (removed > 0) changed = true;
            }

            AddIfMissing("system_tray", "disabled");
            AddIfMissing("notify_pre_releases", "disabled");
            AddIfMissing("install_steam_audio_drivers", "disabled");
            // RDPUDD rejects SetDisplayConfig; always keep dd_configuration_option disabled and use MS-RDPEDISP prep_cmd.
            SetOrAdd("dd_configuration_option", "disabled");

            string? existingPrep = null;
            int prepIdx = FindKeyIndex("global_prep_cmd");
            if (prepIdx >= 0)
            {
                int eq = lines[prepIdx].IndexOf('=');
                if (eq >= 0) existingPrep = lines[prepIdx][(eq + 1)..].Trim();
            }
            SetOrAdd("global_prep_cmd", BuildGlobalPrepCmdValue(instanceName, existingPrep));

            if (!string.IsNullOrWhiteSpace(renderAdapter))
                SetOrAdd("adapter_name", renderAdapter.Trim());
            else
                RemoveKey("adapter_name");

            // Migrate away from earlier heavy NVENC settings (P4 + full_res + spatial_aq capped 1440p at ~175 FPS)
            // back to Sunshine's low-latency defaults that sustain locked 240 FPS.
            void ReplaceIfValue(string key, string oldValue, string newValue)
            {
                int idx = FindKeyIndex(key);
                if (idx >= 0)
                {
                    int eq = lines[idx].IndexOf('=');
                    var cur = eq >= 0 ? lines[idx][(eq + 1)..].Trim() : "";
                    if (cur.Equals(oldValue, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[idx] = $"{key} = {newValue}";
                        changed = true;
                    }
                }
                else
                {
                    lines.Add($"{key} = {newValue}");
                    changed = true;
                }
            }

            ReplaceIfValue("nvenc_preset", "4", "1");
            ReplaceIfValue("nvenc_twopass", "full_res", "quarter_res");
            ReplaceIfValue("nvenc_spatial_aq", "enabled", "disabled");
            AddIfMissing("nvenc_latency_over_power", "enabled");

            if (changed)
                File.WriteAllText(confPath, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { }
    }

    private static void WriteDefaultApps(string appsPath)
    {
        if (File.Exists(appsPath)) return;
        const string json = """
            {
              "env": {},
              "apps": [
                {
                  "name": "Desktop",
                  "image-path": "desktop.png"
                }
              ]
            }
            """;
        File.WriteAllText(appsPath, json, new UTF8Encoding(false));
    }

    private static FileSecurity BuildAdminOnlyFileSecurity()
    {
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    private static void WriteAdminOnlyFile(string filePath, string content)
    {
        var sec = BuildAdminOnlyFileSecurity();
        using var fs = FileSystemAclExtensions.Create(new FileInfo(filePath), FileMode.Create, FileSystemRights.Write | FileSystemRights.Read,
            FileShare.None, 4096, FileOptions.None, sec);
        var bytes = new UTF8Encoding(false).GetBytes(content);
        fs.Write(bytes);
    }

    private static void RestrictFileToAdmins(string filePath)
    {
        new FileInfo(filePath).SetAccessControl(BuildAdminOnlyFileSecurity());
    }

    private static void EnsureAdminOnlyDirectory(string dirPath)
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        var di = new DirectoryInfo(dirPath);
        if (!di.Exists)
            FileSystemAclExtensions.CreateDirectory(sec, dirPath);
        else
            di.SetAccessControl(sec);
    }

    /// <summary>
    /// When a Windows user's session is logged off (or never appears) before it becomes active, the usual cause is that
    /// the TermService wrapper doesn't support this Windows build, so Windows still allows one session. Marks an
    /// external wrapper for System health and returns a hint for the error message.
    /// </summary>
    private static string NoteSingleSessionLimit(string? rdpReason, Action<string> log)
    {
        bool limitLike = string.IsNullOrWhiteSpace(rdpReason)
            || rdpReason.Contains("extended=12", StringComparison.OrdinalIgnoreCase)
            || rdpReason.Contains("1288", StringComparison.Ordinal)
            || rdpReason.Contains("licensing", StringComparison.OrdinalIgnoreCase);
        if (!limitLike) return string.Empty;
        var wrapper = TermSrvPatcher.GetExternalWrapperFile();
        if (wrapper is null)
        {
            var problem = TermSrvPatcher.GetLumenWrapperProblem();
            return problem is null ? string.Empty : " " + problem;
        }
        TermSrvPatcher.MarkExternalWrapperFailed(wrapper, log);
        return $" Windows still seems to allow only one session: the TermService wrapper on this PC ({wrapper}) may not support this Windows build. Open System health and click “Use LumenBox's wrapper”.";
    }

    private static void EnsureHostRdpConfigured(Action<string> log)
    {
        var termRes = TermSrvPatcher.EnsureUnlocked(log);
        if (termRes.Status is TermSrvStatus.Failed)
            log("Warning: " + termRes.Message);
        else if (termRes.Status is not TermSrvStatus.AlreadyUnlockedExternal && TermSrvPatcher.GetLumenWrapperProblem() is { } problem)
            log("Warning: " + problem);

        try
        {
            using (var ts = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server", writable: true))
            {
                if (ts is not null) TermSrvPatcher.RememberRemoteDesktopWasOff(Registry.LocalMachine, ts);
                ts?.SetValue("fDenyTSConnections", 0, RegistryValueKind.DWord);
                ts?.SetValue("fSingleSessionPerUser", 0, RegistryValueKind.DWord);
            }
            using (var pol = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services"))
            {
                pol?.SetValue("bEnumerateHWBeforeSW", 1, RegistryValueKind.DWord);
                pol?.SetValue("fEnableWddmDriver", 1, RegistryValueKind.DWord);
                pol?.SetValue("fEnableVirtualizedGraphics", 1, RegistryValueKind.DWord);
            }
            using (var ws = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations", writable: true))
            {
                // 4 ms frame interval unlocks up to 240+ Hz on the WDDM RDP display (15 ms capped it at 66 Hz).
                ws?.SetValue("DWMFRAMEINTERVAL", 4, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) { log("Warning: could not update RDP registry settings: " + ex.Message); }
    }

    // ───────────────────────── LumenRds IPC & Registration ─────────────────────────

    private const string LumenRdsClsid = "{7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}";
    private const string LumenRdsPipeName = "LumenRdsControl";
    private const uint LumenRdsMagic = 0x4C524453; // 'LRDS'
    private const uint LumenRdsVersion = 1;

    private enum LumenRdsCommand : uint
    {
        Ping = 0,
        Connect = 1,
        Disconnect = 2
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct LumenRdsRequest
    {
        public uint Magic;
        public uint Version;
        public uint Command;
        public uint TargetSessionId;
        public ushort Width;
        public ushort Height;
        public ushort ColorDepth;
        public ushort Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string UserName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Password;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string InitialProgram;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string WorkDirectory;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LumenRdsResponse
    {
        public uint Magic;
        public uint Version;
        public int HResult;
        public uint SessionId;
        public uint Win32Error;
    }

    /// <summary>Whether TermService has loaded LumenRds.dll and its control pipe is there (being registered doesn't mean it is).</summary>
    internal static bool IsLumenRdsListening()
    {
        // Listing the pipes doesn't connect to it, unlike File.Exists.
        try { return Directory.EnumerateFiles(@"\\.\pipe\", LumenRdsPipeName).Any(); }
        catch { return false; }
    }

    private static bool EnsureLumenRdsRegistered(Action<string> log)
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "LumenRds.dll");
        if (!File.Exists(dllPath))
            return false;

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

            bool comRegistered = false;
            using (var inproc = hklm.OpenSubKey($@"SOFTWARE\Classes\CLSID\{LumenRdsClsid}\InprocServer32"))
            {
                var registeredPath = inproc?.GetValue(null) as string;
                comRegistered = !string.IsNullOrWhiteSpace(registeredPath)
                    && registeredPath.Trim().Equals(dllPath, StringComparison.OrdinalIgnoreCase);
            }

            if (!comRegistered)
            {
                var regsvr = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
                using var proc = Process.Start(new ProcessStartInfo(regsvr, $"/s \"{dllPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (proc is null || !proc.WaitForExit(10000) || proc.ExitCode != 0)
                {
                    log($"Warning: regsvr32 LumenRds.dll failed (exit code {(proc?.HasExited == true ? proc.ExitCode : -1)}).");
                    return false;
                }
            }

            using var wsKey = hklm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds", writable: true);
            if (wsKey is null)
                return false;

            var currentClsid = wsKey.GetValue("LoadableProtocol_Object") as string;
            if (!string.Equals(currentClsid, LumenRdsClsid, StringComparison.OrdinalIgnoreCase))
                wsKey.SetValue("LoadableProtocol_Object", LumenRdsClsid, RegistryValueKind.String);

            return true;
        }
        catch (Exception ex)
        {
            log("Warning: could not verify LumenRds registration: " + ex.Message);
            return false;
        }
    }

    private static async Task<LumenRdsResponse?> SendLumenRdsRequestAsync(
        LumenRdsRequest request, int connectTimeoutMs, int ioTimeoutMs, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", LumenRdsPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(connectTimeoutMs);
            await pipe.ConnectAsync(connectCts.Token);
        }

        byte[] reqBytes = new byte[Marshal.SizeOf<LumenRdsRequest>()];
        var reqHandle = GCHandle.Alloc(reqBytes, GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(request, reqHandle.AddrOfPinnedObject(), false);
        }
        finally
        {
            reqHandle.Free();
        }

        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ioCts.CancelAfter(ioTimeoutMs);

        try
        {
            await pipe.WriteAsync(reqBytes, ioCts.Token);
            await pipe.FlushAsync(ioCts.Token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(reqBytes);
        }

        byte[] respBytes = new byte[Marshal.SizeOf<LumenRdsResponse>()];
        await pipe.ReadExactlyAsync(respBytes, ioCts.Token);

        var respHandle = GCHandle.Alloc(respBytes, GCHandleType.Pinned);
        try
        {
            return Marshal.PtrToStructure<LumenRdsResponse>(respHandle.AddrOfPinnedObject());
        }
        finally
        {
            respHandle.Free();
        }
    }

    private static async Task<int?> TryStartSessionViaLumenRdsAsync(
        string windowsUser, string password, int? width, int? height, Action<string> log, CancellationToken ct)
    {
        try
        {
            var ping = await SendLumenRdsRequestAsync(new LumenRdsRequest
            {
                Magic = LumenRdsMagic,
                Version = LumenRdsVersion,
                Command = (uint)LumenRdsCommand.Ping,
                TargetSessionId = 0xFFFFFFFF,
                UserName = string.Empty,
                Domain = string.Empty,
                Password = string.Empty,
                InitialProgram = string.Empty,
                WorkDirectory = string.Empty
            }, connectTimeoutMs: 1500, ioTimeoutMs: 3000, ct);

            if (ping is null || ping.Value.Magic != LumenRdsMagic || ping.Value.Version != LumenRdsVersion || ping.Value.HResult < 0)
            {
                log("LumenRds control pipe did not respond to Ping; falling back to RDP loopback.");
                return null;
            }

            log($"Starting session for '{windowsUser}' via LumenRds...");
            var resp = await SendLumenRdsRequestAsync(new LumenRdsRequest
            {
                Magic = LumenRdsMagic,
                Version = LumenRdsVersion,
                Command = (uint)LumenRdsCommand.Connect,
                TargetSessionId = 0xFFFFFFFF,
                Width = (ushort)Math.Clamp(width ?? 1920, 640, 7680),
                Height = (ushort)Math.Clamp(height ?? 1080, 480, 4320),
                ColorDepth = 32,
                Flags = 0,
                UserName = windowsUser,
                Domain = Environment.MachineName,
                Password = password,
                InitialProgram = string.Empty,
                WorkDirectory = string.Empty
            }, connectTimeoutMs: 2000, ioTimeoutMs: 35000, ct);

            if (resp is null || resp.Value.Magic != LumenRdsMagic || resp.Value.Version != LumenRdsVersion)
            {
                log("LumenRds returned an invalid response; falling back to RDP loopback.");
                return null;
            }

            if (resp.Value.HResult < 0 || resp.Value.SessionId == 0 || resp.Value.SessionId == 0xFFFFFFFF)
            {
                log($"LumenRds Connect failed (HRESULT 0x{resp.Value.HResult:X8}, Win32 {resp.Value.Win32Error}); falling back to RDP loopback.");
                return null;
            }

            int sid = (int)resp.Value.SessionId;
            var activeDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < activeDeadline && !ct.IsCancellationRequested)
            {
                if (FindActiveSessionId(windowsUser) is int activeSid && activeSid > 0)
                    return activeSid;
                await Task.Delay(250, ct);
            }

            return sid;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"LumenRds unavailable ({ex.Message}); falling back to RDP loopback.");
            return null;
        }
    }

    private static async Task TryDisconnectLumenRdsAsync(int sessionId, Action<string> log, CancellationToken ct)
    {
        if (sessionId <= 0) return;
        try
        {
            var resp = await SendLumenRdsRequestAsync(new LumenRdsRequest
            {
                Magic = LumenRdsMagic,
                Version = LumenRdsVersion,
                Command = (uint)LumenRdsCommand.Disconnect,
                TargetSessionId = (uint)sessionId,
                UserName = string.Empty,
                Domain = string.Empty,
                Password = string.Empty,
                InitialProgram = string.Empty,
                WorkDirectory = string.Empty
            }, connectTimeoutMs: 1000, ioTimeoutMs: 3000, ct);

            if (resp is { HResult: >= 0 })
                log($"Disconnected LumenRds session {sessionId}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Pipe may not be active if the session was not started via LumenRds; WTSLogoffSession handles cleanup.
        }
    }

    /// <summary>Starts TermService (Remote Desktop Services) if it is stopped (default StartType is Manual on Windows 11).</summary>
    private static void EnsureTermServiceRunning(Action<string> log)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return;
        try
        {
            IntPtr svc = OpenServiceW(scm, "TermService", SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == IntPtr.Zero)
            {
                log($"Warning: Could not open TermService (Win32 error {Marshal.GetLastWin32Error()}).");
                return;
            }
            try
            {
                if (!QueryServiceStatus(svc, out var status)) return;
                if (status.dwCurrentState == SERVICE_RUNNING) return;

                log("Starting Remote Desktop Services (TermService)...");
                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        log($"Warning: StartService(TermService) returned Win32 error {err}.");
                        return;
                    }
                }

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(250);
                    if (QueryServiceStatus(svc, out status) && status.dwCurrentState == SERVICE_RUNNING)
                    {
                        log("TermService is running.");
                        return;
                    }
                }
                log("Warning: TermService did not reach Running state within 10 s.");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static void SetFirewallRules(string name, int port, Action<string> log)
    {
        RemoveFirewallRules(name);
        var tcp = string.Join(",", SunshinePorts.Tcp(port));
        var udp = string.Join(",", SunshinePorts.Udp(port));
        int rcTcp = RunNetsh($"advfirewall firewall add rule name=\"LumenBox Session {name} TCP\" dir=in action=allow protocol=TCP localport={tcp}");
        int rcUdp = RunNetsh($"advfirewall firewall add rule name=\"LumenBox Session {name} UDP\" dir=in action=allow protocol=UDP localport={udp}");
        if (rcTcp != 0 || rcUdp != 0)
            log($"Warning: firewall rule command returned TCP={rcTcp}, UDP={rcUdp}.");
        else
            log($"Firewall rules opened (TCP {tcp}, UDP {udp}).");
    }

    /// <summary>Puts the rules back if they are missing (uninstalling LumenBox but keeping the data removes them).</summary>
    private static void EnsureFirewallRules(string name, int port, Action<string> log)
    {
        if (RunNetsh($"advfirewall firewall show rule name=\"LumenBox Session {name} TCP\"") != 0
            || RunNetsh($"advfirewall firewall show rule name=\"LumenBox Session {name} UDP\"") != 0)
            SetFirewallRules(name, port, log);
    }

    private static void RemoveFirewallRules(string name)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"LumenBox Session {name} TCP\"");
        RunNetsh($"advfirewall firewall delete rule name=\"LumenBox Session {name} UDP\"");
    }

    private static int RunNetsh(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return -1;
            p.WaitForExit(10_000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }

    private async Task<RdpLaunchHandle?> StartRdpLoopbackAsync(
        string name, string loopbackIp, string windowsUser, string password, int? width, int? height, int? scale, Action<string> log, CancellationToken ct)
    {
        var selfDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrEmpty(selfDir)) return null;

        // Launch the co-located asInvoker WinExe LumenBox.exe instead of requireAdministrator LumenBox.Service.exe
        // so CreateProcessAsUserW never fails with Error 740 (ERROR_ELEVATION_REQUIRED) for any user token.
        var helperExe = Path.Combine(selfDir, "LumenBox.exe");
        if (!File.Exists(helperExe))
        {
            log($"RDP loopback helper executable not found at '{helperExe}'.");
            return null;
        }

        // Close any previous control pipe for this instance.
        if (_rdpPipes.TryRemove(name, out var prevConn))
            prevConn.DisposeSafe();

        // Acquire a real user token (mstscax.dll crashes with SEHException under NT AUTHORITY\SYSTEM):
        // 1) Active console session token
        // 2) Any other active/connected interactive WTS session token
        // 3) Fallback LogonUserW for the target local account (runs in Session 0 with private window station, lpDesktop = null)
        if (!TryAcquireLoopbackToken(windowsUser, password, log, out var userToken, out int launchSessionId, out bool useInteractiveDesktop, out string tokenSource))
            return null;

        try
        {
            SecurityIdentifier tokenSid;
            try
            {
                using var id = new WindowsIdentity(userToken);
                tokenSid = id.User ?? throw new InvalidOperationException("Token has no user SID.");
            }
            catch (Exception ex)
            {
                log($"Could not read SID from user token: {ex.Message}");
                return null;
            }

            var pipeName = "LumenBox-rdp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var ps = new PipeSecurity();
            ps.SetAccessRuleProtection(true, false);
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(tokenSid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));

            var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, ps);

            int pid;
            try
            {
                var args = $"--rdp-loopback \"{name}\" \"{pipeName}\"";
                pid = LaunchWithUserToken(userToken, helperExe, args, selfDir, useInteractiveDesktop);
                log($"RDP loopback helper started in session {launchSessionId} via {tokenSource} (PID {pid}).");
            }
            catch (Exception ex)
            {
                pipe.Dispose();
                log($"Could not launch RDP loopback helper: {ex.Message}");
                return null;
            }

            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(TimeSpan.FromSeconds(10));
            byte[]? payload = null;
            try
            {
                await pipe.WaitForConnectionAsync(connCts.Token);
                var sizeSpec = width is int w && height is int h ? $"{w}x{h}" : "auto";
                var scaleSpec = scale is int sc && sc is >= 100 and <= 500 ? sc.ToString() : "auto";
                payload = Encoding.UTF8.GetBytes($"{loopbackIp}\n{windowsUser}\n{password}\n{sizeSpec} {scaleSpec}\n");
                await pipe.WriteAsync(payload, connCts.Token);
                await pipe.FlushAsync(connCts.Token);
            }
            catch (Exception ex)
            {
                pipe.Dispose();
                TryKillPid(pid, log, "LumenBox");
                if (ct.IsCancellationRequested) throw;
                log($"RDP loopback helper did not connect to control pipe: {ex.Message}");
                return null;
            }
            finally
            {
                if (payload is not null) Array.Clear(payload);
            }

            var conn = new RdpPipeConnection(pipe);
            _rdpPipes[name] = conn;

            string? lastError = null;
            bool loginComplete = false;
            Action<string>? opLog = log;

            var readerTask = Task.Run(async () =>
            {
                try
                {
                    using var sr = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                    while (await sr.ReadLineAsync() is { } line)
                    {
                        if (line.StartsWith("STATE:LOGIN_COMPLETE", StringComparison.Ordinal))
                            Volatile.Write(ref loginComplete, true);
                        else if (line.StartsWith("DISPLAY:", StringComparison.Ordinal))
                            conn.UpdateDisplay(line["DISPLAY:".Length..]);
                        else if (line.StartsWith("RESIZE_OK:", StringComparison.Ordinal))
                            conn.CompleteResize(true, line["RESIZE_OK:".Length..]);
                        else if (line.StartsWith("RESIZE_FAIL:", StringComparison.Ordinal))
                            conn.CompleteResize(false, line["RESIZE_FAIL:".Length..]);
                        else if (line.StartsWith("DISCONNECTED:", StringComparison.Ordinal)
                              || line.StartsWith("FATAL:", StringComparison.Ordinal)
                              || line.StartsWith("ERROR:", StringComparison.Ordinal)
                              || line.StartsWith("LOGON_ERROR:", StringComparison.Ordinal))
                            Volatile.Write(ref lastError, line);

                        Log.Info($"[rdp:{name}] {line}");
                        var targetLog = Volatile.Read(ref opLog);
                        if (targetLog is not null)
                        {
                            try { targetLog($"[rdp] {line}"); } catch { }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (_rdpPipes.TryRemove(new KeyValuePair<string, RdpPipeConnection>(name, conn)))
                        conn.DisposeSafe();
                    else
                        conn.CompleteResize(false, "RDP control pipe closed.");
                }
            });

            Process? proc = null;
            try { proc = Process.GetProcessById(pid); } catch { }

            return new RdpLaunchHandle(
                pid,
                proc,
                readerTask,
                () => Volatile.Read(ref lastError),
                () => Volatile.Read(ref loginComplete),
                () => Volatile.Write(ref opLog, null));
        }
        finally
        {
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    private static bool TryAcquireLoopbackToken(
        string windowsUser,
        string password,
        Action<string> log,
        out IntPtr userToken,
        out int launchSessionId,
        out bool useInteractiveDesktop,
        out string tokenSource)
    {
        userToken = IntPtr.Zero;
        launchSessionId = 0;
        useInteractiveDesktop = false;
        tokenSource = "";

        // 1. Prefer the active console session user token.
        uint consoleSid = WTSGetActiveConsoleSessionId();
        if (consoleSid is > 0 and < 0xFFFFFFFF && WTSQueryUserToken(consoleSid, out userToken) && userToken != IntPtr.Zero)
        {
            launchSessionId = (int)consoleSid;
            useInteractiveDesktop = true;
            tokenSource = "active console session";
            return true;
        }

        // 2. Scan for any other active/connected interactive session (e.g. if console is disconnected but another user is logged in).
        if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var ptr, out int count))
        {
            try
            {
                int size = Marshal.SizeOf<WTS_SESSION_INFOW>();
                var candidates = new List<(int Sid, bool SameUser)>();
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WTS_SESSION_INFOW>(ptr + i * size);
                    if (info.SessionId <= 0 || (uint)info.SessionId == consoleSid) continue;
                    if (info.State is not (WTS_CONNECTSTATE_CLASS.WTSActive or WTS_CONNECTSTATE_CLASS.WTSConnected)) continue;
                    var u = GetSessionUserName(info.SessionId);
                    if (string.IsNullOrWhiteSpace(u)) continue;
                    candidates.Add((info.SessionId, string.Equals(u, windowsUser, StringComparison.OrdinalIgnoreCase)));
                }
                // Prefer sessions owned by another interactive user first.
                foreach (var (sid, _) in candidates.OrderBy(c => c.SameUser))
                {
                    if (WTSQueryUserToken((uint)sid, out userToken) && userToken != IntPtr.Zero)
                    {
                        launchSessionId = sid;
                        useInteractiveDesktop = true;
                        tokenSource = $"interactive WTS session {sid}";
                        return true;
                    }
                }
            }
            finally { WTSFreeMemory(ptr); }
        }

        // 3. Fallback when nobody is logged in at the console (e.g. AutoStart at lock screen):
        // LogonUserW returns a Session 0 token, so we MUST pass lpDesktop = null so Windows creates a
        // private logon-SID window station instead of failing with 0xC0000142 on SYSTEM's winsta0\default.
        if (LogonUserW(windowsUser, ".", password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out userToken) && userToken != IntPtr.Zero)
        {
            launchSessionId = 0;
            useInteractiveDesktop = false;
            tokenSource = "Session 0 interactive logon fallback";
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        log($"Could not obtain a user token for RDP loopback (no active interactive session and LogonUserW returned Win32 error {err}).");
        return false;
    }

    private static int LaunchWithUserToken(IntPtr userToken, string exePath, string arguments, string workingDirectory, bool useInteractiveDesktop)
    {
        if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primaryToken))
            throw new InvalidOperationException($"DuplicateTokenEx failed ({Marshal.GetLastWin32Error()}).");
        try
        {
            if (!CreateEnvironmentBlock(out var envBlock, primaryToken, false))
                envBlock = IntPtr.Zero;
            try
            {
                var si = new STARTUPINFOW
                {
                    cb = Marshal.SizeOf<STARTUPINFOW>(),
                    lpDesktop = useInteractiveDesktop ? @"winsta0\default" : null,
                };
                uint flags = CREATE_NO_WINDOW | NORMAL_PRIORITY_CLASS | (envBlock != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0);
                var cmdLine = new StringBuilder($"\"{exePath}\" {arguments}");
                if (!CreateProcessAsUserW(primaryToken, exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                        flags, envBlock, workingDirectory, ref si, out var pi))
                    throw new InvalidOperationException($"CreateProcessAsUserW failed ({Marshal.GetLastWin32Error()}).");

                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return pi.dwProcessId;
            }
            finally
            {
                if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            }
        }
        finally { CloseHandle(primaryToken); }
    }

    private static long? TryGetProcessStartTicksUtc(Process? p)
    {
        if (p is null) return null;
        try { return p.StartTime.ToUniversalTime().Ticks; }
        catch { return null; }
    }

    private async Task CleanupRdpHelperAsync(string name, int? rdpPid, long? expectedStartTicksUtc, Action<string> log, int gracefulMs = 1000)
    {
        // Close the control pipe first so RdpLoopbackHost detects EOF, calls Disconnect(), and exits cleanly.
        if (_rdpPipes.TryRemove(name, out var oldConn))
            oldConn.DisposeSafe();

        if (rdpPid is not int pid || pid <= 4 || pid == Environment.ProcessId) return;

        try
        {
            using var p = Process.GetProcessById(pid);
            if (!MatchesProcessName(p, "LumenBox")) return;
            if (expectedStartTicksUtc is long expected && TryGetProcessStartTicksUtc(p) is long actual && Math.Abs(actual - expected) > TimeSpan.TicksPerSecond)
            {
                log($"Skipping PID {pid}: process start time does not match recorded RDP helper.");
                return;
            }

            var deadline = DateTime.UtcNow.AddMilliseconds(gracefulMs);
            while (!p.HasExited && DateTime.UtcNow < deadline)
                await Task.Delay(100);

            if (!p.HasExited)
            {
                log($"Closing RDP loopback helper (PID {pid})...");
                p.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    private static void TryLogoffSessionSafe(int sessionId, string windowsUser, Action<string> log)
    {
        if (sessionId <= 0) return;
        uint consoleSid = WTSGetActiveConsoleSessionId();
        if (consoleSid != 0xFFFFFFFF && (uint)sessionId == consoleSid) return;
        try
        {
            log($"Logging off Windows session {sessionId} ({windowsUser}) after failed start...");
            WTSLogoffSession(IntPtr.Zero, sessionId, false);
        }
        catch { }
    }

    /// <summary>Returns the SessionId only once the target local user's session reaches WTSActive (not early WTSConnected).</summary>
    private static int? FindActiveSessionId(string windowsUser)
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var ptr, out int count)) return null;
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFOW>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFOW>(ptr + i * size);
                if (info.SessionId <= 0 || info.State != WTS_CONNECTSTATE_CLASS.WTSActive) continue;
                var user = GetSessionUserName(info.SessionId);
                if (string.Equals(user, windowsUser, StringComparison.OrdinalIgnoreCase))
                    return info.SessionId;
            }
            return null;
        }
        finally { WTSFreeMemory(ptr); }
    }

    private static string? GetSessionUserName(int sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSUserName, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    private static async Task<bool> WaitForSessionDesktopAsync(int sessionId, RdpLaunchHandle? rdpHandle, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var dwmFallbackAt = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (rdpHandle is not null && rdpHandle.HasExited) return false;

            bool hasExplorer = false;
            bool hasDwm = false;
            var procs = Process.GetProcesses();
            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.SessionId != sessionId) continue;
                        if (p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) { hasExplorer = true; break; }
                        if (p.ProcessName.Equals("dwm", StringComparison.OrdinalIgnoreCase)) hasDwm = true;
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }

            if (hasExplorer) return true;
            if (hasDwm && (rdpHandle?.LoginComplete ?? true) && DateTime.UtcNow >= dwmFallbackAt) return true;
            await Task.Delay(500, ct);
        }
        return false;
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for dwm.exe to be running in <paramref name="sessionId"/>
    /// and the session display to report readiness.
    /// </summary>
    private static async Task<bool> WaitForSessionDisplayReadyAsync(int sessionId, RdpLaunchHandle? rdpHandle, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (rdpHandle is not null && rdpHandle.HasExited) return false;
            if (IsSessionDisplayReady(sessionId, requireClientDisplay: rdpHandle is not null)) return true;
            await Task.Delay(150, ct);
        }
        return false;
    }

    private static bool IsSessionDisplayReady(int sessionId, bool requireClientDisplay)
    {
        bool hasDwm = false;
        Process[] procs;
        try { procs = Process.GetProcessesByName("dwm"); }
        catch { return false; }

        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (p.SessionId == sessionId && !p.HasExited) { hasDwm = true; break; }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        if (!hasDwm) return false;

        if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSConnectState, out var stateBuf, out var stateBytes) && stateBuf != IntPtr.Zero)
        {
            try
            {
                if (stateBytes >= 4 && Marshal.ReadInt32(stateBuf) != 0) // 0 == WTSActive
                    return false;
            }
            finally { WTSFreeMemory(stateBuf); }
        }

        if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSClientDisplay, out var dispBuf, out var dispBytes) && dispBuf != IntPtr.Zero)
        {
            try
            {
                if (dispBytes >= Marshal.SizeOf<WTS_CLIENT_DISPLAY>())
                {
                    var disp = Marshal.PtrToStructure<WTS_CLIENT_DISPLAY>(dispBuf);
                    if (disp.HorizontalResolution > 0 && disp.VerticalResolution > 0)
                        return true;
                }
            }
            finally { WTSFreeMemory(dispBuf); }
        }

        // Non-RDP sessions (e.g. LumenRds) may not populate WTSClientDisplay; active state + dwm.exe is ready.
        return !requireClientDisplay;
    }

    /// <summary>
    /// Sets CPU priority (e.g. High for Game Mode, Normal when idle) on a running Session's sunshine.exe process.
    /// Returns true if applied or already set, false if no running sunshine.exe was found for the session.
    /// </summary>
    public bool SetSunshinePriority(InstanceDef def, ProcessPriorityClass priority)
    {
        var rt = LoadRuntime(def.Name);
        if (rt?.SunshinePid is int pid && pid > 4)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited && p.ProcessName.Equals("sunshine", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.PriorityClass != priority) p.PriorityClass = priority;
                    return true;
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        int? sid = rt?.SessionId ?? SessionProbe.GetState(def.WindowsUser).SessionId;
        if (sid is not int sessionId || sessionId <= 0) return false;

        Process[] procs;
        try { procs = Process.GetProcessesByName("sunshine"); }
        catch { return false; }

        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (p.SessionId != sessionId || p.HasExited) continue;
                    if (p.PriorityClass != priority) p.PriorityClass = priority;
                    return true;
                }
                catch (InvalidOperationException) { }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return false;
    }

    private static void KillSessionSunshineProcesses(int sessionId, Action<string> log, bool entireProcessTree = true)
    {
        if (sessionId <= 0) return;
        uint consoleSid = WTSGetActiveConsoleSessionId();
        if (consoleSid != 0xFFFFFFFF && (uint)sessionId == consoleSid) return;

        Process[] list;
        try { list = Process.GetProcessesByName("sunshine"); }
        catch { return; }

        foreach (var p in list)
        {
            using (p)
            {
                try
                {
                    if (p.SessionId != sessionId) continue;
                    log($"Stopping Sunshine in session {sessionId} (PID {p.Id})...");
                    p.Kill(entireProcessTree: entireProcessTree);
                }
                catch { }
            }
        }
    }

    private static bool IsProcessRunning(int pid, params string[] expectedNames)
    {
        if (pid <= 4) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && MatchesProcessName(p, expectedNames);
        }
        catch { return false; }
    }

    private static bool MatchesProcessName(Process p, params string[] expectedNames)
    {
        if (expectedNames.Length == 0) return true;
        try
        {
            var actual = p.ProcessName;
            return expectedNames.Any(n => actual.Equals(n, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private static string? ReadLogTail(string logPath, int maxLines)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var lines = new Queue<string>(maxLines + 1);
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (lines.Count == maxLines) lines.Dequeue();
                lines.Enqueue(line);
            }
            return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
        }
        catch { return null; }
    }

    private void SaveRuntime(string name, RuntimeState state)
    {
        _runtime[name] = state;
        try { File.WriteAllText(RuntimeFile(name), JsonSerializer.Serialize(state, Protocol.Json)); } catch { }
    }

    private RuntimeState? LoadRuntime(string name)
    {
        if (_runtime.TryGetValue(name, out var s)) return s;
        try
        {
            var f = RuntimeFile(name);
            if (File.Exists(f)) return JsonSerializer.Deserialize<RuntimeState>(File.ReadAllText(f), Protocol.Json);
        }
        catch { }
        return null;
    }

    private void ClearRuntime(string name)
    {
        _runtime.TryRemove(name, out _);
        try { File.Delete(RuntimeFile(name)); } catch { }
    }

    private static void TryKillPid(int? pid, Action<string>? log = null, params string[] expectedNames)
        => TryKillPid(pid, log, entireProcessTree: true, expectedNames);

    private static void TryKillPid(int? pid, Action<string>? log, bool entireProcessTree, params string[] expectedNames)
    {
        if (pid is not int id || id <= 4) return;
        try
        {
            using var p = Process.GetProcessById(id);
            if (expectedNames.Length > 0 && !MatchesProcessName(p, expectedNames))
            {
                log?.Invoke($"Skipping PID {id}: process name '{p.ProcessName}' does not match expected target.");
                return;
            }
            p.Kill(entireProcessTree: entireProcessTree);
        }
        catch { }
    }

    private static async Task<(bool Ok, string Output)> RunProcessAsync(string file, IReadOnlyList<string> args, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        var text = (await o + "\n" + await e).Trim();
        return (p.ExitCode == 0, text);
    }

    // ───────────────────────── DXGI Render Adapters ─────────────────────────

    /// <summary>Returns distinct hardware DXGI GPU adapter names on this PC (cached 60 s).</summary>
    public List<string> ListRenderAdapters()
        => GetDxgiAdapters().Select(a => a.DisplayName).ToList();

    private List<DxgiAdapterInfo> GetDxgiAdapters()
    {
        lock (_gpuCacheLock)
        {
            if (_gpuCache.Adapters is not null && DateTime.UtcNow - _gpuCache.At < TimeSpan.FromSeconds(60))
                return _gpuCache.Adapters;
        }

        var found = new List<DxgiAdapterInfo>();
        var seenLuids = new HashSet<long>();
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Guid iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) >= 0 && factory is not null)
            {
                try
                {
                    for (uint i = 0; ; i++)
                    {
                        if (factory.EnumAdapters1(i, out var adapter) < 0 || adapter is null) break;
                        try
                        {
                            if (adapter.GetDesc1(out var desc) >= 0)
                            {
                                const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
                                if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0) continue;
                                var name = (desc.Description ?? "").Trim();
                                if (name.Length == 0) continue;
                                long luid = ((long)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
                                if (!seenLuids.Add(luid)) continue;
                                nameCounts.TryGetValue(name, out int count);
                                count++;
                                nameCounts[name] = count;
                                var displayName = count > 1 ? $"{name} [{count}]" : name;
                                found.Add(new DxgiAdapterInfo(displayName, name, desc.VendorId, desc.DeviceId, desc.SubSysId, luid));
                            }
                        }
                        finally { try { Marshal.ReleaseComObject(adapter); } catch { } }
                    }
                }
                finally { try { Marshal.ReleaseComObject(factory); } catch { } }
            }
        }
        catch { }

        lock (_gpuCacheLock) _gpuCache = (DateTime.UtcNow, found);
        return found;
    }

    /// <summary>
    /// Updates Windows 11 per-user DirectX global HighPerfAdapter preference (HKU\&lt;SID&gt;\Software\Microsoft\DirectX\UserGpuPreferences)
    /// so games and D3D apps inside the user's session also prefer the chosen Render Adapter.
    /// </summary>
    private void ApplyUserRenderAdapterPolicy(string username, string? renderAdapter, Action<string> log)
    {
        try
        {
            var sid = TryResolveLocalUserSid(username);
            if (string.IsNullOrEmpty(sid)) return;
            using var userHive = Registry.Users.OpenSubKey(sid, writable: true);
            if (userHive is null) return;
            using var prefs = userHive.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            if (prefs is null) return;

            var existing = (prefs.GetValue("DirectXUserGlobalSettings") as string) ?? "";
            var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith("HighPerfAdapter=", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!string.IsNullOrWhiteSpace(renderAdapter))
            {
                var trimmed = renderAdapter.Trim();
                var adapters = GetDxgiAdapters();
                var info = adapters.FirstOrDefault(a => a.DisplayName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                        ?? adapters.FirstOrDefault(a => a.Description.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
                if (info is not null && info.VendorId != 0 && info.DeviceId != 0)
                {
                    var hwid = info.SubSysId != 0
                        ? $"{info.VendorId:X4}&{info.DeviceId:X4}&{info.SubSysId:X8}"
                        : $"{info.VendorId:X4}&{info.DeviceId:X4}";
                    parts.Add($"HighPerfAdapter={hwid}");
                    var updated = string.Join(";", parts) + ";";
                    if (!string.Equals(existing, updated, StringComparison.Ordinal))
                    {
                        prefs.SetValue("DirectXUserGlobalSettings", updated, RegistryValueKind.String);
                        log($"Set DirectX render adapter preference for '{username}' to '{info.DisplayName}' ({hwid}).");
                    }
                }
            }
            else if (existing.Contains("HighPerfAdapter=", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Count == 0)
                    prefs.DeleteValue("DirectXUserGlobalSettings", throwOnMissingValue: false);
                else
                    prefs.SetValue("DirectXUserGlobalSettings", string.Join(";", parts) + ";", RegistryValueKind.String);
                log($"Cleared DirectX render adapter override for '{username}' (Automatic).");
            }
        }
        catch (Exception ex)
        {
            log($"Note: could not update DirectX render adapter preference for '{username}': {ex.Message}");
        }
    }

    /// <summary>
    /// Clears Windows' legacy Custom Scaling (Win8DpiScaling = 1 + LogPixels) in HKU\&lt;SID&gt;\Control Panel\Desktop
    /// when set, because legacy custom scaling uses blurry GDI scaling and overrides native Per-Monitor V2 RDP DPI scaling.
    /// Returns true if legacy custom scaling was active and cleared.
    /// </summary>
    private static bool EnsureNativeDpiScaling(string username, Action<string> log)
    {
        try
        {
            var sid = TryResolveLocalUserSid(username);
            if (string.IsNullOrEmpty(sid)) return false;
            using var userHive = Registry.Users.OpenSubKey(sid, writable: true);
            if (userHive is null) return false;
            using var desk = userHive.OpenSubKey(@"Control Panel\Desktop", writable: true);
            if (desk is null) return false;
            if (desk.GetValue("Win8DpiScaling") is int v && v == 1)
            {
                desk.SetValue("Win8DpiScaling", 0, RegistryValueKind.DWord);
                desk.DeleteValue("LogPixels", throwOnMissingValue: false);
                log($"Cleared legacy Windows custom scaling (Win8DpiScaling) for '{username}' so native RDP DPI scaling applies cleanly.");
                return true;
            }
        }
        catch (Exception ex)
        {
            log($"Note: could not check custom DPI scaling for '{username}': {ex.Message}");
        }
        return false;
    }

    // ───────────────────────── Win32: Local Users & Session Spawn ─────────────────────────

    private static (bool Ok, string? Error) CreateLocalUser(string username, string password, Action<string> log)
    {
        var ui = new USER_INFO_1
        {
            usri1_name = username,
            usri1_password = password,
            usri1_priv = 1, // USER_PRIV_USER
            usri1_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD,
            usri1_comment = "Managed by LumenBox",
        };
        int rc = NetUserAdd(null, 1, ref ui, out _);
        if (rc == 2224) return (false, $"A Windows user called '{username}' already exists. Choose another name or select “Use existing account”.");
        if (rc != 0) return (false, $"Could not create local Windows user '{username}' (NetUserAdd error {rc}).");

        EnsureLocalGroupMembership(username, WellKnownSidType.BuiltinUsersSid, "Users", log);
        EnsureLocalGroupMembership(username, WellKnownSidType.BuiltinAdministratorsSid, "Administrators", log);
        EnsureLocalGroupMembership(username, WellKnownSidType.BuiltinRemoteDesktopUsersSid, "Remote Desktop Users", log);
        return (true, null);
    }

    /// <summary>
    /// Hides Shut down / Restart / Sleep / Hibernate from the Windows Start menu and power menu for a managed
    /// Session user (per-user HKU\&lt;SID&gt; policy), leaving Disconnect and Sign out available.
    /// </summary>
    private static void EnsureManagedUserNoShutdownPolicy(string username, Action<string> log)
    {
        try
        {
            var sid = new NTAccount(username).Translate(typeof(SecurityIdentifier)).Value;
            if (!IsSafeManagedProfileSid(sid)) return;
            using var userHive = Registry.Users.OpenSubKey(sid, writable: true);
            if (userHive is null) return;
            using var explorerPol = userHive.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (explorerPol is null) return;
            if (explorerPol.GetValue("NoClose") is not int v || v != 1)
            {
                explorerPol.SetValue("NoClose", 1, RegistryValueKind.DWord);
                log($"Applied per-user policy hiding Shut down / Restart for '{username}' (Disconnect & Sign out remain available).");
            }
        }
        catch (Exception ex)
        {
            log($"Note: could not apply NoClose policy for '{username}': {ex.Message}");
        }
    }

    private static void EnsureRemoteDesktopUser(string username, Action<string> log)
        => EnsureLocalGroupMembership(username, WellKnownSidType.BuiltinRemoteDesktopUsersSid, "Remote Desktop Users", log);

    private static void EnsureLocalGroupMembership(string username, WellKnownSidType sidType, string fallbackName, Action<string> log)
    {
        string groupName = ResolveLocalGroupName(sidType, fallbackName);
        int rc = AddUserToGroup(username, groupName);
        if (rc != 0 && rc != 1378) // 1378 = already a member
            log($"Warning: adding '{username}' to local group '{groupName}' returned NetLocalGroupAddMembers error {rc}.");
    }

    /// <summary>Resolves a built-in local group name from its well-known SID so localized Windows installations work reliably.</summary>
    private static string ResolveLocalGroupName(WellKnownSidType sidType, string fallbackName)
    {
        try
        {
            var account = new SecurityIdentifier(sidType, null).Translate(typeof(NTAccount)).Value;
            int slash = account.IndexOf('\\');
            return slash >= 0 ? account[(slash + 1)..] : account;
        }
        catch { return fallbackName; }
    }

    private static int AddUserToGroup(string username, string groupName)
    {
        var m = new LOCALGROUP_MEMBERS_INFO_3 { lgrmi3_domainandname = username };
        return NetLocalGroupAddMembers(null, groupName, 3, ref m, 1);
    }

    private static void TryDeleteLocalUser(string username, Action<string>? log = null)
    {
        try
        {
            int rc = NetUserDel(null, username);
            // 0 = NERR_Success, 2221 = NERR_UserNotFound
            if (rc != 0 && rc != 2221)
                log?.Invoke($"Warning: NetUserDel('{username}') returned error {rc}.");
        }
        catch { }
    }

    private static string? TryResolveLocalUserSid(string username)
    {
        try { return new NTAccount(Environment.MachineName, username).Translate(typeof(SecurityIdentifier)).Value; }
        catch { return null; }
    }

    private static bool IsSafeManagedProfileSid(string sid)
    {
        if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal)) return false;
        if (sid.EndsWith("-500", StringComparison.Ordinal)
         || sid.EndsWith("-501", StringComparison.Ordinal)
         || sid.EndsWith("-503", StringComparison.Ordinal)
         || sid.EndsWith("-504", StringComparison.Ordinal))
            return false;
        uint consoleSid = WTSGetActiveConsoleSessionId();
        if (consoleSid is > 0 and < 0xFFFFFFFF && WTSQueryUserToken(consoleSid, out var tok) && tok != IntPtr.Zero)
        {
            try
            {
                using var id = new WindowsIdentity(tok);
                if (string.Equals(id.User?.Value, sid, StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch { }
            finally { CloseHandle(tok); }
        }
        return true;
    }

    private static bool ValidateLocalCredentials(string username, string password, out int win32Error)
    {
        if (LogonUserW(username, ".", password, LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out var token))
        {
            CloseHandle(token);
            win32Error = 0;
            return true;
        }
        win32Error = Marshal.GetLastWin32Error();
        // 1385 = ERROR_LOGON_TYPE_NOT_GRANTED (network logon restricted): retry with interactive logon (same as RDP).
        if (win32Error == 1385 && LogonUserW(username, ".", password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out token))
        {
            CloseHandle(token);
            win32Error = 0;
            return true;
        }
        if (win32Error == 1385) win32Error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>Validates local Windows username + password without creating anything.</summary>
    public (bool Ok, string Message) TestCredentials(string? windowsUser, string? password)
    {
        var user = windowsUser?.Trim() ?? "";
        if (user.Length == 0) return (false, "Select a Windows user first.");
        if (string.IsNullOrEmpty(password)) return (false, "Enter the Windows password first.");
        if (ValidateLocalCredentials(user, password, out int err))
            return (true, $"Credentials for '{user}' are valid.");
        return err switch
        {
            1326 => (false, $"Wrong password for '{user}'."),
            1331 => (false, $"The Windows account '{user}' is disabled."),
            1909 => (false, $"The Windows account '{user}' is locked out."),
            1327 => (false, $"Account restriction prevents '{user}' from signing in (check empty password policy)."),
            _ => (false, $"Could not sign in as '{user}' (Windows error {err})."),
        };
    }

    /// <summary>
    /// Launches an executable inside the specified Windows SessionId using a duplicated SYSTEM token
    /// (the same model SunshineService uses on Windows so DXGI/WGC capture and SendInput work across UAC).
    /// </summary>
    private static int LaunchInSessionAsSystem(int sessionId, string exePath, string arguments, string workingDirectory)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out var selfToken))
            throw new InvalidOperationException($"OpenProcessToken failed ({Marshal.GetLastWin32Error()}).");
        try
        {
            if (!DuplicateTokenEx(selfToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var dupToken))
                throw new InvalidOperationException($"DuplicateTokenEx failed ({Marshal.GetLastWin32Error()}).");
            try
            {
                int sid = sessionId;
                if (!SetTokenInformation(dupToken, TokenSessionId, ref sid, sizeof(int)))
                    throw new InvalidOperationException($"SetTokenInformation(TokenSessionId) failed ({Marshal.GetLastWin32Error()}).");

                if (!CreateEnvironmentBlock(out var envBlock, dupToken, false))
                    envBlock = IntPtr.Zero;
                try
                {
                    var si = new STARTUPINFOW
                    {
                        cb = Marshal.SizeOf<STARTUPINFOW>(),
                        lpDesktop = @"winsta0\default",
                    };
                    uint flags = CREATE_NO_WINDOW | NORMAL_PRIORITY_CLASS | (envBlock != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0);
                    var cmdLine = new StringBuilder($"\"{exePath}\" {arguments}");
                    if (!CreateProcessAsUserW(dupToken, exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                            flags, envBlock, workingDirectory, ref si, out var pi))
                        throw new InvalidOperationException($"CreateProcessAsUserW failed ({Marshal.GetLastWin32Error()}).");

                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                    return pi.dwProcessId;
                }
                finally
                {
                    if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
                }
            }
            finally { CloseHandle(dupToken); }
        }
        finally { CloseHandle(selfToken); }
    }

    // ── Win32 P/Invoke ──

    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_NORMAL_ACCOUNT = 0x0200;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const int LOGON32_LOGON_INTERACTIVE = 2;
    private const int LOGON32_LOGON_NETWORK = 3;
    private const int LOGON32_PROVIDER_DEFAULT = 0;
    private const uint TOKEN_ALL_ACCESS = 0x000F01FF;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const int SERVICE_RUNNING = 4;
    private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive = 0,
        WTSConnected = 1,
        WTSConnectQuery = 2,
        WTSShadow = 3,
        WTSDisconnected = 4,
        WTSIdle = 5,
        WTSListen = 6,
        WTSReset = 7,
        WTSDown = 8,
        WTSInit = 9,
    }

    private enum WTS_INFO_CLASS
    {
        WTSUserName = 5,
        WTSConnectState = 8,
        WTSClientDisplay = 15,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_CLIENT_DISPLAY
    {
        public uint HorizontalResolution;
        public uint VerticalResolution;
        public uint ColorDepth;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTS_SESSION_INFOW
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string? usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOCALGROUP_MEMBERS_INFO_3
    {
        public string lgrmi3_domainandname;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? servername, int level, ref USER_INFO_1 buf, out uint parm_err);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string? servername, string username);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? servername, string groupname, int level, ref LOCALGROUP_MEMBERS_INFO_3 buf, int totalentries);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUserW(string user, string domain, string password, int logonType, int logonProvider, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref int tokenInformation, int tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? appName, StringBuilder cmdLine, IntPtr procAttrs, IntPtr threadAttrs,
        bool inheritHandles, uint creationFlags, IntPtr env, string? currentDir, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION procInfo);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceW(IntPtr service, int numArgs, IntPtr argVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessionsW(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, int sessionId, WTS_INFO_CLASS wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, bool bWait);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool DeleteProfileW(string lpSidString, string? lpProfilePath, string? lpComputerName);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1? ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr pWindowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr ppAdapter);
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
        [PreserveSig] int GetDesc(IntPtr pDesc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long pUMDVersion);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }
}
