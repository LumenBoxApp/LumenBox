using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LumenBox.Service;

internal enum TermSrvStatus
{
    AlreadyUnlockedExternal,
    AlreadyUnlockedLumenBox,
    Unlocked,
    WrapperMissing,
    Failed
}

internal sealed record TermSrvResult(TermSrvStatus Status, string Message, bool ServiceRestarted);

/// <summary>
/// Automatically enables concurrent Windows user sessions on Windows 10/11 Home &amp; Pro
/// by configuring TermService to load LumenTermWrap.dll (an in-memory SLPolicy/IAT wrapper)
/// without modifying System32\termsrv.dll on disk and without adding any Defender exclusions.
/// Respects any existing external wrapper (e.g. TermWrap.dll, rdpwrap.dll) already configured.
/// </summary>
internal static class TermSrvPatcher
{
    private const string TermServiceKeyPath = @"SYSTEM\CurrentControlSet\Services\TermService";
    private const string TermServiceParamsKeyPath = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string TerminalServerKeyPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string RdpTcpKeyPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string WrapperDllName = "LumenTermWrap.dll";
    private const string BackupValueName = "LumenBoxOriginalServiceDll";
    private const string FailedWrapperValueName = "LumenBoxFailedWrapper";
    private const string RemoteDesktopWasOffValueName = "LumenBoxRemoteDesktopWasOff";
    private const string DefaultTermSrvDll = @"%SystemRoot%\System32\termsrv.dll";

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_RUNNING = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceW(IntPtr service, int numServiceArgs, IntPtr serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>
    /// Returns true if TermService\Parameters\ServiceDll points to an existing wrapper DLL (not raw termsrv.dll) and,
    /// when it is LumenTermWrap.dll, it can unlock this PC's termsrv.dll.
    /// </summary>
    public static bool IsConcurrentRdpReady()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var p = hklm.OpenSubKey(TermServiceParamsKeyPath);
            var raw = p?.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
            var file = Path.GetFileName(expanded);
            if (file.Equals("termsrv.dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(expanded)) return false;
            return !file.Equals(WrapperDllName, StringComparison.OrdinalIgnoreCase) || GetLumenWrapperProblem() is null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Why LumenTermWrap.dll can't allow concurrent sessions on this PC (missing file, or a termsrv.dll it doesn't
    /// recognize), or null if it can. The DLL answers for itself: it runs its own search on termsrv.dll without
    /// loading it as code or changing anything.
    /// </summary>
    public static string? GetLumenWrapperProblem()
    {
        var wrapperPath = Path.Combine(AppContext.BaseDirectory, WrapperDllName);
        if (!File.Exists(wrapperPath))
            return $"{WrapperDllName} is missing from the LumenBox folder. An antivirus may have removed it: check its protection history and install LumenBox again.";

        IntPtr module = IntPtr.Zero;
        try
        {
            module = NativeLibrary.Load(wrapperPath);
            if (!NativeLibrary.TryGetExport(module, "LumenTermWrapProbe", out var export)) return null;
            var flags = Marshal.GetDelegateForFunctionPointer<ProbeDelegate>(export)(null);
            const uint fileRead = 1, sessionLimitFound = 2;
            if ((flags & fileRead) == 0 || (flags & sessionLimitFound) != 0) return null;
            return $"{WrapperDllName} doesn't support this version of Windows yet (build {Environment.OSVersion.Version.Build}, termsrv.dll {GetTermSrvVersion()}), so Windows allows only one session. Please report it on GitHub with those numbers.";
        }
        catch (Exception ex)
        {
            return $"{WrapperDllName} could not be loaded: {ex.Message}";
        }
        finally
        {
            // Don't keep the file in use: an update has to be able to replace it.
            if (module != IntPtr.Zero) NativeLibrary.Free(module);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate uint ProbeDelegate(string? path);

    private static string GetTermSrvVersion()
    {
        try
        {
            var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "termsrv.dll"));
            return $"{v.FileBuildPart}.{v.FilePrivatePart}";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>File name of the external wrapper TermService is configured with (TermWrap.dll, rdpwrap.dll...), or null.</summary>
    public static string? GetExternalWrapperFile()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var p = hklm.OpenSubKey(TermServiceParamsKeyPath);
            var raw = p?.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
            var file = Path.GetFileName(expanded);
            if (file.Equals("termsrv.dll", StringComparison.OrdinalIgnoreCase) || file.Equals(WrapperDllName, StringComparison.OrdinalIgnoreCase))
                return null;
            return File.Exists(expanded) ? file : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Records that Windows still allowed only one session while the current external wrapper was configured
    /// (a Windows user's session was logged off before it became active). Health then offers LumenTermWrap instead,
    /// and the installer stops respecting that wrapper.
    /// </summary>
    public static void MarkExternalWrapperFailed(string wrapperFile, Action<string>? log = null)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var p = hklm.OpenSubKey(TermServiceParamsKeyPath, writable: true);
            if (p is null) return;
            p.SetValue(FailedWrapperValueName, wrapperFile, RegistryValueKind.String);
            log?.Invoke($"Windows still allows only one session with {wrapperFile}; it may not support this Windows build.");
        }
        catch { }
    }

    /// <summary>Clears the failed-wrapper mark (a session became active, so concurrent sessions work).</summary>
    public static void ClearExternalWrapperFailed()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var p = hklm.OpenSubKey(TermServiceParamsKeyPath, writable: true);
            if (p?.GetValue(FailedWrapperValueName) is not null)
                p.DeleteValue(FailedWrapperValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    /// <summary>The external wrapper currently configured, if it was marked as not working; otherwise null.</summary>
    public static string? GetFailedExternalWrapper()
    {
        var current = GetExternalWrapperFile();
        if (current is null) return null;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var p = hklm.OpenSubKey(TermServiceParamsKeyPath);
            var failed = p?.GetValue(FailedWrapperValueName) as string;
            return failed is not null && failed.Equals(current, StringComparison.OrdinalIgnoreCase) ? current : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Ensures TermService is unlocked for concurrent sessions on Windows 10/11 Home &amp; Pro.
    /// Leaves existing external wrappers (TermWrap/RDPWrap) untouched, unless <paramref name="replaceExternal"/> is set:
    /// then LumenTermWrap.dll takes its place and Windows' own termsrv.dll becomes the value restored on uninstall.
    /// </summary>
    public static TermSrvResult EnsureUnlocked(Action<string>? log = null, bool allowServiceRestart = true, bool replaceExternal = false)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var paramsKey = hklm.CreateSubKey(TermServiceParamsKeyPath, writable: true);
            if (paramsKey is null)
                return new TermSrvResult(TermSrvStatus.Failed, "Could not open TermService\\Parameters registry key.", false);

            var currentRaw = paramsKey.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            var currentExpanded = string.IsNullOrWhiteSpace(currentRaw)
                ? string.Empty
                : Environment.ExpandEnvironmentVariables(currentRaw.Trim());
            var currentFile = string.IsNullOrWhiteSpace(currentExpanded) ? string.Empty : Path.GetFileName(currentExpanded);

            // Respect any existing external wrapper (e.g. Duo's TermWrap.dll or RDPWrap's rdpwrap.dll).
            bool externalActive = !string.IsNullOrEmpty(currentFile)
                && !currentFile.Equals("termsrv.dll", StringComparison.OrdinalIgnoreCase)
                && !currentFile.Equals(WrapperDllName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(currentExpanded);
            if (externalActive && !replaceExternal)
            {
                EnsureTermServiceNotDisabled(hklm, log);
                EnsureRdpRegistrySettings(hklm, log);
                return new TermSrvResult(
                    TermSrvStatus.AlreadyUnlockedExternal,
                    $"External TermService wrapper is already active ({currentFile}).",
                    false);
            }

            var wrapperPath = Path.Combine(AppContext.BaseDirectory, WrapperDllName);
            if (!File.Exists(wrapperPath))
            {
                return new TermSrvResult(
                    TermSrvStatus.WrapperMissing,
                    $"{WrapperDllName} was not found at '{wrapperPath}'.",
                    false);
            }

            EnsureTermServiceNotDisabled(hklm, log);
            EnsureRdpRegistrySettings(hklm, log);

            var unloadOnStop = paramsKey.GetValue("ServiceDllUnloadOnStop");
            bool alreadyConfigured = currentExpanded.Equals(wrapperPath, StringComparison.OrdinalIgnoreCase)
                && unloadOnStop is int u && u == 1;

            if (alreadyConfigured)
            {
                return new TermSrvResult(
                    TermSrvStatus.AlreadyUnlockedLumenBox,
                    "LumenTermWrap.dll is already configured for TermService.",
                    false);
            }

            // Preserve original ServiceDll (if not already backed up) so Uninstall can restore it cleanly.
            // A replaced external wrapper didn't work, so Windows' own DLL is what uninstalling should bring back.
            if (externalActive)
            {
                paramsKey.SetValue(BackupValueName, DefaultTermSrvDll, RegistryValueKind.ExpandString);
                paramsKey.DeleteValue(FailedWrapperValueName, throwOnMissingValue: false);
                log?.Invoke($"Replacing the external TermService wrapper {currentFile} with {WrapperDllName}.");
            }
            else if (paramsKey.GetValue(BackupValueName) is null)
            {
                var backupVal = string.IsNullOrWhiteSpace(currentRaw) ||
                    currentFile.Equals(WrapperDllName, StringComparison.OrdinalIgnoreCase)
                    ? DefaultTermSrvDll
                    : currentRaw.Trim();
                paramsKey.SetValue(BackupValueName, backupVal, RegistryValueKind.ExpandString);
            }

            paramsKey.SetValue("ServiceDll", wrapperPath, RegistryValueKind.ExpandString);
            paramsKey.SetValue("ServiceDllUnloadOnStop", 1, RegistryValueKind.DWord);
            log?.Invoke($"Configured TermService\\Parameters\\ServiceDll -> {wrapperPath}");

            bool restarted = false;
            if (allowServiceRestart && IsTermServiceRunning())
            {
                log?.Invoke("Restarting TermService to load LumenTermWrap.dll...");
                restarted = RestartTermService(log);
            }

            return new TermSrvResult(
                TermSrvStatus.Unlocked,
                "Enabled concurrent Windows sessions via LumenTermWrap.dll.",
                restarted);
        }
        catch (Exception ex)
        {
            return new TermSrvResult(TermSrvStatus.Failed, "Failed to configure TermService: " + ex.Message, false);
        }
    }

    /// <summary>Restores the original ServiceDll if LumenTermWrap.dll is currently configured.</summary>
    public static bool Restore(Action<string>? log = null)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var paramsKey = hklm.OpenSubKey(TermServiceParamsKeyPath, writable: true);
            if (paramsKey is null) return false;

            var currentRaw = paramsKey.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            var currentFile = string.IsNullOrWhiteSpace(currentRaw)
                ? string.Empty
                : Path.GetFileName(Environment.ExpandEnvironmentVariables(currentRaw.Trim()));

            if (!currentFile.Equals(WrapperDllName, StringComparison.OrdinalIgnoreCase))
                return false;

            var backup = paramsKey.GetValue(BackupValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            var target = string.IsNullOrWhiteSpace(backup) ? DefaultTermSrvDll : backup.Trim();

            paramsKey.SetValue("ServiceDll", target, RegistryValueKind.ExpandString);
            paramsKey.DeleteValue(BackupValueName, throwOnMissingValue: false);
            log?.Invoke($"Restored TermService\\Parameters\\ServiceDll -> {target}");

            if (IsTermServiceRunning())
                RestartTermService(log);

            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("Warning: failed to restore TermService ServiceDll: " + ex.Message);
            return false;
        }
    }

    private static void EnsureTermServiceNotDisabled(RegistryKey hklm, Action<string>? log)
    {
        using var svcKey = hklm.OpenSubKey(TermServiceKeyPath, writable: true);
        if (svcKey is null) return;
        if (svcKey.GetValue("Start") is int start && start == 4)
        {
            // 3 = Manual (DemandStart). EnsureTermServiceRunning starts it when needed.
            svcKey.SetValue("Start", 3, RegistryValueKind.DWord);
            log?.Invoke("Changed TermService StartType from Disabled to Manual.");
        }
    }

    /// <summary>Call before allowing Remote Desktop connections: if they were off, uninstalling turns them off again (Setup-LumenBox.ps1).</summary>
    public static void RememberRemoteDesktopWasOff(RegistryKey hklm, RegistryKey terminalServer)
    {
        if (terminalServer.GetValue("fDenyTSConnections") is not int deny || deny == 0) return;
        using var paramsKey = hklm.CreateSubKey(TermServiceParamsKeyPath, writable: true);
        paramsKey?.SetValue(RemoteDesktopWasOffValueName, 1, RegistryValueKind.DWord);
    }

    private static void EnsureRdpRegistrySettings(RegistryKey hklm, Action<string>? log)
    {
        using (var ts = hklm.OpenSubKey(TerminalServerKeyPath, writable: true))
        {
            if (ts is not null)
            {
                RememberRemoteDesktopWasOff(hklm, ts);
                ts.SetValue("fDenyTSConnections", 0, RegistryValueKind.DWord);
                ts.SetValue("fSingleSessionPerUser", 0, RegistryValueKind.DWord);
            }
        }

        // Windows 10/11 Home may lack or disable WinStations\RDP-Tcp; ensure it exists and is enabled.
        using var rdpTcp = hklm.CreateSubKey(RdpTcpKeyPath, writable: true);
        if (rdpTcp is not null)
        {
            rdpTcp.SetValue("fEnableWinStation", 1, RegistryValueKind.DWord);
            if (rdpTcp.GetValue("PortNumber") is null)
                rdpTcp.SetValue("PortNumber", 3389, RegistryValueKind.DWord);
            if (rdpTcp.GetValue("MaxInstanceCount") is not int maxInst || (uint)maxInst < 2)
                rdpTcp.SetValue("MaxInstanceCount", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            if (rdpTcp.GetValue("SecurityLayer") is null)
                rdpTcp.SetValue("SecurityLayer", 1, RegistryValueKind.DWord);
            if (rdpTcp.GetValue("UserAuthentication") is null)
                rdpTcp.SetValue("UserAuthentication", 0, RegistryValueKind.DWord);
        }
        else
        {
            log?.Invoke("Warning: could not open or create WinStations\\RDP-Tcp.");
        }
    }

    private static bool IsTermServiceRunning()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, "TermService", SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;
            try
            {
                return QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static bool RestartTermService(Action<string>? log)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, "TermService", SERVICE_QUERY_STATUS | SERVICE_STOP | SERVICE_START);
            if (svc == IntPtr.Zero)
            {
                log?.Invoke($"Warning: could not open TermService for restart (Win32 error {Marshal.GetLastWin32Error()}).");
                return false;
            }
            try
            {
                if (QueryServiceStatus(svc, out var st) && st.dwCurrentState != SERVICE_STOPPED)
                {
                    ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    var stopDeadline = Environment.TickCount64 + 15_000;
                    while (Environment.TickCount64 < stopDeadline)
                    {
                        Thread.Sleep(250);
                        if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_STOPPED)
                            break;
                    }
                    if (st.dwCurrentState != SERVICE_STOPPED)
                    {
                        log?.Invoke("Warning: TermService did not stop within 15 s.");
                        return false;
                    }
                }

                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                    {
                        log?.Invoke($"Warning: StartService(TermService) failed (Win32 error {err}).");
                        return false;
                    }
                }

                var startDeadline = Environment.TickCount64 + 15_000;
                while (Environment.TickCount64 < startDeadline)
                {
                    Thread.Sleep(250);
                    if (QueryServiceStatus(svc, out var runSt) && runSt.dwCurrentState == SERVICE_RUNNING)
                        return true;
                }
                log?.Invoke("Warning: TermService did not reach Running state within 15 s.");
                return false;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}
