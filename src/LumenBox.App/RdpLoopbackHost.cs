using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace LumenBox.App;

/// <summary>
/// Headless RDP loopback client launched inside a user session via asInvoker LumenBox.exe:
///   LumenBox.exe --rdp-loopback &lt;instanceName&gt; &lt;pipeName&gt;
/// Connects once to the ACL-protected named pipe created by LumenBox.Service, reads server/user/password
/// (never passed on the command line, environment, or disk), streams connection/disconnection diagnostics
/// back over the pipe, and hosts mstscax.dll inside a 0%-opacity offscreen ATL window until disconnected
/// or until the service closes the control pipe.
/// </summary>
static class RdpLoopbackHost
{
    // All NotSafeForScripting CLSIDs so ClearTextPassword and IMsRdpClientNonScriptable* work cleanly.
    private static readonly (string Name, string Clsid)[] RdpClsids =
    [
        ("MsRdpClient10NotSafeForScripting", "{A0C63C30-F08D-4AB4-907C-34905D770C7D}"),
        ("MsRdpClient9NotSafeForScripting",  "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}"),
        ("MsRdpClient8NotSafeForScripting",  "{A3BC03A0-041D-42E3-AD22-882B7865C9C5}"),
        ("MsRdpClient7NotSafeForScripting",  "{54D38BF7-B1EF-4479-9674-1BD6EA465258}"),
    ];

