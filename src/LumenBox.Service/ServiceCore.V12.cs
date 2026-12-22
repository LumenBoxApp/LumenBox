using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumenBox.Core;
using Microsoft.Win32;

namespace LumenBox.Service;

/// <summary>
/// V12 UX &amp; diagnostic endpoints: host health check/repair and per-session Sunshine apps.json management.
/// </summary>
sealed partial class ServiceCore
{
    private const string V12LumenRdsClsid = "{7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}";
    private const uint V12ScManagerConnect = 0x0001;
    private const uint V12ServiceQueryStatus = 0x0004;
    private const uint V12ServiceStart = 0x0010;
    private const uint V12ServiceRunning = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct V12ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr V12OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr V12OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatus", SetLastError = true)]
    private static extern bool V12QueryServiceStatus(IntPtr service, out V12ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool V12StartService(IntPtr service, int numServiceArgs, IntPtr serviceArgVectors);

    [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    private static extern bool V12CloseServiceHandle(IntPtr handle);

    private async Task<PipeResponse?> HandleV12Async(PipeRequest req)
    {
        switch (req.Cmd)
        {
            case Commands.HealthCheck:
            {
                var items = await Task.Run(RunHealthCheck);
                return PipeResponse.Done(JsonSerializer.Serialize(items, Protocol.Json));
            }
            case Commands.HealthFix:
            {
                var (ok, msg) = await Task.Run(() => RunHealthFix(req.Target));
                return ok ? PipeResponse.Done(msg) : PipeResponse.Fail(msg);
            }
            case Commands.SessionApps:
            {
                var (def, fail) = User(req, allowSession: true);
                if (def is null) return fail;
                var apps = ReadSessionApps(def.Name);
                return PipeResponse.Done(JsonSerializer.Serialize(apps, Protocol.Json));
            }
            case Commands.SaveSessionApps:
            {
                var (def, fail) = User(req, allowSession: true);
                if (def is null) return fail;
                var (ok, msg) = SaveSessionApps(def.Name, req.Apps ?? []);
                return ok ? PipeResponse.Done(msg) : PipeResponse.Fail(msg);
            }
            default:
                return null;
        }
    }

    // ───────────────────────── Host Health Check & Fix ─────────────────────────

    private List<HealthItem> RunHealthCheck()
    {
        var items = new List<HealthItem>();

        // 1. TermService
        bool termRunning = IsServiceRunning("TermService");
        items.Add(new HealthItem
        {
            Id = "termservice",
            Name = "Remote Desktop Services (TermService)",
            Status = termRunning ? "ok" : "error",
            Detail = termRunning ? "Running" : "Stopped — required for Windows user sessions",
            Fixable = !termRunning,
            FixLabel = termRunning ? null : "Start",
        });

        // 2. LumenTermWrap / TermWrap
        var failedWrapper = TermSrvPatcher.GetFailedExternalWrapper();
        if (failedWrapper is not null)
        {
            items.Add(new HealthItem
            {
                Id = "termwrap",
                Name = "Concurrent Sessions (LumenTermWrap / TermWrap)",
                Status = "error",
                Detail = $"{failedWrapper} is installed, but Windows still allowed only one session on the last start: it may not support this Windows build",
                Fixable = true,
                FixLabel = "Use LumenBox's wrapper",
            });
        }
        else
        {
            var (wrapReady, wrapDetail) = InspectTermWrap();
            // Without a working LumenTermWrap.dll there is nothing "Enable" could do.
            var wrapProblem = !wrapReady ? TermSrvPatcher.GetLumenWrapperProblem() : null;
            bool canEnable = !wrapReady && wrapProblem is null;
            items.Add(new HealthItem
            {
                Id = "termwrap",
                Name = "Concurrent Sessions (LumenTermWrap / TermWrap)",
                Status = wrapReady ? "ok" : wrapProblem is null ? "warn" : "error",
                Detail = wrapProblem ?? wrapDetail,
                Fixable = canEnable,
                FixLabel = canEnable ? "Enable" : null,
            });
        }

        // 3. LumenRds.dll registration
        var (rdsStatus, rdsDetail, rdsFixable) = InspectLumenRds();
        items.Add(new HealthItem
        {
            Id = "lumenrds",
            Name = "LumenRds Display Driver",
            Status = rdsStatus,
            Detail = rdsDetail,
            Fixable = rdsFixable,
            FixLabel = rdsFixable ? "Register" : null,
        });

        // 4. ViGEmBus
        var (vigemOk, vigemDetail) = InspectVigemBus();
        items.Add(new HealthItem
        {
            Id = "vigembus",
            Name = "ViGEmBus Virtual Controllers",
            Status = vigemOk ? "ok" : "warn",
            Detail = vigemDetail,
            Fixable = false,
        });

        // 5. NVIDIA / GPU NVENC
        var (gpuStatus, gpuDetail) = InspectGpuNvenc();
        items.Add(new HealthItem
        {
            Id = "gpu",
            Name = "GPU / NVENC Hardware Encoder",
            Status = gpuStatus,
            Detail = gpuDetail,
            Fixable = false,
        });

        // 6. Voice Chat Virtual Microphone (VB-CABLE / Steam Streaming Microphone)
        var (micOk, micDetail, micFixable) = InspectVirtualMic();
        items.Add(new HealthItem
        {
            Id = "virtualmic",
            Name = "Voice Chat Virtual Microphone (VB-CABLE / Steam)",
            Status = micOk ? "ok" : "warn",
            Detail = micDetail,
            Fixable = micFixable,
            FixLabel = micFixable ? "Install" : null,
        });

        // 7. Storage free space
        items.Add(InspectStorage());

        return items;
    }

    private (bool Ok, string Message) RunHealthFix(string? target)
    {
        var t = (target ?? "all").Trim().ToLowerInvariant();
        var log = new List<string>();
        bool anyError = false;

        if (t is "termservice" or "all")
        {
            var (ok, msg) = FixTermService();
            log.Add(msg);
            if (!ok) anyError = true;
        }

        if (t is "termwrap" or "all")
        {
            var res = TermSrvPatcher.EnsureUnlocked(allowServiceRestart: true,
                replaceExternal: TermSrvPatcher.GetFailedExternalWrapper() is not null);
            log.Add(res.Message);
            if (res.Status is TermSrvStatus.Failed or TermSrvStatus.WrapperMissing)
                anyError = true;
        }

        if (t is "lumenrds" or "all")
        {
            var (ok, msg) = FixLumenRds();
            log.Add(msg);
            if (!ok) anyError = true;
        }

        if (t is "virtualmic" or "all")
        {
            var (ok, msg) = FixVirtualMic();
            log.Add(msg);
            if (!ok) anyError = true;
        }

        if (log.Count == 0)
            return (false, $"Unknown health fix target: '{target}'.");

        return (!anyError, string.Join(" ", log));
    }

    private static bool IsServiceRunning(string serviceName)
    {
        try
        {
            IntPtr scm = V12OpenSCManager(null, null, V12ScManagerConnect);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = V12OpenService(scm, serviceName, V12ServiceQueryStatus);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    return V12QueryServiceStatus(svc, out var st) && st.dwCurrentState == V12ServiceRunning;
                }
                finally { V12CloseServiceHandle(svc); }
            }
            finally { V12CloseServiceHandle(scm); }
        }
        catch { return false; }
    }

