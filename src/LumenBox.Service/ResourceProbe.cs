using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LumenBox.Service;

/// <summary>
/// CPU and GPU of each lightweight VM, measured from the host (like Task Manager):
///  - CPU: the CPU time of the vmmemLumenBox-&lt;name&gt; process, which is where Windows charges the VM's virtual CPUs.
///  - GPU: the "GPU Engine" counters of the VM's vmwp.exe process (the one with its VmId on the command line),
///    which is where Windows charges the GPU-PV work. Per process: the busiest engine (sum of its instances).
/// Each sample is the average since the previous one: the first time there is no value.
/// </summary>
sealed partial class ResourceProbe : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTime At, TimeSpan Cpu)> _cpuPrev = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string?> _vmwpVmId = new();
    private IntPtr _query, _gpuUtil, _gpuMem;
    private bool _pdhReady, _pdhPrimed;

    public sealed record Sample(double? CpuPercent, double? GpuPercent, long? GpuMemMB);

    public ResourceProbe()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0
                && PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuUtil) == 0
                && PdhAddEnglishCounterW(_query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _gpuMem) == 0)
                _pdhReady = true;
            else Log.Warn("I couldn't open the GPU counters: GPU usage will show as “not available”.");
        }
        catch (Exception ex) { Log.Warn("GPU counters not available: " + ex.Message); }
    }

    /// <summary>Samples all the VMs at once. vms: name → VmId (only the running ones).</summary>
    public Dictionary<string, Sample> Measure(IReadOnlyDictionary<string, string?> vms)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, Sample>(StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;
            int cpus = Environment.ProcessorCount;

            // GPU: a single counter read for all of them.
            Dictionary<int, double>? gpuByPid = null;
            Dictionary<int, long>? memByPid = null;
            if (_pdhReady && PdhCollectQueryData(_query) == 0)
            {
                if (_pdhPrimed) gpuByPid = ReadGpuUtil();
                memByPid = ReadGpuMem();
                _pdhPrimed = true;
            }
            var pidByVmId = MapVmwp();

            foreach (var (name, vmId) in vms)
            {
                double? cpu = null;
                var p = Process.GetProcessesByName("vmmemLumenBox-" + name).FirstOrDefault();
                if (p is not null)
                {
                    try
                    {
                        var t = p.TotalProcessorTime;
                        if (_cpuPrev.TryGetValue(name, out var prev) && now > prev.At)
                            cpu = Math.Clamp((t - prev.Cpu).TotalMilliseconds / ((now - prev.At).TotalMilliseconds * cpus) * 100, 0, 100);
                        _cpuPrev[name] = (now, t);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                else _cpuPrev.Remove(name);

                double? gpu = null; long? mem = null;
                if (vmId is not null && pidByVmId.TryGetValue(vmId, out var pid))
                {
                    if (gpuByPid is not null) gpu = gpuByPid.TryGetValue(pid, out var g) ? Math.Clamp(g, 0, 100) : 0;
                    if (memByPid is not null) mem = memByPid.TryGetValue(pid, out var mb) ? mb : 0;
                }
                result[name] = new Sample(cpu, gpu, mem);
            }
            return result;
        }
    }

    [GeneratedRegex(@"pid_(\d+)_.*_(eng_\d+)_engtype_", RegexOptions.CultureInvariant)]
    private static partial Regex EngineName();
    [GeneratedRegex(@"pid_(\d+)_", RegexOptions.CultureInvariant)]
    private static partial Regex PidName();

    private Dictionary<int, double> ReadGpuUtil()
    {
        // Per process and engine its instances are added up; the process % is that of its busiest engine.
        var perEngine = new Dictionary<(int, string), double>();
        foreach (var (name, value) in ReadArray(_gpuUtil))
        {
            var m = EngineName().Match(name);
            if (!m.Success) continue;
            var key = (int.Parse(m.Groups[1].Value), m.Groups[2].Value);
            perEngine[key] = perEngine.GetValueOrDefault(key) + value;
        }
        return perEngine.GroupBy(kv => kv.Key.Item1).ToDictionary(g => g.Key, g => g.Max(kv => kv.Value));
    }

    private Dictionary<int, long> ReadGpuMem()
    {
        var d = new Dictionary<int, long>();
        foreach (var (name, value) in ReadArray(_gpuMem))
        {
            var m = PidName().Match(name);
            if (m.Success) { var pid = int.Parse(m.Groups[1].Value); d[pid] = d.GetValueOrDefault(pid) + (long)(value / (1024 * 1024)); }
        }
        return d;
    }

    /// <summary>VmId (uppercase) → pid of its vmwp.exe. The vmwp command line starts with the VmId.</summary>
    private Dictionary<string, int> MapVmwp()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var alive = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("vmwp"))
        {
            using (p)
            {
                alive.Add(p.Id);
                if (!_vmwpVmId.TryGetValue(p.Id, out var id)) _vmwpVmId[p.Id] = id = ReadVmId(p.Id);
                if (id is not null) map[id] = p.Id;
            }
        }
        foreach (var dead in _vmwpVmId.Keys.Where(k => !alive.Contains(k)).ToList()) _vmwpVmId.Remove(dead);
        return map;
    }

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}")]
    private static partial Regex Guid();

    private static string? ReadVmId(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            int len = 0;
            NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out len);
            if (len <= 0 || len > 65536) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, len, out _) != 0) return null;
                // UNICODE_STRING { ushort Length; ushort MaximumLength; (pad) IntPtr Buffer }
                var strLen = (ushort)Marshal.ReadInt16(buf);
                var strPtr = Marshal.ReadIntPtr(buf, IntPtr.Size);
                var cmd = Marshal.PtrToStringUni(strPtr, strLen / 2);
                var m = Guid().Match(cmd ?? "");
                return m.Success ? m.Value.ToUpperInvariant() : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    private static List<(string Name, double Value)> ReadArray(IntPtr counter)
    {
        var list = new List<(string, double)>();
        uint size = 0, count = 0;
        uint st = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, IntPtr.Zero);
        if (st != PDH_MORE_DATA || size == 0) return list;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, buf) != 0) return list;
            int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(buf + i * itemSize);
                if (item.CStatus is 0 or 1) list.Add((Marshal.PtrToStringUni(item.szName) ?? "", item.doubleValue));   // PDH_CSTATUS_VALID_DATA / NEW_DATA
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) { PdhCloseQuery(_query); _query = IntPtr.Zero; }
    }

    // ── P/Invoke ──
    private const uint PDH_FMT_DOUBLE = 0x00000200, PDH_FMT_NOCAP100 = 0x00008000, PDH_MORE_DATA = 0x800007D2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public IntPtr szName;
        public uint CStatus;
        public double doubleValue;   // the PDH_FMT_COUNTERVALUE union is 8-aligned: it falls in the same place here
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr h, int infoClass, IntPtr info, int infoLength, out int returnLength);
}
