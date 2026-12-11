using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace LumenBox.Core;

/// <summary>
/// State of a lightweight VM read directly from HCS (computecore.dll), like Get-LbLiteVmState in the module.
/// Needs administrator or SYSTEM permissions.
/// </summary>
public static class HcsProbe
{
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int HcsOpenComputeSystem(string id, uint requestedAccess, out IntPtr computeSystem);
    [DllImport("computecore.dll", ExactSpelling = true)]
    private static extern void HcsCloseComputeSystem(IntPtr computeSystem);
    [DllImport("computecore.dll", ExactSpelling = true)]
    private static extern IntPtr HcsCreateOperation(IntPtr context, IntPtr callback);
    [DllImport("computecore.dll", ExactSpelling = true)]
    private static extern void HcsCloseOperation(IntPtr operation);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int HcsGetComputeSystemProperties(IntPtr computeSystem, IntPtr operation, string? propertyQuery);
    [DllImport("computecore.dll", ExactSpelling = true)]
    private static extern int HcsWaitForOperationResult(IntPtr operation, uint timeoutMs, out IntPtr resultDocument);

    private const uint GenericAll = 0x10000000;

    /// <summary>Is it HCS_E_SYSTEM_NOT_FOUND? computecore reports it as 0x8037010E (vmcompute as 0xC037010E).</summary>
    private static bool IsNotFound(int hr) => (hr & 0x3FFFFFFF) == 0x0037010E;

    public readonly record struct Result(string State, string? Detail);

    public static Result GetState(string? vmId, uint timeoutMs = 10000)
    {
        if (string.IsNullOrWhiteSpace(vmId)) return new(VmStates.Unknown, "No VmId in instance.json.");
        IntPtr cs;
        int hr;
        try
        {
            // HCS only accepts GENERIC_ALL (with GENERIC_READ it gives 0x80070057), same as in the module. Opening it doesn't change it.
            hr = HcsOpenComputeSystem(vmId, GenericAll, out cs);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new(VmStates.Unknown, "HCS is not available: " + ex.Message);
        }
        if (IsNotFound(hr)) return new(VmStates.Off, null);
        if (hr < 0) return new(VmStates.Unknown, $"HcsOpenComputeSystem: 0x{hr:X8}");
        try
        {
            var op = HcsCreateOperation(IntPtr.Zero, IntPtr.Zero);
            if (op == IntPtr.Zero) return new(VmStates.Unknown, "HcsCreateOperation failed.");
            try
            {
                hr = HcsGetComputeSystemProperties(cs, op, null);
                if (IsNotFound(hr)) return new(VmStates.Off, null);
                if (hr < 0) return new(VmStates.Unknown, $"HcsGetComputeSystemProperties: 0x{hr:X8}");
                hr = HcsWaitForOperationResult(op, timeoutMs, out var doc);
                string? text = null;
                if (doc != IntPtr.Zero)
                {
                    text = Marshal.PtrToStringUni(doc);
                    Marshal.FreeCoTaskMem(doc); // like hcsshim
                }
                if (IsNotFound(hr)) return new(VmStates.Off, null);
                if (hr < 0) return new(VmStates.Unknown, $"HCS: 0x{hr:X8} {text}".Trim());
                return new(ParseState(text), null);
            }
            finally { HcsCloseOperation(op); }
        }
        finally { HcsCloseComputeSystem(cs); }
    }

    private static string ParseState(string? json)
    {
        if (string.IsNullOrEmpty(json)) return VmStates.Running;
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.TryGetProperty("State", out var s) && s.ValueKind == JsonValueKind.String)
                return s.GetString() is { Length: > 0 } v ? v : VmStates.Running;
        }
        catch (JsonException) { }
        return VmStates.Running; // same as the module: if it exists and reports no state, it is running
    }
}

public static class RamProbe
{
    /// <summary>RAM a lightweight VM takes on the host (working set of vmmemLumenBox-name). Null if there is no process.</summary>
    public static long? GetVmmemMB(string instanceName)
    {
        Process[] list;
        try { list = Process.GetProcessesByName("vmmemLumenBox-" + instanceName); }
        catch { return null; }
        try
        {
            if (list.Length == 0) return null;
            return list[0].WorkingSet64 / (1024 * 1024);
        }
        catch { return null; }
        finally { foreach (var p in list) p.Dispose(); }
    }
}

public static class NetProbe
{
    public static async Task<bool> TcpOpenAsync(string host, int port, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var client = new TcpClient();
        try
        {
            if (IPAddress.TryParse(host, out var ip))
                await client.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
            else
                await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Host IPv4 addresses on the network (no vEthernet, loopback or APIPA), like Get-LbHostLanIPs. The ones with a gateway first.</summary>
    public static List<string> HostLanAddresses()
    {
        var result = new List<(string ip, bool gw)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (ni.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase)) continue;
                var props = ni.GetIPProperties();
                bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var s = ua.Address.ToString();
                    if (s.StartsWith("169.254.") || s.StartsWith("127.")) continue;
                    result.Add((s, gw));
                }
            }
        }
        catch { }
        return result.OrderByDescending(r => r.gw).Select(r => r.ip).Distinct().ToList();
    }
}