    private static (bool Ok, string Message) FixTermService()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var svcKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService", writable: true);
            if (svcKey?.GetValue("Start") is int start && start == 4)
                svcKey.SetValue("Start", 3, RegistryValueKind.DWord);

            if (IsServiceRunning("TermService"))
                return (true, "TermService is already running.");

            IntPtr scm = V12OpenSCManager(null, null, V12ScManagerConnect);
            if (scm == IntPtr.Zero)
                return (false, "Could not open Service Control Manager.");
            try
            {
                IntPtr svc = V12OpenService(scm, "TermService", V12ServiceStart | V12ServiceQueryStatus);
                if (svc == IntPtr.Zero)
                    return (false, "Could not open TermService.");
                try
                {
                    if (!V12StartService(svc, 0, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 1056) // ERROR_SERVICE_ALREADY_RUNNING
                            return (false, $"Failed to start TermService (Win32 {err}).");
                    }
                    for (int i = 0; i < 20; i++)
                    {
                        if (V12QueryServiceStatus(svc, out var st) && st.dwCurrentState == V12ServiceRunning)
                            return (true, "TermService started.");
                        Thread.Sleep(250);
                    }
                    return (false, "TermService did not reach Running state in time.");
                }
                finally { V12CloseServiceHandle(svc); }
            }
            finally { V12CloseServiceHandle(scm); }
        }
        catch (Exception ex)
        {
            return (false, "TermService repair failed: " + ex.Message);
        }
    }

    private static (bool Ready, string Detail) InspectTermWrap()
    {
        try
        {
            if (TermSrvPatcher.IsConcurrentRdpReady())
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var p = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService\Parameters");
                var raw = p?.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                var file = string.IsNullOrWhiteSpace(raw) ? "Wrapper" : Path.GetFileName(Environment.ExpandEnvironmentVariables(raw.Trim()));
                return (true, $"Active ({file})");
            }
            return (false, "Not enabled — concurrent Windows sessions may be blocked");
        }
        catch (Exception ex)
        {
            return (false, "Check failed: " + ex.Message);
        }
    }

    private static (string Status, string Detail, bool Fixable) InspectLumenRds()
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "LumenRds.dll");
        if (!File.Exists(dllPath))
            return ("warn", "LumenRds.dll not bundled (using RDP loopback fallback)", false);

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var inproc = hklm.OpenSubKey($@"SOFTWARE\Classes\CLSID\{V12LumenRdsClsid}\InprocServer32");
            var registeredPath = inproc?.GetValue(null) as string;
            bool comOk = !string.IsNullOrWhiteSpace(registeredPath)
                && registeredPath.Trim().Equals(dllPath, StringComparison.OrdinalIgnoreCase);

            using var wsKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds");
            var clsid = wsKey?.GetValue("LoadableProtocol_Object") as string;
            bool wsOk = string.Equals(clsid, V12LumenRdsClsid, StringComparison.OrdinalIgnoreCase);

            if (comOk && wsOk)
                return ("ok", SessionEngine.IsLumenRdsListening() ? "Registered and active" : "Registered, not in use (sessions start through RDP loopback)", false);

            return ("warn", "Not registered (using RDP loopback fallback)", true);
        }
        catch (Exception ex)
        {
            return ("warn", "Check failed: " + ex.Message, true);
        }
    }

    private static (bool Ok, string Message) FixLumenRds()
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "LumenRds.dll");
        if (!File.Exists(dllPath))
            return (false, "LumenRds.dll not found next to service binary.");

        try
        {
            var regsvr = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
            using var proc = Process.Start(new ProcessStartInfo(regsvr, $"/s \"{dllPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null || !proc.WaitForExit(10_000) || proc.ExitCode != 0)
                return (false, $"regsvr32 LumenRds.dll failed (exit code {(proc?.HasExited == true ? proc.ExitCode : -1)}).");

            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var wsKey = hklm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds", writable: true);
            if (wsKey is null)
                return (false, "Could not open WinStations\\LumenRds registry key.");

            wsKey.SetValue("LoadableProtocol_Object", V12LumenRdsClsid, RegistryValueKind.String);
            return (true, "LumenRds.dll registered.");
        }
        catch (Exception ex)
        {
            return (false, "LumenRds registration failed: " + ex.Message);
        }
    }

    private static (bool Ok, string Detail) InspectVigemBus()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus");
            if (key is null)
                return (false, "Not installed (virtual Xbox/DualShock controllers unavailable)");

            var start = key.GetValue("Start") as int?;
            if (start == 4)
                return (false, "Driver disabled in registry");

            return (true, "Installed");
        }
        catch (Exception ex)
        {
            return (false, "Check failed: " + ex.Message);
        }
    }

    private (string Status, string Detail) InspectGpuNvenc()
    {
        try
        {
            var adapters = _sessions.ListRenderAdapters();
            bool hasNvencDll = File.Exists(Path.Combine(Environment.SystemDirectory, "nvencodeapi64.dll"));
            var nvidia = adapters.FirstOrDefault(a => a.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

            if (nvidia is not null && hasNvencDll)
                return ("ok", $"NVENC ready ({nvidia})");
            if (nvidia is not null)
                return ("warn", $"{nvidia} found, nvencodeapi64.dll missing");
            if (adapters.Count > 0)
                return ("warn", $"No NVIDIA NVENC ({adapters[0]})");
            return ("error", "No hardware GPU render adapter detected");
        }
        catch (Exception ex)
        {
            return ("warn", "Check failed: " + ex.Message);
        }
    }

    private (bool Ok, string Detail, bool Fixable) InspectVirtualMic()
    {
        try
        {
            var found = FindActiveVirtualMicEndpoint();
            if (found is not null)
                return (true, $"Ready ({found})", false);

            var drv = FindBundledVirtualMicDriver();
            if (drv is not null)
            {
                var label = drv.Value.IsSteamMic ? "Steam Streaming Microphone" : "VB-CABLE";
                return (false, $"Not installed — install bundled {label} for client-to-host voice chat", true);
            }

            return (false, "Not installed — install VB-CABLE or Steam Streaming Microphone for voice chat", false);
        }
        catch (Exception ex)
        {
            return (false, "Check failed: " + ex.Message, false);
        }
    }

    private static string? FindActiveVirtualMicEndpoint()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var renderRoot = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render");
        using var captureRoot = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture");
        if (renderRoot is null || captureRoot is null) return null;

        bool HasActiveCapture(string match)
        {
            foreach (var id in captureRoot.GetSubKeyNames())
            {
                using var dev = captureRoot.OpenSubKey(id);
                if (dev?.GetValue("DeviceState") is not int st || st != 1) continue;
                using var props = dev.OpenSubKey("Properties");
                if (props is null) continue;
                var friendly = (props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string) ?? "";
                var desc = (props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string) ?? "";
                if ($"{desc} ({friendly})".Contains(match, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        string? cableMatch = null;
        foreach (var id in renderRoot.GetSubKeyNames())
        {
            using var dev = renderRoot.OpenSubKey(id);
            if (dev?.GetValue("DeviceState") is not int state || state != 1)
                continue;
            using var props = dev.OpenSubKey("Properties");
            if (props is null) continue;

            var friendly = (props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string) ?? "";
            var desc = (props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string) ?? "";
            var full = (props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},14") as string) ?? "";
            var combined = $"{full} {desc} ({friendly})";

            if (combined.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                && HasActiveCapture("Steam Streaming Microphone"))
                return "Steam Streaming Microphone";

            if (!desc.Contains("16 Ch", StringComparison.OrdinalIgnoreCase)
                && (combined.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase))
                && HasActiveCapture("VB-Audio Virtual Cable"))
                cableMatch ??= "VB-Audio Virtual Cable (CABLE Input / CABLE Output)";
        }
        return cableMatch;
    }

    private (string InfPath, bool IsSteamMic)? FindBundledVirtualMicDriver()
    {
        var steamCandidates = new[]
        {
            Path.Combine(settings.StorageRoot, "payload", "VirtualMicDriver", "SteamStreamingMicrophone.inf"),
            Path.Combine(AppContext.BaseDirectory, "payload", "VirtualMicDriver", "SteamStreamingMicrophone.inf"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "Steam", "drivers", "Windows10", "x64", "SteamStreamingMicrophone.inf"),
        };
        foreach (var c in steamCandidates)
        {
            if (File.Exists(c)) return (c, true);
        }

        var cableCandidates = new[]
        {
            Path.Combine(settings.StorageRoot, "payload", "VirtualAudioDriver", "vbMmeCable64_win10.inf"),
            Path.Combine(AppContext.BaseDirectory, "payload", "VirtualAudioDriver", "vbMmeCable64_win10.inf"),
        };
        foreach (var c in cableCandidates)
        {
            if (File.Exists(c)) return (c, false);
        }
        return null;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class V12MmDeviceEnumerator { }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class V12PolicyConfigClient { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IV12MmDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IV12MmDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IV12MmDevice? ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IV12MmDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IV12AudioEndpointVolume
    {
        [PreserveSig] int _0(); [PreserveSig] int _1(); [PreserveSig] int _2();
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int _7(); [PreserveSig] int _8(); [PreserveSig] int _9(); [PreserveSig] int _10();
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IV12PolicyConfig
    {
        [PreserveSig] int _0(); [PreserveSig] int _1(); [PreserveSig] int _2(); [PreserveSig] int _3();
        [PreserveSig] int _4(); [PreserveSig] int _5(); [PreserveSig] int _6(); [PreserveSig] int _7();
        [PreserveSig] int _8(); [PreserveSig] int _9();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
    }

    private static string?[] SnapshotDefaultEndpoints(int dataFlow)
    {
        var ids = new string?[3];
        try
        {
            var enumerator = (IV12MmDeviceEnumerator)new V12MmDeviceEnumerator();
            try
            {
                for (int role = 0; role < 3; role++)
                {
                    if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out var dev) == 0 && dev is not null)
                    {
                        try
                        {
                            if (dev.GetId(out var id) == 0) ids[role] = id;
                        }
                        finally { Marshal.ReleaseComObject(dev); }
                    }
                }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch { }
        return ids;
    }

    private static void RestoreDefaultEndpoints(string?[] previousIds)
    {
        try
        {
            var pc = (IV12PolicyConfig)new V12PolicyConfigClient();
            try
            {
                for (int role = 0; role < previousIds.Length; role++)
                {
                    if (!string.IsNullOrWhiteSpace(previousIds[role]))
                        pc.SetDefaultEndpoint(previousIds[role]!, role);
                }
            }
            finally { Marshal.ReleaseComObject(pc); }
        }
        catch { }
    }

    private static void EnsureVirtualMicEndpointLevels(bool isSteamMic)
    {
        string match = isSteamMic ? "Steam Streaming Microphone" : "VB-Audio Virtual Cable";
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var enumerator = (IV12MmDeviceEnumerator)new V12MmDeviceEnumerator();
        try
        {
            foreach (var (flowName, prefix) in new[] { ("Render", "{0.0.0.00000000}."), ("Capture", "{0.0.1.00000000}.") })
            {
                using var root = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flowName}");
                if (root is null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var devKey = root.OpenSubKey(sub);
                    if (devKey?.GetValue("DeviceState") is not int st || st != 1) continue;
                    using var props = devKey.OpenSubKey("Properties");
                    if (props is null) continue;
                    var friendly = (props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string) ?? "";
                    var desc = (props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string) ?? "";
                    if (!friendly.Contains(match, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!isSteamMic && flowName == "Render" && desc.Contains("16 Ch", StringComparison.OrdinalIgnoreCase)) continue;

                    if (enumerator.GetDevice(prefix + sub, out var dev) != 0 || dev is null) continue;
                    try
                    {
                        var iid = typeof(IV12AudioEndpointVolume).GUID;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out var volObj) == 0 && volObj is IV12AudioEndpointVolume vol)
                        {
                            try
                            {
                                var ctx = Guid.Empty;
                                if (vol.GetMute(out bool muted) == 0 && muted)
                                    vol.SetMute(false, ref ctx);
                                if (flowName == "Capture")
                                {
                                    // Capture endpoints can have a boost range (Steam Streaming Microphone goes up to +30 dB, and 100% means
                                    // +30 dB), which clips any normal voice. Keep the mic at unity gain (0 dB) when it is boosted or almost silent.
                                    if (vol.GetMasterVolumeLevel(out float db) == 0 && (db > 0.5f || db < -40.0f))
                                        vol.SetMasterVolumeLevel(0.0f, ref ctx);
                                }
                                else if (vol.GetMasterVolumeLevelScalar(out float lvl) == 0 && lvl < 0.99f)
                                    vol.SetMasterVolumeLevelScalar(1.0f, ref ctx);
                            }
                            finally { Marshal.ReleaseComObject(volObj); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
        }
        catch { }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private const uint V12SpdrpHardwareId = 0x00000001;
    private const uint V12DifRegisterDevice = 0x00000019;
    private const uint V12DicdGenerateId = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct V12SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription,
        IntPtr hwndParent, uint creationFlags, ref V12SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref V12SpDevInfoData deviceInfoData, uint property,
        byte[] propertyBuffer, uint propertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(
        uint installFunction, IntPtr deviceInfoSet, ref V12SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    private (bool Ok, string Message) FixVirtualMic()
    {
        if (FindActiveVirtualMicEndpoint() is { } existing)
            return (true, $"Virtual microphone already ready ({existing}).");

        var drv = FindBundledVirtualMicDriver();
        if (drv is null)
            return (false, "Bundled virtual mic driver not found in payload.");

        var (inf, isSteamMic) = drv.Value;
        var label = isSteamMic ? "Steam Streaming Microphone" : "VB-CABLE";
        try
        {
            // Snapshot host defaults so installing a virtual audio driver never hijacks the user's physical speakers or mic.
            var prevRender = SnapshotDefaultEndpoints(0);
            var prevCapture = SnapshotDefaultEndpoints(1);

            // VB-CABLE INF lacks [DeviceInstall32], so create ROOT\MEDIA\VBAudioVACWDM if absent;
            // SteamStreamingMicrophone.inf defines [DeviceInstall32] AddDevice so pnputil creates its root node itself.
            if (!isSteamMic)
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var svc = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VBAudioVACWDM");
                if (svc is null)
                {
                    var mediaGuid = new Guid("4d36e96c-e325-11ce-bfc1-08002be10318");
                    var devSet = SetupDiCreateDeviceInfoList(ref mediaGuid, IntPtr.Zero);
                    if (devSet != IntPtr.Zero && devSet != new IntPtr(-1))
                    {
                        try
                        {
                            var devData = new V12SpDevInfoData { cbSize = (uint)Marshal.SizeOf<V12SpDevInfoData>() };
                            if (SetupDiCreateDeviceInfoW(devSet, "MEDIA", ref mediaGuid, null, IntPtr.Zero, V12DicdGenerateId, ref devData))
                            {
                                var hwIdBytes = Encoding.Unicode.GetBytes("VBAudioVACWDM\0\0");
                                SetupDiSetDeviceRegistryPropertyW(devSet, ref devData, V12SpdrpHardwareId, hwIdBytes, (uint)hwIdBytes.Length);
                                SetupDiCallClassInstaller(V12DifRegisterDevice, devSet, ref devData);
                            }
                        }
                        finally { SetupDiDestroyDeviceInfoList(devSet); }
                    }
                }
            }

            var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            using var proc = Process.Start(new ProcessStartInfo(pnputil, $"/add-driver \"{inf}\" /install")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null)
                return (false, "Could not start pnputil.exe.");
            proc.WaitForExit(30_000);

            string? ready = null;
            for (int i = 0; i < 10; i++)
            {
                ready = FindActiveVirtualMicEndpoint();
                if (ready is not null) break;
                Thread.Sleep(500);
            }

            RestoreDefaultEndpoints(prevRender);
            RestoreDefaultEndpoints(prevCapture);
            if (ready is not null)
            {
                EnsureVirtualMicEndpointLevels(isSteamMic);
                return (true, $"{label} installed ({ready}).");
            }

            return proc.ExitCode is 0 or 259 or 3010
                ? (true, $"{label} driver installed. If the endpoint does not appear immediately, wait a few seconds and click Refresh.")
                : (false, $"pnputil exited with code {proc.ExitCode}.");
        }
        catch (Exception ex)
        {
            return (false, $"{label} installation failed: {ex.Message}");
        }
    }

    private HealthItem InspectStorage()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(settings.StorageRoot))!;
            var drive = new DriveInfo(root);
            double freeGb = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 1);
            double totalGb = Math.Round(drive.TotalSize / 1073741824.0, 1);
            string driveLabel = root.TrimEnd('\\');
            string status = freeGb < 10 ? "error" : freeGb < 25 ? "warn" : "ok";
            return new HealthItem
            {
                Id = "storage",
                Name = $"Storage Space ({driveLabel})",
                Status = status,
                Detail = $"{freeGb:0.0} GB free of {totalGb:0.0} GB",
                Fixable = false,
            };
        }
        catch (Exception ex)
        {
            return new HealthItem
            {
                Id = "storage",
                Name = "Storage Space",
                Status = "warn",
                Detail = "Could not read drive info: " + ex.Message,
                Fixable = false,
            };
        }
    }

    // ───────────────────────── Session Sunshine Apps ─────────────────────────

    private string SessionAppsPath(string instanceName) =>
        Path.Combine(settings.StorageRoot, "instances", instanceName, "sunshine", "apps.json");

    private List<SunshineAppEntry> ReadSessionApps(string instanceName)
    {
        var path = SessionAppsPath(instanceName);
        var list = new List<SunshineAppEntry>();
        if (!File.Exists(path)) return list;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject();
            if (root?["apps"] is not JsonArray arr) return list;

            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var name = JsonText(obj["name"])?.Trim();
                if (string.IsNullOrEmpty(name)) continue;

                list.Add(new SunshineAppEntry
                {
                    Name = name,
                    Cmd = JsonText(obj["cmd"]),
                    WorkingDir = JsonText(obj["working-dir"]),
                    ImagePath = JsonText(obj["image-path"]),
                    Elevated = string.Equals(JsonText(obj["elevated"]), "true", StringComparison.OrdinalIgnoreCase),
                });
            }
        }
        catch { }

        return list;
    }

    /// <summary>A simple JSON value as text: Sunshine accepts and writes booleans and numbers as strings too ("elevated": "true").</summary>
    private static string? JsonText(JsonNode? node) => node is JsonValue v ? v.ToString() : null;

    private (bool Ok, string Message) SaveSessionApps(string instanceName, List<SunshineAppEntry> entries)
    {
        var path = SessionAppsPath(instanceName);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        // Clean & validate entries while preserving existing extra properties per app name.
        var cleaned = new List<SunshineAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var name = e.Name?.Trim() ?? "";
            if (name.Length == 0 || name.Length > 80 || name.Any(char.IsControl))
                return (false, "Each app must have a valid name (1-80 characters).");
            if (!seen.Add(name))
                return (false, $"Duplicate app name '{name}'.");

            cleaned.Add(new SunshineAppEntry
            {
                Name = name,
                Cmd = string.IsNullOrWhiteSpace(e.Cmd) ? null : e.Cmd.Trim(),
                WorkingDir = string.IsNullOrWhiteSpace(e.WorkingDir) ? null : e.WorkingDir.Trim(),
                ImagePath = string.IsNullOrWhiteSpace(e.ImagePath) ? null : e.ImagePath.Trim(),
                Elevated = e.Elevated,
            });
        }

        if (cleaned.Count == 0)
            return (false, "At least one app (e.g. Desktop) must remain in apps.json.");

        JsonObject root;
        var existingByName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject() ?? new JsonObject()
                : new JsonObject();

            if (root["apps"] is JsonArray oldArr)
            {
                foreach (var n in oldArr)
                {
                    if (n is JsonObject o && JsonText(o["name"]) is { Length: > 0 } nm)
                        existingByName.TryAdd(nm.Trim(), o);
                }
            }
        }
        catch
        {
            root = new JsonObject();
        }

        if (root["env"] is null)
            root["env"] = new JsonObject();

        var newApps = new JsonArray();
        foreach (var e in cleaned)
        {
            JsonObject obj = existingByName.TryGetValue(e.Name, out var prev)
                ? (JsonObject)prev.DeepClone()
                : new JsonObject();

            obj["name"] = e.Name;
            if (e.Cmd is not null) obj["cmd"] = e.Cmd; else obj.Remove("cmd");
            if (e.WorkingDir is not null) obj["working-dir"] = e.WorkingDir; else obj.Remove("working-dir");
            if (e.ImagePath is not null) obj["image-path"] = e.ImagePath; else obj.Remove("image-path");
            if (e.Elevated) obj["elevated"] = true; else obj.Remove("elevated");

            newApps.Add(obj);
        }

        root["apps"] = newApps;

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);

        return (true, $"Saved {cleaned.Count} Sunshine app(s) for '{instanceName}'.");
    }
}