    public static int Run(string instanceName, string pipeName)
    {
        if (string.IsNullOrWhiteSpace(instanceName) || string.IsNullOrWhiteSpace(pipeName))
            return 2;

        // Ensure Win32 display queries and mstscax.dll see real physical pixels rather than DPI-virtualized coordinates.
        TryEnablePerMonitorDpiV2();

        NamedPipeClientStream? pipe = null;
        StreamReader? reader = null;
        StreamWriter? writer = null;
        try
        {
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { pipe.Connect(10_000); }
            catch { return 3; }

            reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            var writeGate = new object();
            int pipeClosed = 0;
            bool IsPipeClosed() => Volatile.Read(ref pipeClosed) != 0 || !pipe.IsConnected;
            void SendLog(string msg)
            {
                lock (writeGate)
                {
                    if (Volatile.Read(ref pipeClosed) != 0 || !pipe.IsConnected) return;
                    try { writer.WriteLine(msg); }
                    catch { Volatile.Write(ref pipeClosed, 1); }
                }
            }

            string? server, user, password, sizeLine = null;
            try
            {
                server = reader.ReadLine()?.Trim();
                user = reader.ReadLine()?.Trim();
                password = reader.ReadLine();
                sizeLine = reader.ReadLine()?.Trim();
            }
            catch (Exception ex)
            {
                SendLog("ERROR: Failed reading parameters from control pipe: " + ex.Message);
                return 2;
            }

            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(user) || password is null)
            {
                SendLog("ERROR: Incomplete RDP loopback parameters.");
                return 2;
            }

            int width = 1920, height = 1080;
            int? explicitScale = null;
            var sizeTokens = (sizeLine ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var dimToken = sizeTokens.Length > 0 ? sizeTokens[0] : "auto";
            if (sizeTokens.Length > 1 && int.TryParse(sizeTokens[1], out int parsedScale) && parsedScale is >= 100 and <= 500)
                explicitScale = parsedScale;

            if (string.IsNullOrEmpty(dimToken) || dimToken.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetPrimaryDisplaySize(out int dw, out int dh))
                {
                    width = Math.Clamp(dw & ~1, 1280, 3840);
                    height = Math.Clamp(dh & ~1, 720, 2160);
                }
            }
            else
            {
                var parts = dimToken.Split('x', 'X');
                if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h)
                    && w is >= 800 and <= 7680 && h is >= 600 and <= 4320)
                {
                    width = w & ~1;
                    height = h & ~1;
                }
            }

            int scale = explicitScale ?? DefaultScaleForResolution(width, height);

            int currentSessionId = Process.GetCurrentProcess().SessionId;
            SendLog($"Helper running in session {currentSessionId} as '{Environment.UserName}' ({width}x{height} @ {scale}%).");
            SendLog($"DISPLAY:{width}x{height}@{scale}");
            if (IsPipeClosed()) return 0;

            int exitCode = 0;
            var sta = new Thread(() =>
            {
                try { exitCode = RunSta(server, user, password, width, height, scale, reader, IsPipeClosed, SendLog); }
                catch (Exception ex)
                {
                    SendLog($"ERROR: Unhandled RDP host exception: {ex.GetType().Name}: {ex.Message}");
                    exitCode = 1;
                }
            })
            {
                IsBackground = false,
                Name = "RdpLoopbackSta",
            };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            return exitCode;
        }
        finally
        {
            // Dispose pipe first to unblock any pending I/O, then tear down reader/writer safely.
            try { pipe?.Dispose(); } catch { }
            try { writer?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
        }
    }

    private static int RunSta(string server, string user, string password, int width, int height, int scale, StreamReader pipeReader, Func<bool> isPipeClosed, Action<string> log)
    {
        if (isPipeClosed()) return 0;
        int oleHr = OleInitialize(IntPtr.Zero);
        if (oleHr < 0)
        {
            log($"ERROR: OleInitialize failed (0x{oleHr:X8}).");
            return 1;
        }
        try { return RunStaCore(server, user, password, width, height, scale, pipeReader, isPipeClosed, log); }
        finally { OleUninitialize(); }
    }

    private static int RunStaCore(string server, string user, string password, int width, int height, int scale, StreamReader pipeReader, Func<bool> isPipeClosed, Action<string> log)
    {
        if (isPipeClosed()) return 0;
        if (!AtlAxWinInit())
        {
            log("ERROR: AtlAxWinInit failed.");
            return 1;
        }

        IntPtr hwnd = IntPtr.Zero;
        object? rdp = null;
        string? createdControlName = null;

        foreach (var (controlName, clsid) in RdpClsids)
        {
            // WS_POPUP + layered 0% opacity + click-through + offscreen toolwindow:
            // stays completely invisible (no taskbar button, no Alt-Tab entry, no focus steal)
            // while remaining "visible" to mstscax so in-place activation and WDDM output stay active.
            hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_LAYERED,
                "AtlAxWin",
                clsid,
                WS_POPUP,
                -32000, -32000, 64, 64,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero) continue;

            SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);

            if (AtlAxGetControl(hwnd, out var unk) == 0 && unk != IntPtr.Zero)
            {
                try { rdp = Marshal.GetObjectForIUnknown(unk); }
                finally { Marshal.Release(unk); }
                if (rdp is not null)
                {
                    createdControlName = controlName;
                    break;
                }
            }
            DestroyWindow(hwnd);
            hwnd = IntPtr.Zero;
        }

        if (hwnd == IntPtr.Zero || rdp is null)
        {
            log("ERROR: Could not create Windows RDP ActiveX control (mstscax.dll).");
            return 1;
        }

        log($"Created RDP control ({createdControlName}).");

        IConnectionPoint? eventPoint = null;
        int eventCookie = 0;
        object? adv = null;
        object? sec = null;
        RdpEventSink? sink = null;
        LoopbackAudioMuter? audioMuter = null;
        using var pipeWatchCts = new CancellationTokenSource();
        Task? pipeWatchTask = null;
        var shutdownRequested = 0;
        var quitPosted = 0;
        var disconnectExitCode = 0;
        var resizeLock = new object();
        (int Width, int Height, int Scale)? pendingResize = null;
        uint staThreadId = GetCurrentThreadId();

        void RequestQuit(int code)
        {
            if (code != 0) Interlocked.CompareExchange(ref disconnectExitCode, code, 0);
            if (Interlocked.Exchange(ref quitPosted, 1) == 0)
                PostThreadMessageW(staThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        try
        {
            var t = rdp.GetType();
            SetProp(rdp, t, "Server", server, log);
            SetProp(rdp, t, "UserName", user, log);
            SetProp(rdp, t, "Domain", ".", log);
            SetProp(rdp, t, "DesktopWidth", width, log);
            SetProp(rdp, t, "DesktopHeight", height, log);
            SetProp(rdp, t, "ColorDepth", 32, log);

            // Configure AdvancedSettings (prefer highest interface; AdvancedSettings9 = IMsRdpClientAdvancedSettings8).
            adv = GetProp(rdp, t, "AdvancedSettings9")
               ?? GetProp(rdp, t, "AdvancedSettings8")
               ?? GetProp(rdp, t, "AdvancedSettings7")
               ?? GetProp(rdp, t, "AdvancedSettings2");
            if (adv is not null)
            {
                var ta = adv.GetType();
                SetProp(adv, ta, "ClearTextPassword", password, log, isSecret: true);
                SetProp(adv, ta, "RDPPort", 3389, log);
                SetProp(adv, ta, "AuthenticationLevel", (uint)0, log);
                SetProp(adv, ta, "EnableCredSspSupport", true, log);
                SetProp(adv, ta, "NegotiateSecurityLayer", true, log);
                // AudioRedirectionMode: 0 = bring to client, 1 = leave at remote computer, 2 = do not play.
                // Mode 1 steals/mutes the host PC's physical audio devices on Windows 11; Mode 2 disables session audio completely.
                // Use Mode 0 so TermService creates a per-session isolated "Remote Audio" endpoint for Sunshine to capture,
                // while LoopbackAudioMuter mutes ONLY this helper process's own WASAPI playback session on the host.
                SetProp(adv, ta, "AudioRedirectionMode", 0, log);
                SetProp(adv, ta, "AudioCaptureRedirectionMode", false, log);
                SetProp(adv, ta, "DisplayConnectionBar", false, log);
                SetProp(adv, ta, "GrabFocusOnConnect", false, log);
                SetProp(adv, ta, "SmartSizing", false, log);
                // Enable enhanced graphics (0x10), ClearType font smoothing (0x80), and desktop composition (0x100)
                // for razor-sharp text, and disable RDP wire compression on loopback.
                SetProp(adv, ta, "PerformanceFlags", 0x00000190, log);
                SetProp(adv, ta, "Compress", 0, log);
                SetProp(adv, ta, "RedirectDrives", false, log);
                SetProp(adv, ta, "RedirectPrinters", false, log);
                SetProp(adv, ta, "RedirectPorts", false, log);
                SetProp(adv, ta, "RedirectSmartCards", false, log);
                SetProp(adv, ta, "RedirectClipboard", false, log);
                SetProp(adv, ta, "RedirectDevices", false, log);
                SetProp(adv, ta, "RedirectPOSDevices", false, log);
                SetProp(adv, ta, "RedirectDirectX", false, log);
                SetProp(adv, ta, "EnableAutoReconnect", true, log);
                SetProp(adv, ta, "MaxReconnectAttempts", 20, log);
            }
            else
            {
                log("WARN: AdvancedSettings interface unavailable on RDP control.");
            }

            // Also configure SecuredSettings AudioRedirectionMode = 0 (per-session Remote Audio endpoint; muted locally per-PID).
            sec = GetProp(rdp, t, "SecuredSettings3")
               ?? GetProp(rdp, t, "SecuredSettings2")
               ?? GetProp(rdp, t, "SecuredSettings");
            if (sec is not null)
                SetProp(sec, sec.GetType(), "AudioRedirectionMode", 0, log);

            audioMuter = new LoopbackAudioMuter(log);

            // Configure non-scriptable COM interface (IUnknown vtable) to suppress all modal popups
            // and provide ClearTextPassword directly to CredSSP/NLA.
            ConfigureNonScriptable(rdp, password, log);

            // Disable client-side hardware acceleration in the hidden loopback viewer so it uses minimal GPU/VRAM
            // and works cleanly even in Session 0 fallback; remote session WDDM is controlled by host registry.
            if (rdp is IMsRdpExtendedSettings extSettings)
            {
                try
                {
                    object disableHw = false;
                    int hr = extSettings.put_Property("EnableHardwareMode", ref disableHw);
                    if (hr < 0) log($"Note: EnableHardwareMode=false returned 0x{hr:X8}.");
                    object deskScale = (uint)Math.Clamp(scale, 100, 500);
                    int hrDesk = extSettings.put_Property("DesktopScaleFactor", ref deskScale);
                    if (hrDesk < 0) log($"Note: DesktopScaleFactor={scale} returned 0x{hrDesk:X8}.");
                    object devScale = (uint)100;
                    int hrDev = extSettings.put_Property("DeviceScaleFactor", ref devScale);
                    if (hrDev < 0) log($"Note: DeviceScaleFactor=100 returned 0x{hrDev:X8}.");
                }
                catch (Exception ex)
                {
                    log($"Note: Could not set EnableHardwareMode: {ex.Message}");
                }
            }

            // Hook IMsTscAxEvents via IConnectionPointContainer to observe connect/login/disconnect/errors in real time.
            sink = new RdpEventSink(
                rdp, t, log,
                isShuttingDown: () => Volatile.Read(ref shutdownRequested) != 0 || isPipeClosed(),
                onConnected: () => audioMuter.RequestMute(),
                onTerminalDisconnect: code => RequestQuit(code));
            if (rdp is IConnectionPointContainer cpc)
            {
                Guid eventsIid = typeof(IMsTscAxEvents).GUID;
                try
                {
                    cpc.FindConnectionPoint(ref eventsIid, out eventPoint);
                    eventPoint?.Advise(sink, out eventCookie);
                }
                catch (Exception ex)
                {
                    log($"WARN: Could not attach IMsTscAxEvents sink: {ex.Message}");
                }
            }

            // Watch the control pipe: handle live RESIZE commands and quit cleanly when the service closes the pipe.
            var watchToken = pipeWatchCts.Token;
            pipeWatchTask = Task.Run(async () =>
            {
                try
                {
                    while (!watchToken.IsCancellationRequested)
                    {
                        var cmdLine = await pipeReader.ReadLineAsync(watchToken).ConfigureAwait(false);
                        if (cmdLine is null) break;
                        if (cmdLine.StartsWith("RESIZE ", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = cmdLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 3
                                && int.TryParse(parts[1], out int rw)
                                && int.TryParse(parts[2], out int rh))
                            {
                                int rscale = parts.Length >= 4 && int.TryParse(parts[3], out int sc)
                                    ? Math.Clamp(sc, 100, 500)
                                    : 100;
                                lock (resizeLock) pendingResize = (rw, rh, rscale);
                                PostThreadMessageW(staThreadId, WM_APP_RESIZE, IntPtr.Zero, IntPtr.Zero);
                            }
                            else
                            {
                                log("RESIZE_FAIL:Invalid resize parameters.");
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (watchToken.IsCancellationRequested)
                {
                    return;
                }
                catch { }
                if (!watchToken.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref shutdownRequested, 1);
                    RequestQuit(0);
                }
            });

            if (Volatile.Read(ref shutdownRequested) == 0 && !isPipeClosed())
            {
                log($"Connecting to {server}:3389 as '{user}'...");
                try
                {
                    t.InvokeMember("Connect", BindingFlags.InvokeMethod, null, rdp, null);
                }
                catch (Exception ex) when (Volatile.Read(ref shutdownRequested) != 0 || isPipeClosed())
                {
                    log($"Connect interrupted by control-pipe shutdown: {ex.GetType().Name}");
                }
            }
            else
            {
                Interlocked.Exchange(ref shutdownRequested, 1);
            }

            if (Volatile.Read(ref quitPosted) == 0 && Volatile.Read(ref shutdownRequested) == 0 && !isPipeClosed())
            {
                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    // Handle console session logoff or external WM_CLOSE cleanly so the loop never hangs.
                    if (msg.message == WM_ENDSESSION && msg.wParam != IntPtr.Zero)
                    {
                        log("Console session ending; disconnecting RDP loopback.");
                        Interlocked.Exchange(ref shutdownRequested, 1);
                        break;
                    }
                    if (msg.hwnd == hwnd && msg.message == WM_CLOSE)
                    {
                        Interlocked.Exchange(ref shutdownRequested, 1);
                        break;
                    }
                    if (msg.message == WM_APP_RESIZE)
                    {
                        (int Width, int Height, int Scale)? req;
                        lock (resizeLock)
                        {
                            req = pendingResize;
                            pendingResize = null;
                        }
                        if (req is { } r)
                            ApplyDynamicResize(rdp, t, r.Width, r.Height, r.Scale, () => Volatile.Read(ref shutdownRequested) != 0, log);
                        continue;
                    }
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                    if (hwnd != IntPtr.Zero && !IsWindow(hwnd))
                    {
                        hwnd = IntPtr.Zero;
                        break;
                    }
                }
            }

            try
            {
                if (Volatile.Read(ref shutdownRequested) != 0 && hwnd != IntPtr.Zero && IsWindow(hwnd))
                    t.InvokeMember("Disconnect", BindingFlags.InvokeMethod, null, rdp, null);
            }
            catch { }

            return Volatile.Read(ref disconnectExitCode);
        }
        finally
        {
            sink?.MarkDisposing();
            try { audioMuter?.Dispose(); } catch { }
            try { pipeWatchCts.Cancel(); } catch { }
            if (pipeWatchTask is not null)
            {
                try { pipeWatchTask.Wait(250); } catch { }
            }
            if (eventPoint is not null)
            {
                if (eventCookie != 0) try { eventPoint.Unadvise(eventCookie); } catch { }
                try { Marshal.ReleaseComObject(eventPoint); } catch { }
            }
            if (sec is not null && !ReferenceEquals(sec, rdp) && Marshal.IsComObject(sec))
                try { Marshal.FinalReleaseComObject(sec); } catch { }
            if (adv is not null && !ReferenceEquals(adv, rdp) && !ReferenceEquals(adv, sec) && Marshal.IsComObject(adv))
                try { Marshal.FinalReleaseComObject(adv); } catch { }
            try { Marshal.FinalReleaseComObject(rdp); } catch { }
            if (hwnd != IntPtr.Zero && IsWindow(hwnd)) DestroyWindow(hwnd);
        }
    }

    private static void ConfigureNonScriptable(object rdp, string password, Action<string> log)
    {
        static void TryCall(string label, Action action, Action<string> log, bool isSecret = false)
        {
            try { action(); }
            catch (Exception ex) { log($"WARN: NonScriptable.{label} failed: {(isSecret ? ex.GetType().Name : ex.Message)}"); }
        }

        if (rdp is IMsRdpClientNonScriptable5 ns5)
        {
            TryCall("ClearTextPassword", () => ns5.put_ClearTextPassword(password), log, isSecret: true);
            TryCall("ShowRedirectionWarningDialog", () => ns5.put_ShowRedirectionWarningDialog(false), log);
            TryCall("PromptForCredentials", () => ns5.put_PromptForCredentials(false), log);
            TryCall("NegotiateSecurityLayer", () => ns5.put_NegotiateSecurityLayer(true), log);
            TryCall("EnableCredSspSupport", () => ns5.put_EnableCredSspSupport(true), log);
            TryCall("RedirectDynamicDrives", () => ns5.put_RedirectDynamicDrives(false), log);
            TryCall("RedirectDynamicDevices", () => ns5.put_RedirectDynamicDevices(false), log);
            TryCall("WarnAboutSendingCredentials", () => ns5.put_WarnAboutSendingCredentials(false), log);
            TryCall("WarnAboutClipboardRedirection", () => ns5.put_WarnAboutClipboardRedirection(false), log);
            TryCall("WarnAboutPrinterRedirection", () => ns5.put_WarnAboutPrinterRedirection(false), log);
            TryCall("AllowCredentialSaving", () => ns5.put_AllowCredentialSaving(false), log);
            TryCall("PromptForCredsOnClient", () => ns5.put_PromptForCredsOnClient(false), log);
            TryCall("DisableConnectionBar", () => ns5.put_DisableConnectionBar(true), log);
            TryCall("WarnAboutDirectXRedirection", () => ns5.put_WarnAboutDirectXRedirection(false), log);
            TryCall("AllowPromptingForCredentials", () => ns5.put_AllowPromptingForCredentials(false), log);
            return;
        }

        if (rdp is IMsRdpClientNonScriptable3 ns3)
        {
            TryCall("ClearTextPassword", () => ns3.put_ClearTextPassword(password), log, isSecret: true);
            TryCall("ShowRedirectionWarningDialog", () => ns3.put_ShowRedirectionWarningDialog(false), log);
            TryCall("PromptForCredentials", () => ns3.put_PromptForCredentials(false), log);
            TryCall("NegotiateSecurityLayer", () => ns3.put_NegotiateSecurityLayer(true), log);
            TryCall("EnableCredSspSupport", () => ns3.put_EnableCredSspSupport(true), log);
            TryCall("RedirectDynamicDrives", () => ns3.put_RedirectDynamicDrives(false), log);
            TryCall("RedirectDynamicDevices", () => ns3.put_RedirectDynamicDevices(false), log);
            TryCall("WarnAboutSendingCredentials", () => ns3.put_WarnAboutSendingCredentials(false), log);
            TryCall("WarnAboutClipboardRedirection", () => ns3.put_WarnAboutClipboardRedirection(false), log);
            return;
        }

        log("WARN: Neither IMsRdpClientNonScriptable5 nor IMsRdpClientNonScriptable3 was available.");
    }

    private static void ApplyDynamicResize(object rdp, Type rdpType, int width, int height, int scale, Func<bool> isShuttingDown, Action<string> log)
    {
        uint uw = (uint)Math.Clamp(width & ~1, 800, 7680);
        uint uh = (uint)Math.Clamp(height & ~1, 600, 4320);
        uint uScale = (uint)Math.Clamp(scale, 100, 500);
        // MS-RDPEDISP expects physical monitor size in millimeters (10..10000) or 0.
        uint physWmm = (uint)Math.Clamp((int)Math.Round(uw * 25.4 / 96.0), 10, 10000);
        uint physHmm = (uint)Math.Clamp((int)Math.Round(uh * 25.4 / 96.0), 10, 10000);

        Exception? lastErr = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (isShuttingDown())
            {
                log("RESIZE_FAIL:Shutting down.");
                return;
            }
            try
            {
                rdpType.InvokeMember("UpdateSessionDisplaySettings", BindingFlags.InvokeMethod, null, rdp,
                    [uw, uh, physWmm, physHmm, 0u, uScale, 100u]);
                log($"RESIZE_OK:{uw}x{uh}@{uScale}");
                return;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                lastErr = inner;
                int hr = inner is COMException com ? com.ErrorCode : inner.HResult;

                // Retry immediately with 0x0 physical mm if mstscax rejects physical dimensions with E_INVALIDARG.
                if (hr == unchecked((int)0x80070057) && (physWmm != 0 || physHmm != 0))
                {
                    physWmm = 0;
                    physHmm = 0;
                    continue;
                }

                // E_UNEXPECTED (0x8000FFFF) can happen transiently while the RDPEDISP channel finishes negotiating.
                if (hr == unchecked((int)0x8000FFFF) && attempt < 3)
                {
                    PumpMessagesBriefly(200, isShuttingDown);
                    continue;
                }
                break;
            }
        }

        // Fallback for older ActiveX controls or if MS-RDPEDISP is unavailable: IMsRdpClient8::Reconnect(width, height).
        try
        {
            if (rdp is IMsRdpExtendedSettings ext)
            {
                try
                {
                    object ds = uScale;
                    ext.put_Property("DesktopScaleFactor", ref ds);
                }
                catch { }
            }
            log($"UpdateSessionDisplaySettings failed ({lastErr?.Message}); trying Reconnect({uw}x{uh} @ {uScale}%)...");
            rdpType.InvokeMember("Reconnect", BindingFlags.InvokeMethod, null, rdp, [uw, uh]);
            log($"RESIZE_OK:{uw}x{uh}@{uScale}");
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            log($"RESIZE_FAIL:{inner.Message}");
        }
    }

    private static void PumpMessagesBriefly(int milliseconds, Func<bool> isShuttingDown)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline && !isShuttingDown())
        {
            while (PeekMessageW(out var m, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (m.message == WM_QUIT)
                {
                    PostThreadMessageW(GetCurrentThreadId(), WM_QUIT, m.wParam, m.lParam);
                    return;
                }
                TranslateMessage(ref m);
                DispatchMessageW(ref m);
            }
            Thread.Sleep(15);
        }
    }

    private static int DefaultScaleForResolution(int width, int height)
    {
        if (width >= 3840 || height >= 2160) return 150;
        if (width >= 2560 || height >= 1440) return 125;
        return 100;
    }

    private static void TryEnablePerMonitorDpiV2()
    {
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
        catch { }
    }

    private static bool TryGetPrimaryDisplaySize(out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm)
                && dm.dmPelsWidth is >= 800 and <= 7680
                && dm.dmPelsHeight is >= 600 and <= 4320)
            {
                width = (int)dm.dmPelsWidth;
                height = (int)dm.dmPelsHeight;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void SetProp(object target, Type t, string name, object value, Action<string> log, bool isSecret = false)
    {
        try
        {
            t.InvokeMember(name, BindingFlags.SetProperty, null, target, [value]);
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            var detail = isSecret ? inner.GetType().Name : inner.Message;
            log($"WARN: Setting {name} failed: {detail}");
        }
    }

    private static object? GetProp(object target, Type t, string name)
    {
        try { return t.InvokeMember(name, BindingFlags.GetProperty, null, target, null); }
        catch { return null; }
    }

    internal static string DescribeDisconnectReason(int reason) => reason switch
    {
        0 => "no information",
        1 => "local disconnection",
        2 => "remote disconnection by user",
        3 => "remote disconnection by server",
        260 => "DNS name lookup failure",
        262 => "out of memory",
        264 => "connection timed out",
        516 => "cannot reach RDP port 3389 (check TermService and loopback firewall)",
        518 => "out of memory",
        520 => "host not found",
        772 => "socket send failed",
        774 => "out of memory",
        776 => "invalid IP address",
        1028 => "socket recv failed",
        1030 => "invalid security data",
        1032 => "internal error",
        1286 => "invalid encryption method",
        1288 => "concurrent session or licensing limit reached (check TermWrap/RDPWrap)",
        1540 => "DNS lookup failed",
        1542 => "server security data invalid",
        1544 => "internal timer error",
        1796 => "connection timeout",
        1798 => "failed to unpack server certificate",
        2052 => "invalid IP address",
        2055 => "logon or CredSSP authentication failed (verify credentials and Remote Desktop Users membership)",
        2056 => "license negotiation failed",
        2308 => "connection lost or remote session ended",
        2310 => "internal security error",
        2312 => "licensing timeout",
        2566 => "internal security error",
        2567 => "specified user account has no account on server",
        2822 => "encryption error",
        2823 => "user account is disabled",
        2825 => "remote computer requires Network Level Authentication (CredSSP)",
        3078 => "decryption error",
        3079 => "user account restriction prevented logon (e.g. empty password policy or group policy)",
        3080 => "decompression error",
        3334 => "client protocol error",
        3335 => "user account is locked out",
        3591 => "user account has expired",
        3847 => "user password has expired",
        4360 => "remote session disconnected due to another connection",
        4615 => "user password must be changed before signing in",
        5639 => "policy does not support delegation of credentials",
        5895 => "delegation of credentials is not allowed",
        6151 => "no authority could be contacted for authentication",
        6919 => "received certificate is expired",
        7175 => "incorrect smart card PIN",
        8455 => "authentication policy requires smart card",
        _ => $"RDP code {reason}",
    };

    internal static string DescribeExtendedReason(int ext) => ext switch
    {
        0 => "no additional info",
        1 => "API-initiated disconnect",
        2 => "API-initiated logoff",
        3 => "idle timeout",
        4 => "logon timeout",
        5 => "replaced by another connection",
        6 => "out of memory",
        7 => "server denied connection",
        8 => "server denied connection (FIPS)",
        9 => "server insufficient privileges (ensure user is in Remote Desktop Users)",
        10 => "server requires fresh credentials",
        11 => "RPC initiated disconnect by user",
        12 => "session logged off",
        256 => "internal licensing error",
        257 => "no license server",
        258 => "no license available",
        259 => "invalid client license",
        260 => "license hardware ID mismatch",
        261 => "bad client license",
        262 => "licensing protocol error",
        263 => "client ended licensing protocol",
        264 => "bad licensing message encryption",
        265 => "cannot upgrade license",
        266 => "no remote connections allowed",
        _ => $"extended code {ext}",
    };

    internal static string DescribeLogonError(int code) => code switch
    {
        -7 => "session creation failed",
        -6 => "session reconnection failed",
        -5 => "session redirected",
        -4 => "session disconnected",
        -3 => "session logon warning",
        -2 => "session continuing logon",
        -1 => "other logon error",
        0 => "AR_LOGON_SUCCESS",
        1 => "access denied",
        2 => "logon failed",
        3 => "logon failed (invalid credentials)",
        4 => "logon failed (other)",
        _ => $"logon code {code}",
    };

    // ── COM Event Sink (IMsTscAxEvents) ──

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink(
        object rdp,
        Type rdpType,
        Action<string> log,
        Func<bool> isShuttingDown,
        Action onConnected,
        Action<int> onTerminalDisconnect) : IMsTscAxEvents
    {
        private volatile bool _disposing;
        public void MarkDisposing() => _disposing = true;

        public void OnConnecting() => log("STATE:CONNECTING");

        public void OnConnected()
        {
            onConnected();
            log("STATE:CONNECTED");
        }

        public void OnLoginComplete()
        {
            onConnected();
            log("STATE:LOGIN_COMPLETE");
        }

        public void OnDisconnected(int discReason)
        {
            int ext = 0;
            if (!_disposing)
            {
                try
                {
                    var val = GetProp(rdp, rdpType, "ExtendedDisconnectReason");
                    if (val is not null) ext = Convert.ToInt32(val);
                }
                catch { }
            }

            string reasonDesc = DescribeDisconnectReason(discReason);
            string extDesc = DescribeExtendedReason(ext);
            log($"DISCONNECTED: reason={discReason} ({reasonDesc}), extended={ext} ({extDesc}).");

            bool normal = isShuttingDown() || discReason is 1 or 2 || ext is 1 or 2 or 12;
            onTerminalDisconnect(normal ? 0 : (discReason != 0 ? discReason : 1));
        }

        public void OnFatalError(int errorCode)
        {
            log($"FATAL: RDP fatal error {errorCode}.");
            onTerminalDisconnect(isShuttingDown() ? 0 : (errorCode != 0 ? errorCode : 1));
        }

        public void OnWarning(int warningCode) => log($"WARN: RDP warning code {warningCode}.");

        public void OnConfirmClose(out bool pfAllowClose) => pfAllowClose = true;

        public void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus)
        {
            if (isShuttingDown())
            {
                pArcContinueStatus = 1; // autoReconnectContinueStop
                return;
            }
            log($"RECONNECTING: attempt {attemptCount} (reason {disconnectReason}: {DescribeDisconnectReason(disconnectReason)}).");
            pArcContinueStatus = 0; // autoReconnectContinueAutomatic
        }

        public void OnAuthenticationWarningDisplayed() => log("WARN: Authentication warning displayed.");

        public void OnAuthenticationWarningDismissed() => log("INFO: Authentication warning dismissed.");

        public void OnLogonError(int lError) => log($"LOGON_ERROR: {DescribeLogonError(lError)} (code {lError}).");

        public void OnAutoReconnected() => log("STATE:RECONNECTED");

        public void OnAutoReconnecting2(int disconnectReason, bool networkAvailable, int attemptCount, int maxAttemptCount)
        {
            if (!isShuttingDown())
                log($"RECONNECTING: attempt {attemptCount}/{maxAttemptCount} (reason {disconnectReason}, network={networkAvailable}).");
        }
    }

    [ComImport]
    [Guid("336d5562-efa8-482e-8cb3-c5c0fc7a7db6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IMsTscAxEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int discReason);
        [DispId(10)] void OnFatalError(int errorCode);
        [DispId(11)] void OnWarning(int warningCode);
        [DispId(15)] void OnConfirmClose([MarshalAs(UnmanagedType.VariantBool)] out bool pfAllowClose);
        [DispId(17)] void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus);
        [DispId(18)] void OnAuthenticationWarningDisplayed();
        [DispId(19)] void OnAuthenticationWarningDismissed();
        [DispId(22)] void OnLogonError(int lError);
        [DispId(33)] void OnAutoReconnected();
        [DispId(34)] void OnAutoReconnecting2(int disconnectReason, [MarshalAs(UnmanagedType.VariantBool)] bool networkAvailable, int attemptCount, int maxAttemptCount);
    }

    // ── Non-scriptable COM interfaces (exact mstscax.dll vtable order, InterfaceIsIUnknown) ──

    [ComImport]
    [Guid("b3378d90-0728-45c7-8ed7-b6159fb92219")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpClientNonScriptable3
    {
        // IMsTscNonScriptable (vtbl 24..96)
        void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string newVal);
        void put_PortablePassword([MarshalAs(UnmanagedType.BStr)] string pPortablePass);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortablePassword();
        void put_PortableSalt([MarshalAs(UnmanagedType.BStr)] string pPortableSalt);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortableSalt();
        void put_BinaryPassword([MarshalAs(UnmanagedType.BStr)] string pBinaryPassword);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinaryPassword();
        void put_BinarySalt([MarshalAs(UnmanagedType.BStr)] string pBinarySalt);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinarySalt();
        void ResetPassword();

        // IMsRdpClientNonScriptable (vtbl 104..112)
        void NotifyRedirectDeviceChange(UIntPtr wParam, IntPtr lParam);
        void SendKeys(int numKeys, IntPtr pbArrayKeyUp, IntPtr plKeyData);

        // IMsRdpClientNonScriptable2 (vtbl 120..128)
        void put_UIParentWindowHandle(IntPtr hwnd);
        IntPtr get_UIParentWindowHandle();

        // IMsRdpClientNonScriptable3 (vtbl 136..288)
        void put_ShowRedirectionWarningDialog([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_ShowRedirectionWarningDialog();
        void put_PromptForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_PromptForCredentials();
        void put_NegotiateSecurityLayer([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_NegotiateSecurityLayer();
        void put_EnableCredSspSupport([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_EnableCredSspSupport();
        void put_RedirectDynamicDrives([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_RedirectDynamicDrives();
        void put_RedirectDynamicDevices([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_RedirectDynamicDevices();
        IntPtr get_DeviceCollection();
        IntPtr get_DriveCollection();
        void put_WarnAboutSendingCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutSendingCredentials();
        void put_WarnAboutClipboardRedirection([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutClipboardRedirection();
        void put_ConnectionBarText([MarshalAs(UnmanagedType.BStr)] string value);
        [return: MarshalAs(UnmanagedType.BStr)] string get_ConnectionBarText();
    }

    [ComImport]
    [Guid("4f6996d5-d7b1-412c-b0ff-063718566907")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpClientNonScriptable5
    {
        // IMsTscNonScriptable (vtbl 24..96)
        void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string newVal);
        void put_PortablePassword([MarshalAs(UnmanagedType.BStr)] string pPortablePass);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortablePassword();
        void put_PortableSalt([MarshalAs(UnmanagedType.BStr)] string pPortableSalt);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortableSalt();
        void put_BinaryPassword([MarshalAs(UnmanagedType.BStr)] string pBinaryPassword);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinaryPassword();
        void put_BinarySalt([MarshalAs(UnmanagedType.BStr)] string pBinarySalt);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinarySalt();
        void ResetPassword();

        // IMsRdpClientNonScriptable (vtbl 104..112)
        void NotifyRedirectDeviceChange(UIntPtr wParam, IntPtr lParam);
        void SendKeys(int numKeys, IntPtr pbArrayKeyUp, IntPtr plKeyData);

        // IMsRdpClientNonScriptable2 (vtbl 120..128)
        void put_UIParentWindowHandle(IntPtr hwnd);
        IntPtr get_UIParentWindowHandle();

        // IMsRdpClientNonScriptable3 (vtbl 136..288)
        void put_ShowRedirectionWarningDialog([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_ShowRedirectionWarningDialog();
        void put_PromptForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_PromptForCredentials();
        void put_NegotiateSecurityLayer([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_NegotiateSecurityLayer();
        void put_EnableCredSspSupport([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_EnableCredSspSupport();
        void put_RedirectDynamicDrives([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_RedirectDynamicDrives();
        void put_RedirectDynamicDevices([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_RedirectDynamicDevices();
        IntPtr get_DeviceCollection();
        IntPtr get_DriveCollection();
        void put_WarnAboutSendingCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutSendingCredentials();
        void put_WarnAboutClipboardRedirection([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutClipboardRedirection();
        void put_ConnectionBarText([MarshalAs(UnmanagedType.BStr)] string value);
        [return: MarshalAs(UnmanagedType.BStr)] string get_ConnectionBarText();

        // IMsRdpClientNonScriptable4 (vtbl 296..416)
        void put_RedirectionWarningType(int value);
        int get_RedirectionWarningType();
        void put_MarkRdpSettingsSecure([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_MarkRdpSettingsSecure();
        void put_PublisherCertificateChain([In] ref object value);
        object get_PublisherCertificateChain();
        void put_WarnAboutPrinterRedirection([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutPrinterRedirection();
        void put_AllowCredentialSaving([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_AllowCredentialSaving();
        void put_PromptForCredsOnClient([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_PromptForCredsOnClient();
        void put_LaunchedViaClientShellInterface([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_LaunchedViaClientShellInterface();
        void put_TrustedZoneSite([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_TrustedZoneSite();

        // IMsRdpClientNonScriptable5 (vtbl 424..512)
        void put_UseMultimon([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_UseMultimon();
        uint get_RemoteMonitorCount();
        void GetRemoteMonitorsBoundingBox(out int left, out int top, out int right, out int bottom);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_RemoteMonitorLayoutMatchesLocal();
        void put_DisableConnectionBar([MarshalAs(UnmanagedType.VariantBool)] bool value);
        void put_DisableRemoteAppCapsCheck([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_DisableRemoteAppCapsCheck();
        void put_WarnAboutDirectXRedirection([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_WarnAboutDirectXRedirection();
        void put_AllowPromptingForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool value);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool get_AllowPromptingForCredentials();
    }

    [ComImport]
    [Guid("302d8188-0052-4807-806a-362b628f9ac5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        [PreserveSig] int put_Property([MarshalAs(UnmanagedType.BStr)] string propertyName, [In] ref object value);
        [PreserveSig] int get_Property([MarshalAs(UnmanagedType.BStr)] string propertyName, out object value);
    }

    // ── Per-process WASAPI self-muter (prevents AudioRedirectionMode=0 rdpsnd playback on host speakers) ──

    private sealed class LoopbackAudioMuter : IDisposable
    {
        private readonly uint _pid = (uint)Environment.ProcessId;
        private readonly Action<string> _log;
        private readonly ManualResetEventSlim _wake = new(false);
        private readonly Thread _thread;
        private volatile bool _stop;

        public LoopbackAudioMuter(Action<string> log)
        {
            _log = log;
            _thread = new Thread(Run) { IsBackground = true, Name = "RdpAudioMuter" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void RequestMute()
        {
            if (_stop) return;
            try { _wake.Set(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _stop = true;
            try { _wake.Set(); } catch { }
            try { _thread.Join(1000); } catch { }
            try { _wake.Dispose(); } catch { }
        }

        private void Run()
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            bool comInit = hr >= 0;
            try
            {
                RunCore();
            }
            catch (Exception ex)
            {
                _log($"WARN: Loopback audio muter stopped: {ex.Message}");
            }
            finally
            {
                if (comInit) CoUninitialize();
            }
        }

        private void RunCore()
        {
            IMMDeviceEnumerator? enumerator = null;
            var registered = new List<(IAudioSessionManager2 Mgr, SessionCreatedSink Sink)>();
            var registeredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool preMutedDefault = false;
            void RefreshAndMute()
            {
                if (enumerator is null)
                    enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

                if (!preMutedDefault)
                {
                    preMutedDefault = true;
                    if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out var defDev) >= 0 && defDev is not null)
                    {
                        try
                        {
                            Guid iidMgr = typeof(IAudioSessionManager2).GUID;
                            if (defDev.Activate(ref iidMgr, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var defMgrObj) >= 0 && defMgrObj is IAudioSessionManager2 defMgr)
                            {
                                try
                                {
                                    if (defMgr.GetSimpleAudioVolume(IntPtr.Zero, 0, out var ownVol) >= 0 && ownVol is not null)
                                    {
                                        try
                                        {
                                            if (ownVol.GetMute(out bool m) >= 0 && !m)
                                            {
                                                var empty = Guid.Empty;
                                                if (ownVol.SetMute(true, ref empty) >= 0)
                                                    _log("Pre-muted RDP loopback audio locally (host audio isolated).");
                                            }
                                        }
                                        finally { try { Marshal.ReleaseComObject(ownVol); } catch { } }
                                    }
                                }
                                finally { try { Marshal.ReleaseComObject(defMgr); } catch { } }
                            }
                        }
                        finally { try { Marshal.ReleaseComObject(defDev); } catch { } }
                    }
                }

                if (enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out var col) < 0 || col is null)
                    return;

                try
                {
                    if (col.GetCount(out uint count) < 0) return;
                    Guid iidMgr2 = typeof(IAudioSessionManager2).GUID;
                    for (uint i = 0; i < count; i++)
                    {
                        if (col.Item(i, out var dev) < 0 || dev is null) continue;
                        try
                        {
                            dev.GetId(out var devId);
                            if (dev.Activate(ref iidMgr2, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var mgrObj) < 0 || mgrObj is not IAudioSessionManager2 mgr)
                                continue;

                            bool keepMgr = false;
                            try
                            {
                                // Always call GetSessionEnumerator on the manager (required by WASAPI to deliver OnSessionCreated).
                                if (mgr.GetSessionEnumerator(out var sesEnum) >= 0 && sesEnum is not null)
                                {
                                    try
                                    {
                                        if (sesEnum.GetCount(out int sesCount) >= 0)
                                        {
                                            for (int s = 0; s < sesCount; s++)
                                            {
                                                if (sesEnum.GetSession(s, out var ctl) < 0 || ctl is null) continue;
                                                try { MuteIfOwnSession(ctl); }
                                                finally { try { Marshal.ReleaseComObject(ctl); } catch { } }
                                            }
                                        }
                                    }
                                    finally { try { Marshal.ReleaseComObject(sesEnum); } catch { } }
                                }

                                if (!string.IsNullOrEmpty(devId) && registeredIds.Add(devId))
                                {
                                    var notif = new SessionCreatedSink(this);
                                    if (mgr.RegisterSessionNotification(notif) >= 0)
                                    {
                                        registered.Add((mgr, notif));
                                        keepMgr = true;
                                    }
                                    else
                                    {
                                        registeredIds.Remove(devId);
                                    }
                                }
                            }
                            finally
                            {
                                if (!keepMgr) try { Marshal.ReleaseComObject(mgr); } catch { }
                            }
                        }
                        finally { try { Marshal.ReleaseComObject(dev); } catch { } }
                    }
                }
                finally { try { Marshal.ReleaseComObject(col); } catch { } }
            }

            try
            {
                RefreshAndMute();
                while (!_stop)
                {
                    _wake.Wait(2000);
                    _wake.Reset();
                    if (_stop) break;
                    RefreshAndMute();
                }
            }
            finally
            {
                foreach (var (mgr, notif) in registered)
                {
                    try { mgr.UnregisterSessionNotification(notif); } catch { }
                    try { Marshal.ReleaseComObject(mgr); } catch { }
                }
                if (enumerator is not null)
                    try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }

        private void MuteIfOwnSession(IAudioSessionControl ctl)
        {
            if (ctl is not IAudioSessionControl2 ctl2) return;
            if (ctl2.GetProcessId(out uint pid) < 0 || pid != _pid) return;
            if (ctl is not ISimpleAudioVolume vol) return;
            if (vol.GetMute(out bool muted) >= 0 && muted) return;
            var empty = Guid.Empty;
            if (vol.SetMute(true, ref empty) >= 0)
                _log("Muted RDP loopback audio locally (host audio isolated).");
        }

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class SessionCreatedSink(LoopbackAudioMuter owner) : IAudioSessionNotification
        {
            public int OnSessionCreated(IAudioSessionControl newSession)
            {
                try
                {
                    if (newSession is not null)
                        owner.MuteIfOwnSession(newSession);
                }
                catch { }
                return 0;
            }
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out int pdwState);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, int streamFlags, [MarshalAs(UnmanagedType.IUnknown)] out object? sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, int streamFlags, out ISimpleAudioVolume? audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IAudioSessionNotification sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IAudioSessionNotification sessionNotification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl? session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionNotification
    {
        [PreserveSig] int OnSessionCreated(IAudioSessionControl newSession);
    }

    // ── Win32 / ATL P/Invoke ──

    private const uint COINIT_MULTITHREADED = 0x0;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_APP_RESIZE = 0x8001;
    private const uint PM_REMOVE = 0x0001;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("atl.dll")]
    private static extern bool AtlAxWinInit();

    [DllImport("atl.dll")]
    private static extern int AtlAxGetControl(IntPtr h, out IntPtr pp);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
