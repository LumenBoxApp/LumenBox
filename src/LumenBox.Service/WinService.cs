using System.Runtime.InteropServices;

namespace LumenBox.Service;

/// <summary>
/// Windows service written by hand with the Service Control Manager API (no NuGet packages).
/// That way it can accept notifications ServiceBase doesn't expose, like SERVICE_CONTROL_PRESHUTDOWN (phase 2).
/// </summary>
static class WinService
{
    private const int SERVICE_WIN32_OWN_PROCESS = 0x10;
    private const int SERVICE_STOPPED = 1, SERVICE_START_PENDING = 2, SERVICE_STOP_PENDING = 3, SERVICE_RUNNING = 4;
    private const int SERVICE_ACCEPT_STOP = 0x1, SERVICE_ACCEPT_SHUTDOWN = 0x4, SERVICE_ACCEPT_POWEREVENT = 0x40, SERVICE_ACCEPT_PRESHUTDOWN = 0x100;
    private const int Accepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_POWEREVENT | SERVICE_ACCEPT_PRESHUTDOWN;
    private const int SERVICE_CONTROL_STOP = 1, SERVICE_CONTROL_INTERROGATE = 4, SERVICE_CONTROL_SHUTDOWN = 5, SERVICE_CONTROL_POWEREVENT = 0xD, SERVICE_CONTROL_PRESHUTDOWN = 0xF;
    private const int NO_ERROR = 0, ERROR_CALL_NOT_IMPLEMENTED = 120;
    public const int ERROR_FAILED_SERVICE_CONTROLLER_CONNECT = 1063;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public IntPtr lpServiceProc;
    }

    private delegate void ServiceMainProc(int argc, IntPtr argv);
    private delegate int HandlerEx(int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "StartServiceCtrlDispatcherW")]
    private static extern bool StartServiceCtrlDispatcher([In] SERVICE_TABLE_ENTRY[] table);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterServiceCtrlHandlerExW")]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerEx handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

    // The delegates must live as long as the process.
    private static ServiceMainProc? _main;
    private static HandlerEx? _handler;
    private static IntPtr _statusHandle;
    private static SERVICE_STATUS _status;
    private static readonly ManualResetEventSlim StopRequested = new(false);
    private static volatile bool _preshutdown;
    private static string _name = "";
    private static Func<CancellationToken, Task>? _body;
    private static Func<Task>? _onPreshutdown;
    private static int _exitCode;

    /// <summary>
    /// Connects to the Service Control Manager and runs <paramref name="body"/> until asked to stop. Returns the Win32 code if the SCM didn't launch it.
    /// When the PC shuts down (Preshutdown) it first runs <paramref name="onPreshutdown"/>, reporting progress to Windows while it lasts.
    /// </summary>
    public static int Run(string name, Func<CancellationToken, Task> body, Func<Task>? onPreshutdown = null)
    {
        _name = name;
        _body = body;
        _onPreshutdown = onPreshutdown;
        _main = ServiceMain;
        _handler = Handler;
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY { lpServiceName = name, lpServiceProc = Marshal.GetFunctionPointerForDelegate(_main) },
            new SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = IntPtr.Zero },
        };
        if (!StartServiceCtrlDispatcher(table)) return Marshal.GetLastWin32Error();
        return _exitCode;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(_name, _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero) { Log.Error($"RegisterServiceCtrlHandlerEx failed: {Marshal.GetLastWin32Error()}"); return; }
        _status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
        SetState(SERVICE_START_PENDING, 0, waitHintMs: 10000);

        using var cts = new CancellationTokenSource();
        Task bodyTask;
        try { bodyTask = Task.Run(() => _body!(cts.Token)); }
        catch (Exception ex) { Log.Error("I couldn't start: " + ex); SetState(SERVICE_STOPPED, 0, exitCode: 1); return; }

        SetState(SERVICE_RUNNING, Accepted);
        // If the body fails by itself (e.g. it can't create the pipe), the service stops.
        while (!StopRequested.Wait(1000))
        {
            if (bodyTask.IsCompleted) break;
        }
        if (_preshutdown && _onPreshutdown is not null && !bodyTask.IsCompleted)
        {
            // PC shutdown: the users are shut down while the pipe keeps answering (the app shows "Shutting down…").
            // Windows waits while the checkpoint advances, up to the service's PreshutdownTimeout.
            Task pre;
            try { pre = Task.Run(_onPreshutdown); }
            catch (Exception ex) { Log.Error("Preshutdown: " + ex); pre = Task.CompletedTask; }
            while (!pre.Wait(3000)) SetState(SERVICE_STOP_PENDING, 0, waitHintMs: 15000);
            if (pre.IsFaulted) Log.Error("Preshutdown failed: " + pre.Exception?.GetBaseException().Message);
        }
        if (bodyTask.IsFaulted)
        {
            Log.Error("The service is stopping because of an error: " + bodyTask.Exception?.GetBaseException().Message);
            _exitCode = 1;
        }
        SetState(SERVICE_STOP_PENDING, 0, waitHintMs: 20000);
        cts.Cancel();
        try { bodyTask.Wait(TimeSpan.FromSeconds(18)); } catch { }
        SetState(SERVICE_STOPPED, 0, exitCode: _exitCode);
    }

    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
                Log.Info("System notice: stop the service.");
                SetState(SERVICE_STOP_PENDING, 0, waitHintMs: 20000);
                StopRequested.Set();
                return NO_ERROR;
            case SERVICE_CONTROL_INTERROGATE:
                return NO_ERROR;
            case SERVICE_CONTROL_PRESHUTDOWN:
                Log.Info("System notice: the PC is going to shut down or restart (Preshutdown). Shutting down the users that are on.");
                _preshutdown = true;
                SetState(SERVICE_STOP_PENDING, 0, waitHintMs: 15000);
                StopRequested.Set();
                return NO_ERROR;
            case SERVICE_CONTROL_SHUTDOWN:
                // It only arrives if Preshutdown wasn't handled (it shouldn't happen): there is no time left for clean shutdowns.
                Log.Warn("System notice: Shutdown (without a previous Preshutdown, or after it).");
                StopRequested.Set();
                return NO_ERROR;
            case SERVICE_CONTROL_POWEREVENT:
                Log.Info("Power notice: " + eventType switch
                {
                    0x4 => "the PC is going to sleep or hibernate (users are not shut down cleanly).",
                    0x7 => "the PC has resumed from sleep (requested by the user).",
                    0x12 => "the PC has resumed from sleep.",
                    0xA => "power source change.",
                    0x8013 => "power settings change.",
                    _ => $"event 0x{eventType:X}.",
                });
                return NO_ERROR;
            default:
                Log.Info($"Unhandled system notice: control={control}, event={eventType}.");
                return ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    private static readonly object StatusGate = new();

    private static void SetState(int state, int accepted, int waitHintMs = 0, int exitCode = 0)
    {
        lock (StatusGate)
        {
            _status.dwCurrentState = state;
            _status.dwControlsAccepted = accepted;
            _status.dwWin32ExitCode = exitCode == 0 ? 0 : 1066; // ERROR_SERVICE_SPECIFIC_ERROR
            _status.dwServiceSpecificExitCode = exitCode;
            _status.dwWaitHint = waitHintMs;
            _status.dwCheckPoint = state is SERVICE_START_PENDING or SERVICE_STOP_PENDING ? _status.dwCheckPoint + 1 : 0;
            if (_statusHandle != IntPtr.Zero) SetServiceStatus(_statusHandle, ref _status);
        }
    }
}
