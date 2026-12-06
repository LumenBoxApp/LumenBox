using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LumenBox.App;

public enum ServiceState { NotInstalled, Stopped, Starting, Stopping, Running, Unknown }

/// <summary>
/// Starts, stops and queries the "LumenBox" Windows service with the system API (no extra packages).
/// The app isn't an administrator: Install-App.ps1 gives the user permission on this service only.
/// </summary>
static class ServiceControl
{
    public const string Name = "LumenBox";

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004, SERVICE_START = 0x0010, SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 1;
    private const int ERROR_ACCESS_DENIED = 5, ERROR_SERVICE_DOES_NOT_EXIST = 1060, ERROR_SERVICE_ALREADY_RUNNING = 1056, ERROR_SERVICE_NOT_ACTIVE = 1062;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr h, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartService(IntPtr h, int argc, IntPtr argv);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr h, uint control, out SERVICE_STATUS status);

    private static T WithService<T>(uint access, Func<IntPtr, T> action)
    {
        var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var svc = OpenService(scm, Name, access);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw err switch
                {
                    ERROR_SERVICE_DOES_NOT_EXIST => new InvalidOperationException(L.T("The LumenBox service is not installed.")),
                    ERROR_ACCESS_DENIED => new UnauthorizedAccessException(L.T("Your Windows user doesn’t have permission to control the service. Reinstall LumenBox with your user.")),
                    _ => new Win32Exception(err),
                };
            }
            try { return action(svc); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static ServiceState Query()
    {
        try
        {
            return WithService(SERVICE_QUERY_STATUS, h =>
            {
                if (!QueryServiceStatus(h, out var s)) return ServiceState.Unknown;
                return s.dwCurrentState switch
                {
                    1 => ServiceState.Stopped,
                    2 => ServiceState.Starting,
                    3 => ServiceState.Stopping,
                    4 => ServiceState.Running,
                    _ => ServiceState.Unknown,
                };
            });
        }
        catch (InvalidOperationException) { return ServiceState.NotInstalled; }
        catch { return ServiceState.Unknown; }
    }

    /// <summary>Starts it and waits until it is running (max. 30 s).</summary>
    public static Task StartAsync() => Task.Run(async () =>
    {
        WithService(SERVICE_START | SERVICE_QUERY_STATUS, h =>
        {
            if (!StartService(h, 0, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_SERVICE_ALREADY_RUNNING) throw Friendly(err, L.T("start"));
            }
            return 0;
        });
        await WaitForAsync(ServiceState.Running, TimeSpan.FromSeconds(30));
    });

    /// <summary>Stops it and waits until it stops (max. 40 s: the service waits up to 15 s for the actions in progress).</summary>
    public static Task StopAsync() => Task.Run(async () =>
    {
        WithService(SERVICE_STOP | SERVICE_QUERY_STATUS, h =>
        {
            if (!ControlService(h, SERVICE_CONTROL_STOP, out _))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_SERVICE_NOT_ACTIVE) throw Friendly(err, L.T("stop"));
            }
            return 0;
        });
        await WaitForAsync(ServiceState.Stopped, TimeSpan.FromSeconds(40));
    });

    public static async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    private static async Task WaitForAsync(ServiceState wanted, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            var s = Query();
            if (s == wanted) return;
            if (wanted == ServiceState.Running && s == ServiceState.Stopped && DateTime.UtcNow > end - timeout + TimeSpan.FromSeconds(3))
                throw new InvalidOperationException(L.T("The service stopped right after starting. Check %ProgramData%\\LumenBox\\service-error.log and D:\\LumenBox\\logs\\service."));
            await Task.Delay(400);
        }
        throw new TimeoutException(wanted == ServiceState.Running ? L.T("The service didn’t finish starting in time.") : L.T("The service didn’t finish stopping in time."));
    }

    private static Exception Friendly(int err, string verb) => err == ERROR_ACCESS_DENIED
        ? new UnauthorizedAccessException(L.T("Your Windows user doesn’t have permission to {0} the service. Reinstall LumenBox with your user.", verb))
        : new Win32Exception(err, L.T("I couldn’t {0} the service: {1}", verb, new Win32Exception(err).Message));
}
