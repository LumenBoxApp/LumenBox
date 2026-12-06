using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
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
            await client.ConnectAsync(IPAddress.Parse(host), port, cts.Token).ConfigureAwait(false);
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