/// <summary>
/// Probes concurrent Windows user sessions (WTS API) and local Windows accounts (NetUserEnum).
/// Used by the "Session" backend (DuoStream-style multi-seat sessions on the host).
/// </summary>
public static class SessionProbe
{
    public readonly record struct SessionState(string State, int? SessionId, string? Detail);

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
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTS_SESSION_INFOW
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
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

    private const uint UF_ACCOUNTDISABLE = 0x0002;
    private const uint FILTER_NORMAL_ACCOUNT = 0x0002;

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessionsW(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, int sessionId, WTS_INFO_CLASS wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserEnum(string? servername, int level, uint filter, out IntPtr bufptr, int prefmaxlen, out int entriesread, out int totalentries, ref int resume_handle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private static string? GetSessionUserName(int sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSUserName, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    /// <summary>Finds an active, connected, or disconnected interactive Windows session for the given local username.</summary>
    public static SessionState GetState(string? windowsUser)
    {
        if (string.IsNullOrWhiteSpace(windowsUser)) return new(VmStates.Unknown, null, "No WindowsUser in instance.json.");
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var ptr, out int count))
            return new(VmStates.Unknown, null, $"WTSEnumerateSessions failed ({Marshal.GetLastWin32Error()}).");
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFOW>();
            int? activeId = null;
            int? connectedId = null;
            int? disconnectedId = null;
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFOW>(ptr + i * size);
                if (info.SessionId <= 0) continue;
                var user = GetSessionUserName(info.SessionId);
                if (!string.Equals(user, windowsUser, StringComparison.OrdinalIgnoreCase)) continue;
                if (info.State == WTS_CONNECTSTATE_CLASS.WTSActive) { activeId = info.SessionId; break; }
                if (info.State == WTS_CONNECTSTATE_CLASS.WTSConnected) connectedId ??= info.SessionId;
                else if (info.State == WTS_CONNECTSTATE_CLASS.WTSDisconnected) disconnectedId ??= info.SessionId;
            }
            if (activeId is int aid) return new(VmStates.Running, aid, null);
            if (connectedId is int cid) return new(VmStates.Running, cid, null);
            if (disconnectedId is int did)
                return new(VmStates.Running, did, "Session disconnected (background)");
            return new(VmStates.Off, null, null);
        }
        finally { WTSFreeMemory(ptr); }
    }

    /// <summary>Total working set (MB) of all processes running in the given Windows session.</summary>
    public static long? GetSessionRamMB(int sessionId)
    {
        if (sessionId <= 0) return null;
        long bytes = 0;
        bool any = false;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.SessionId != sessionId) continue;
                    bytes += p.WorkingSet64;
                    any = true;
                }
                catch { }
            }
        }
        return any ? bytes / (1024 * 1024) : null;
    }

    private static readonly HashSet<string> BuiltInExcluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount",
    };

    private static bool IsBuiltInLocalAccount(string username)
    {
        if (BuiltInExcluded.Contains(username)) return true;
        try
        {
            var sid = new NTAccount(Environment.MachineName, username).Translate(typeof(SecurityIdentifier)).Value;
            // Exclude localized built-in Administrator (-500), Guest (-501), DefaultAccount (-503), WDAGUtilityAccount (-504).
            return sid.EndsWith("-500", StringComparison.Ordinal)
                || sid.EndsWith("-501", StringComparison.Ordinal)
                || sid.EndsWith("-503", StringComparison.Ordinal)
                || sid.EndsWith("-504", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>Lists enabled local Windows user accounts suitable for Session instances.</summary>
    public static List<string> ListLocalUsers()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        int resume = 0;
        int size = Marshal.SizeOf<USER_INFO_1>();
        for (int page = 0; page < 64; page++)
        {
            int rc = NetUserEnum(null, 1, FILTER_NORMAL_ACCOUNT, out var buf, -1, out int read, out _, ref resume);
            if (rc != 0 && rc != 234) break; // 0 = NERR_Success, 234 = ERROR_MORE_DATA
            try
            {
                if (buf != IntPtr.Zero)
                {
                    for (int i = 0; i < read; i++)
                    {
                        var u = Marshal.PtrToStructure<USER_INFO_1>(buf + i * size);
                        if (string.IsNullOrWhiteSpace(u.usri1_name)) continue;
                        if ((u.usri1_flags & UF_ACCOUNTDISABLE) != 0) continue;
                        if (IsBuiltInLocalAccount(u.usri1_name)) continue;
                        if (seen.Add(u.usri1_name)) list.Add(u.usri1_name);
                    }
                }
            }
            finally { if (buf != IntPtr.Zero) NetApiBufferFree(buf); }
            if (rc != 234) break;
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }
}
