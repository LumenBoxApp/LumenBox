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
    private readonly Dictionary<string, (DateTime At, Dictionary<int, (DateTime StartUtc, TimeSpan Cpu)> Pids)> _sessionCpuPrev = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Samples all running VMs and concurrent Windows sessions in a single PDH collection pass.</summary>
    public Dictionary<string, Sample> MeasureAll(IReadOnlyDictionary<string, string?> vms, IReadOnlyDictionary<string, int> sessions)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, Sample>(StringComparer.OrdinalIgnoreCase);
            if (vms.Count == 0 && sessions.Count == 0)
            {
                _cpuPrev.Clear();
                _sessionCpuPrev.Clear();
                return result;
            }

            var now = DateTime.UtcNow;
            int cpus = Environment.ProcessorCount;

            // GPU: a single PDH collection for both VMs and Sessions so rate counters share one consistent interval.
            Dictionary<(int Pid, string Engine), double>? gpuPerEngine = null;
            Dictionary<int, long>? memByPid = null;
            if (_pdhReady && PdhCollectQueryData(_query) == 0)
            {
                if (_pdhPrimed) gpuPerEngine = ReadGpuUtilPerEngine();
                memByPid = ReadGpuMem();
                _pdhPrimed = true;
            }

            // ── HCS VMs ──
            if (vms.Count > 0)
            {
                Dictionary<int, double>? gpuByPid = gpuPerEngine?
                    .GroupBy(kv => kv.Key.Pid)
                    .ToDictionary(g => g.Key, g => g.Max(kv => kv.Value));
                var pidByVmId = MapVmwp();

                foreach (var (name, vmId) in vms)
                {
                    double? cpu = null;
                    Process[] procs;
                    try { procs = Process.GetProcessesByName("vmmemLumenBox-" + name); }
                    catch { procs = []; }
                    try
                    {
                        if (procs.Length > 0)
                        {
                            var t = procs[0].TotalProcessorTime;
                            if (_cpuPrev.TryGetValue(name, out var prev) && now > prev.At)
                                cpu = Math.Clamp((t - prev.Cpu).TotalMilliseconds / ((now - prev.At).TotalMilliseconds * cpus) * 100, 0, 100);
                            _cpuPrev[name] = (now, t);
                        }
                        else _cpuPrev.Remove(name);
                    }
                    catch { }
                    finally { foreach (var p in procs) p.Dispose(); }

                    double? gpu = null; long? mem = null;
                    if (vmId is not null && pidByVmId.TryGetValue(vmId, out var pid))
                    {
                        if (gpuByPid is not null) gpu = gpuByPid.TryGetValue(pid, out var g) ? Math.Clamp(g, 0, 100) : 0;
                        if (memByPid is not null) mem = memByPid.TryGetValue(pid, out var mb) ? mb : 0;
                    }
                    result[name] = new Sample(cpu, gpu, mem);
                }
            }
            foreach (var stale in _cpuPrev.Keys.Where(k => !vms.ContainsKey(k)).ToList()) _cpuPrev.Remove(stale);

            // ── Concurrent Windows Sessions ──
            if (sessions.Count > 0)
            {
                var targetSids = sessions.Values.Where(s => s > 0).ToHashSet();
                var bySession = new Dictionary<int, Dictionary<int, (DateTime StartUtc, TimeSpan Cpu)>>();
                var pidsBySession = new Dictionary<int, List<int>>();
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        try
                        {
                            int sid = p.SessionId;
                            if (!targetSids.Contains(sid)) continue;
                            if (!pidsBySession.TryGetValue(sid, out var pidList))
                                pidsBySession[sid] = pidList = [];
                            pidList.Add(p.Id);

                            var cpuTime = p.TotalProcessorTime;
                            DateTime startUtc = DateTime.MinValue;
                            try { startUtc = p.StartTime.ToUniversalTime(); } catch { }
                            if (!bySession.TryGetValue(sid, out var map))
                                bySession[sid] = map = new Dictionary<int, (DateTime, TimeSpan)>();
                            map[p.Id] = (startUtc, cpuTime);
                        }
                        catch { }
                    }
                }

                // Group per-engine GPU utilization by PID for fast lookup.
                Dictionary<int, List<(string Engine, double Value)>>? enginesByPid = null;
                if (gpuPerEngine is not null)
                {
                    enginesByPid = new Dictionary<int, List<(string, double)>>();
                    foreach (var ((pid, engine), val) in gpuPerEngine)
                    {
                        if (!enginesByPid.TryGetValue(pid, out var list))
                            enginesByPid[pid] = list = [];
                        list.Add((engine, val));
                    }
                }

                foreach (var (name, sid) in sessions)
                {
                    double? cpu = null;
                    double? gpu = null;
                    long? mem = null;
                    if (pidsBySession.TryGetValue(sid, out var pids))
                    {
                        var curMap = bySession.GetValueOrDefault(sid) ?? new Dictionary<int, (DateTime, TimeSpan)>();
                        if (_sessionCpuPrev.TryGetValue(name, out var prev) && now > prev.At)
                        {
                            double wallMs = (now - prev.At).TotalMilliseconds;
                            double maxDeltaMs = wallMs * cpus;
                            double deltaMs = 0;
                            foreach (var (pid, (startUtc, cpuTime)) in curMap)
                            {
                                if (prev.Pids.TryGetValue(pid, out var pPrev) && pPrev.StartUtc == startUtc)
                                {
                                    var d = (cpuTime - pPrev.Cpu).TotalMilliseconds;
                                    if (d > 0) deltaMs += d;
                                }
                                else if (startUtc != DateTime.MinValue && startUtc >= prev.At)
                                {
                                    deltaMs += Math.Min(cpuTime.TotalMilliseconds, maxDeltaMs);
                                }
                            }
                            cpu = Math.Clamp(deltaMs / maxDeltaMs * 100, 0, 100);
                        }
                        _sessionCpuPrev[name] = (now, curMap);

                        if (enginesByPid is not null)
                        {
                            // Sum utilization per engine across all session PIDs and take the busiest engine (like Task Manager).
                            var engineTotals = new Dictionary<string, double>(StringComparer.Ordinal);
                            foreach (var pid in pids)
                            {
                                if (!enginesByPid.TryGetValue(pid, out var list)) continue;
                                foreach (var (eng, v) in list)
                                    engineTotals[eng] = engineTotals.GetValueOrDefault(eng) + v;
                            }
                            gpu = engineTotals.Count > 0 ? Math.Clamp(engineTotals.Values.Max(), 0, 100) : 0;
                        }
                        if (memByPid is not null)
                        {
                            long m = 0;
                            foreach (var pid in pids) if (memByPid.TryGetValue(pid, out var v)) m += v;
                            mem = m;
                        }
                    }
                    else _sessionCpuPrev.Remove(name);
                    result[name] = new Sample(cpu, gpu, mem);
                }
            }
            foreach (var stale in _sessionCpuPrev.Keys.Where(k => !sessions.ContainsKey(k)).ToList()) _sessionCpuPrev.Remove(stale);

            return result;
        }
    }

    /// <summary>Samples all the VMs at once. vms: name → VmId (only the running ones).</summary>
    public Dictionary<string, Sample> Measure(IReadOnlyDictionary<string, string?> vms) =>
        MeasureAll(vms, new Dictionary<string, int>());

    /// <summary>Samples concurrent Windows user sessions (name -> SessionId) using process CPU time and PDH GPU counters.</summary>
    public Dictionary<string, Sample> MeasureSessions(IReadOnlyDictionary<string, int> sessions) =>
        MeasureAll(new Dictionary<string, string?>(), sessions);

    [GeneratedRegex(@"pid_(\d+)_(.*_eng_\d+)_engtype_", RegexOptions.CultureInvariant)]
    private static partial Regex EngineName();
    [GeneratedRegex(@"pid_(\d+)_", RegexOptions.CultureInvariant)]
    private static partial Regex PidName();

    private Dictionary<(int Pid, string Engine), double> ReadGpuUtilPerEngine()
    {
        // Per process and engine its instances are added up.
        var perEngine = new Dictionary<(int Pid, string Engine), double>();
        foreach (var (name, value) in ReadArray(_gpuUtil))
        {
            var m = EngineName().Match(name);
            if (!m.Success) continue;
            var key = (int.Parse(m.Groups[1].Value), m.Groups[2].Value);
            perEngine[key] = perEngine.GetValueOrDefault(key) + value;
        }
        return perEngine;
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
        lock (_gate)
        {
            _pdhReady = false;
            _pdhPrimed = false;
            if (_query != IntPtr.Zero) { PdhCloseQuery(_query); _query = IntPtr.Zero; }
        }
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
