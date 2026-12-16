using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace LumenBox.App;

/// <summary>
/// Transparent IFEO proxy for steam.exe (HKLM\...\Image File Execution Options\steam.exe):
///   LumenBox.exe --steam-proxy "&lt;requested-steam.exe&gt;" [args...]
/// When invoked by a LumenBox Session user, redirects launch to their isolated Steam directory
/// with -master_ipc_name_override lumenbox_&lt;name&gt;. For all other Windows users (including the host
/// console user), forwards directly to the requested steam.exe untouched.
/// Uses DEBUG_ONLY_THIS_PROCESS + DebugActiveProcessStop so Windows bypasses IFEO without recursion.
/// </summary>
static class SteamProxy
{
    public static int Run(string[] args)
    {
        if (args.Length < 2) return 2;
        string requestedExe = args[1];
        string forwardArgs = BuildArgs(args.Skip(2));

        string targetExe = requestedExe;
        string targetArgs = forwardArgs;
        string? workDir = Path.GetDirectoryName(requestedExe);

        try
        {
            if (TryFindSessionSteam(Environment.UserName, out var isolatedExe, out var ipcName))
            {
                targetExe = isolatedExe;
                workDir = Path.GetDirectoryName(isolatedExe);
                if (!forwardArgs.Contains("-master_ipc_name_override", StringComparison.OrdinalIgnoreCase))
                {
                    targetArgs = string.IsNullOrEmpty(forwardArgs)
                        ? $"-master_ipc_name_override {ipcName}"
                        : $"-master_ipc_name_override {ipcName} {forwardArgs}";
                }
            }
        }
        catch { }

        return LaunchBypassingIfeo(targetExe, targetArgs, workDir) ? 0 : 1;
    }

    private static bool TryFindSessionSteam(string windowsUser, out string isolatedExe, out string ipcName)
    {
        isolatedExe = "";
        ipcName = "";
        string? storageRoot = ReadStorageRoot();
        if (string.IsNullOrWhiteSpace(storageRoot)) return false;

        // 1. Primary: read non-secret world-readable steam-sessions.json (works for non-elevated Session users).
        var mapFile = Path.Combine(storageRoot, "steam-sessions.json");
        if (File.Exists(mapFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mapFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!string.Equals(prop.Name, windowsUser, StringComparison.OrdinalIgnoreCase)) continue;
                        var exe = prop.Value.TryGetProperty("exe", out var e) ? e.GetString() : null;
                        var ipc = prop.Value.TryGetProperty("ipc", out var i) ? i.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(exe) && !string.IsNullOrWhiteSpace(ipc) && File.Exists(exe))
                        {
                            isolatedExe = exe;
                            ipcName = ipc;
                            return true;
                        }
                    }
                }
            }
            catch { }
        }

        var instancesDir = Path.Combine(storageRoot, "instances");
        if (!Directory.Exists(instancesDir)) return false;

        // 2. Fallback: read per-instance non-secret lumenbox-steam.json inside the user-accessible steam\ folder.
        foreach (var dir in Directory.EnumerateDirectories(instancesDir))
        {
            var marker = Path.Combine(dir, "steam", "lumenbox-steam.json");
            if (File.Exists(marker))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(marker));
                    var r = doc.RootElement;
                    var u = r.TryGetProperty("user", out var up) ? up.GetString() : null;
                    var exe = r.TryGetProperty("exe", out var ep) ? ep.GetString() : null;
                    var ipc = r.TryGetProperty("ipc", out var ip) ? ip.GetString() : null;
                    if (string.Equals(u, windowsUser, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(exe) && !string.IsNullOrWhiteSpace(ipc) && File.Exists(exe))
                    {
                        isolatedExe = exe;
                        ipcName = ipc;
                        return true;
                    }
                }
                catch { }
            }

            // 3. Last-resort fallback for elevated callers: instance.json.
            var instFile = Path.Combine(dir, "instance.json");
            if (!File.Exists(instFile)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(instFile));
                var r = doc.RootElement;
                var backend = r.TryGetProperty("Backend", out var b) ? b.GetString() : null;
                var winUser = r.TryGetProperty("WindowsUser", out var u) ? u.GetString() : null;
                if (!string.Equals(backend, "Session", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(winUser, windowsUser, StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = (r.TryGetProperty("Name", out var n) ? n.GetString() : null) ?? Path.GetFileName(dir);
                var exe = Path.Combine(dir, "steam", "steam.exe");
                if (File.Exists(exe))
                {
                    isolatedExe = exe;
                    ipcName = "lumenbox_" + name.ToLowerInvariant();
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static string? ReadStorageRoot()
    {
        try
        {
            var svcJson = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LumenBox", "service.json");
            if (!File.Exists(svcJson)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(svcJson));
            return doc.RootElement.TryGetProperty("StorageRoot", out var sr) ? sr.GetString() : null;
        }
        catch { return null; }
    }

    private static string BuildArgs(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        foreach (var a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c == '"'))
                sb.Append('"').Append(a.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"")).Append('"');
            else
                sb.Append(a);
        }
        return sb.ToString();
    }

    private static bool LaunchBypassingIfeo(string exePath, string arguments, string? workDir)
    {
        var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
        var cmdLine = new StringBuilder(string.IsNullOrEmpty(arguments) ? $"\"{exePath}\"" : $"\"{exePath}\" {arguments}");
        // DEBUG_ONLY_THIS_PROCESS makes Windows skip the IFEO Debugger key so we don't recurse.
        if (!CreateProcessW(exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, false, DEBUG_ONLY_THIS_PROCESS, IntPtr.Zero, workDir, ref si, out var pi))
            return false;
        try
        {
            DebugSetProcessKillOnExit(false);
            DebugActiveProcessStop((uint)pi.dwProcessId);
            return true;
        }
        finally
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    private const uint DEBUG_ONLY_THIS_PROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DebugSetProcessKillOnExit(bool KillOnExit);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DebugActiveProcessStop(uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
