using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Per-session controller isolation (HIDMaestro-style) using Windows PnP DEVPKEY_Device_SessionId:
///  - Automatically pins physical gamepads to the active console session while any Session user is running,
///    preventing remote players from receiving host controller input (and vice versa).
///  - Automatically detects newly spawned ViGEmBus virtual controllers and binds them to the active
///    streaming Session user's SessionId (and all child HID/XUSB devnodes).
///  - Supports explicit per-device assignments persisted in &lt;StorageRoot&gt;\gamepads.json.
/// </summary>
sealed class GamepadIsolator : IDisposable
{
    private readonly string _storePath;
    private readonly object _gate = new();
    private readonly object _notifyGate = new();
    private readonly HashSet<string> _autoPinned = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, uint> _autoVigemPinned = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _assignments = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _lastRunningSessions = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DateTime?> _lastStreamingSessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private IntPtr _notifyHandle;
    private CM_NOTIFY_CALLBACK? _pnpCallback;
    private int _reconcileQueued;
    private bool _disposed;

    public GamepadIsolator(string storageRoot)
    {
        _storePath = Path.Combine(storageRoot, "gamepads.json");
        CleanupGhostVigemNodes();
        RegisterPnpNotification();
    }

    public List<GamepadInfo> ListGamepads()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return EnumerateAllGamepads()
                .Select(g => new GamepadInfo
                {
                    InstanceId = g.InstanceId,
                    Name = g.Name,
                    IsVirtual = g.IsVirtual,
                    SessionId = ReadSessionId(g.DevInst),
                    AssignedTo = _assignments.TryGetValue(g.InstanceId, out var target) ? target : "",
                })
                .ToList();
        }
    }

    public (bool Ok, string Message) Assign(string? instanceId, string? target, IReadOnlyDictionary<string, int> activeSessions)
    {
        var id = instanceId?.Trim() ?? "";
        if (id.Length == 0) return (false, "Missing controller device ID.");

        lock (_gate)
        {
            EnsureLoaded();
            if (CM_Locate_DevNodeW(out uint dn, id, 0) != CR_SUCCESS)
                return (false, "That controller is no longer connected.");

            var t = target?.Trim() ?? "";
            if (t.Length == 0)
            {
                _assignments.Remove(id);
                _autoPinned.Remove(id);
                _autoVigemPinned.Remove(id);
                SaveAssignments();
                SetSessionIdRecursive(dn, null);
                return (true, "Controller returned to automatic/shared mode.");
            }

            _assignments[id] = t;
            _autoPinned.Remove(id);
            SaveAssignments();

            uint? sid = ResolveTargetSessionId(t, activeSessions);
            if (sid is uint s)
            {
                SetSessionIdRecursive(dn, s);
                return (true, $"Controller isolated to session {s} ({t}).");
            }
            SetSessionIdRecursive(dn, null);
            return (true, $"Controller assigned to '{t}' (will isolate automatically when started).");
        }
    }

    /// <summary>
    /// Called periodically by UsageMonitor (10 s safety net) and immediately on HID PnP arrival:
    /// keeps physical and virtual ViGEmBus controllers isolated across active Windows sessions,
    /// and clears automatic pins when no Session users are running.
    /// </summary>
    public void Reconcile(IReadOnlyDictionary<string, int> runningSessions, IReadOnlyDictionary<string, DateTime?> streamingSessions)
    {
        lock (_gate)
        {
            _lastRunningSessions = new Dictionary<string, int>(runningSessions, StringComparer.OrdinalIgnoreCase);
            _lastStreamingSessions = new Dictionary<string, DateTime?>(streamingSessions, StringComparer.OrdinalIgnoreCase);
            ReconcileLocked(_lastRunningSessions, _lastStreamingSessions);
        }
    }

    private void ReconcileLocked(IReadOnlyDictionary<string, int> runningSessions, IReadOnlyDictionary<string, DateTime?> streamingSessions)
    {
        EnsureLoaded();
            var pads = EnumerateAllGamepads();
            var liveIds = pads.Select(p => p.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Drop stale auto-tracking for unplugged controllers.
            _autoPinned.RemoveWhere(id => !liveIds.Contains(id));
            foreach (var k in _autoVigemPinned.Keys.Where(k => !liveIds.Contains(k)).ToList())
                _autoVigemPinned.Remove(k);

            uint consoleSid = WTSGetActiveConsoleSessionId();
            bool anySessionRunning = runningSessions.Count > 0;

            // Apply explicit user assignments first.
            foreach (var p in pads)
            {
                if (!_assignments.TryGetValue(p.InstanceId, out var target)) continue;
                uint? desired = ResolveTargetSessionId(target, runningSessions);
                uint? current = ReadSessionId(p.DevInst);
                if (desired != current) SetSessionIdRecursive(p.DevInst, desired);
            }

            if (!anySessionRunning)
            {
                // Restore automatic pins when no Session users are active.
                foreach (var p in pads)
                {
                    if (_assignments.ContainsKey(p.InstanceId)) continue;
                    if (_autoPinned.Remove(p.InstanceId) || _autoVigemPinned.Remove(p.InstanceId))
                        SetSessionIdRecursive(p.DevInst, null);
                }
                return;
            }

            // 1. Physical controllers without manual assignment -> pin to active console session.
            if (consoleSid is > 0 and < 0xFFFFFFFF)
            {
                foreach (var p in pads)
                {
                    if (p.IsVirtual || _assignments.ContainsKey(p.InstanceId)) continue;
                    if (ReadSessionId(p.DevInst) != consoleSid)
                    {
                        if (SetSessionIdRecursive(p.DevInst, consoleSid))
                        {
                            _autoPinned.Add(p.InstanceId);
                            Log.Info($"Gamepad isolation: pinned physical controller '{p.Name}' ({p.InstanceId}) to console session {consoleSid}.");
                        }
                    }
                    else
                    {
                        _autoPinned.Add(p.InstanceId);
                    }
                }
            }

            // 2. Virtual ViGEmBus controllers -> bind unassigned new children to active streaming Session user.
            var activeStreamingSids = streamingSessions
                .Where(kv => runningSessions.ContainsKey(kv.Key))
                .Select(kv => (Name: kv.Key, Sid: (uint)runningSessions[kv.Key], Since: kv.Value ?? DateTime.MinValue))
                .OrderByDescending(x => x.Since)
                .ToList();

            foreach (var p in pads)
            {
                if (!p.IsVirtual || _assignments.ContainsKey(p.InstanceId)) continue;
                if (_autoVigemPinned.TryGetValue(p.InstanceId, out uint pinnedSid))
                {
                    // Keep pinned if that session is still running; otherwise clear so a new session can claim it.
                    if (runningSessions.Values.Any(s => (uint)s == pinnedSid))
                    {
                        if (ReadSessionId(p.DevInst) != pinnedSid)
                            SetSessionIdRecursive(p.DevInst, pinnedSid);
                        continue;
                    }
                    _autoVigemPinned.Remove(p.InstanceId);
                }

                if (ReadSessionId(p.DevInst) is uint existing && existing > 0) continue;

                // Attribute to the most recently started streaming Session user (or the sole active streaming session).
                if (activeStreamingSids.Count > 0)
                {
                    var owner = activeStreamingSids[0];
                    if (SetSessionIdRecursive(p.DevInst, owner.Sid))
                    {
                        _autoVigemPinned[p.InstanceId] = owner.Sid;
                        Log.Info($"Gamepad isolation: bound virtual controller '{p.Name}' ({p.InstanceId}) to '{owner.Name}' (session {owner.Sid}).");
                    }
                }
            }
    }

    /// <summary>Clears all automatic DEVPKEY_Device_SessionId pins and unregisters PnP notifications on service shutdown.</summary>
    public void ClearAutoPins()
    {
        UnregisterPnpNotification();
        lock (_gate)
        {
            foreach (var id in _autoPinned.Concat(_autoVigemPinned.Keys).ToList())
            {
                if (CM_Locate_DevNodeW(out uint dn, id, 0) == CR_SUCCESS)
                    SetSessionIdRecursive(dn, null);
            }
            _autoPinned.Clear();
            _autoVigemPinned.Clear();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        ClearAutoPins();
    }

    private void RegisterPnpNotification()
    {
        try
        {
            HidD_GetHidGuid(out Guid hidGuid);
            var filter = new CM_NOTIFY_FILTER
            {
                cbSize = (uint)Marshal.SizeOf<CM_NOTIFY_FILTER>(),
                Flags = 0,
                FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
                Reserved = 0,
                ClassGuid = hidGuid,
            };
            _pnpCallback = OnPnpNotification;
            int cr = CM_Register_Notification(ref filter, IntPtr.Zero, _pnpCallback, out IntPtr handle);
            if (cr == CR_SUCCESS)
                _notifyHandle = handle;
            else
                Log.Warn($"Gamepad isolation: CM_Register_Notification failed (CR 0x{cr:X}); relying on 10 s Reconcile.");
        }
        catch (Exception ex)
        {
            Log.Warn("Gamepad isolation: could not register PnP notification: " + ex.Message);
        }
    }

    private void UnregisterPnpNotification()
    {
        IntPtr handle;
        lock (_notifyGate)
        {
            handle = _notifyHandle;
            _notifyHandle = IntPtr.Zero;
        }
        if (handle != IntPtr.Zero)
        {
            try { CM_Unregister_Notification(handle); }
            catch { }
        }
        _pnpCallback = null;
    }

    private uint OnPnpNotification(IntPtr hNotify, IntPtr context, int action, IntPtr eventData, uint eventDataSize)
    {
        if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL && !Volatile.Read(ref _disposed))
        {
            if (Interlocked.CompareExchange(ref _reconcileQueued, 1, 0) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static state => ((GamepadIsolator)state!).RunPnpReconcile(), this);
        }
        return 0;
    }

    private void RunPnpReconcile()
    {
        try
        {
            if (Volatile.Read(ref _disposed)) return;
            lock (_gate)
            {
                if (_disposed) return;
                ReconcileLocked(_lastRunningSessions, _lastStreamingSessions);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Gamepad isolation PnP reconcile: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _reconcileQueued, 0);
        }
    }

    /// <summary>Removes stale non-present (ghost) ViGEmBus child devnodes left over from previous runs.</summary>
    private static void CleanupGhostVigemNodes()
    {
        try
        {
            var busIds = FindVigemBusDeviceIds();
            if (busIds.Count == 0) return;
            var busSet = new HashSet<string>(busIds, StringComparer.OrdinalIgnoreCase);

            if (CM_Get_Device_ID_List_SizeW(out uint len, null, 0) != CR_SUCCESS || len == 0) return;
            IntPtr buf = Marshal.AllocHGlobal((int)len * 2);
            int removed = 0;
            try
            {
                if (CM_Get_Device_ID_ListW(null, buf, len, 0) != CR_SUCCESS) return;
                int offset = 0;
                while (offset < (int)len)
                {
                    string? id = Marshal.PtrToStringUni(buf + offset * 2);
                    if (string.IsNullOrEmpty(id)) break;
                    offset += id.Length + 1;

                    if (busSet.Contains(id)) continue;
                    // Skip live/present devnodes; only clean up DN_NOT_PRESENT phantom nodes.
                    if (CM_Locate_DevNodeW(out _, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS) continue;
                    if (CM_Locate_DevNodeW(out uint phantomDn, id, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) continue;

                    if (!IsVigemDescendant(phantomDn, busSet)) continue;
                    if (CM_Uninstall_DevNode(phantomDn, 0) == CR_SUCCESS)
                        removed++;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }

            if (removed > 0)
                Log.Info($"Gamepad isolation: removed {removed} ghost ViGEmBus PnP devnode(s) on startup.");
        }
        catch (Exception ex)
        {
            Log.Warn("Gamepad isolation ghost cleanup: " + ex.Message);
        }
    }

    private static bool IsVigemDescendant(uint devInst, HashSet<string> vigemBusIds)
    {
        uint cur = devInst;
        for (int depth = 0; depth < 3; depth++)
        {
            string? parentId = ReadStringProp(cur, DEVPKEY_Device_Parent);
            if (string.IsNullOrEmpty(parentId)) return false;
            if (vigemBusIds.Contains(parentId)) return true;
            if (CM_Locate_DevNodeW(out uint parentDn, parentId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
                CM_Locate_DevNodeW(out parentDn, parentId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
                return false;
            cur = parentDn;
        }
        return false;
    }

    private static uint? ResolveTargetSessionId(string target, IReadOnlyDictionary<string, int> activeSessions)
    {
        if (target.Equals("console", StringComparison.OrdinalIgnoreCase))
        {
            uint c = WTSGetActiveConsoleSessionId();
            return c is > 0 and < 0xFFFFFFFF ? c : null;
        }
        return activeSessions.TryGetValue(target, out int sid) && sid > 0 ? (uint)sid : null;
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_storePath))
                _assignments = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_storePath), Protocol.Json)
                               ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch { _assignments = new(StringComparer.OrdinalIgnoreCase); }
    }

    private void SaveAssignments()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            File.WriteAllText(_storePath, JsonSerializer.Serialize(_assignments, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Warn("Could not save gamepads.json: " + ex.Message); }
    }

    // ───────────────────────── PnP & HID Discovery ─────────────────────────

    private sealed record DetectedPad(string InstanceId, string Name, uint DevInst, bool IsVirtual);

    private static List<DetectedPad> EnumerateAllGamepads()
    {
        var result = new Dictionary<string, DetectedPad>(StringComparer.OrdinalIgnoreCase);

        // 1. Discover ViGEmBus virtual controller children first.
        var vigemChildIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var busId in FindVigemBusDeviceIds())
        {
            if (CM_Locate_DevNodeW(out uint busDn, busId, 0) != CR_SUCCESS) continue;
            if (CM_Get_Child(out uint ch, busDn, 0) != CR_SUCCESS) continue;
            while (ch != 0)
            {
                var id = GetDeviceId(ch);
                if (!string.IsNullOrEmpty(id))
                {
                    vigemChildIds.Add(id);
                    var friendly = ReadStringProp(ch, DEVPKEY_Device_FriendlyName)
                                ?? ReadStringProp(ch, DEVPKEY_Device_DeviceDesc)
                                ?? "Virtual Controller (ViGEmBus)";
                    result[id] = new DetectedPad(id, friendly, ch, IsVirtual: true);
                }
                if (CM_Get_Sibling(out uint sib, ch, 0) != CR_SUCCESS) break;
                ch = sib;
            }
        }

        // 2. Discover physical HID gamepads / joysticks (UsagePage 0x01, Usage 0x04 or 0x05).
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr devInfo = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo != IntPtr.Zero && devInfo != new IntPtr(-1))
        {
            try
            {
                var iface = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, i, ref iface); i++)
                {
                    uint req = 0;
                    SetupDiGetDeviceInterfaceDetailW(devInfo, ref iface, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req == 0 || req > 8192) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)req);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        var devData = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                        if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref iface, detailBuf, req, out _, ref devData))
                            continue;

                        string? devPath = Marshal.PtrToStringUni(detailBuf + 4);
                        if (string.IsNullOrEmpty(devPath) || !IsHidGamepad(devPath)) continue;

                        string? hidId = GetDeviceId(devData.DevInst);
                        if (string.IsNullOrEmpty(hidId)) continue;

                        // Walk up to USB/parent device if it's a direct HID child of a controller or ViGEm child.
                        uint targetDn = devData.DevInst;
                        string targetId = hidId;
                        if (CM_Get_Parent(out uint parentDn, devData.DevInst, 0) == CR_SUCCESS)
                        {
                            string? parentId = GetDeviceId(parentDn);
                            if (!string.IsNullOrEmpty(parentId) &&
                                (vigemChildIds.Contains(parentId) || parentId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) || parentId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase)))
                            {
                                targetDn = parentDn;
                                targetId = parentId;
                            }
                        }

                        if (vigemChildIds.Contains(targetId) || result.ContainsKey(targetId)) continue;
                        var name = ReadStringProp(targetDn, DEVPKEY_Device_FriendlyName)
                                ?? ReadStringProp(targetDn, DEVPKEY_Device_DeviceDesc)
                                ?? ReadStringProp(devData.DevInst, DEVPKEY_Device_FriendlyName)
                                ?? "Gamepad";
                        result[targetId] = new DetectedPad(targetId, name, targetDn, IsVirtual: false);
                    }
                    finally { Marshal.FreeHGlobal(detailBuf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(devInfo); }
        }

        return result.Values.OrderBy(p => p.IsVirtual).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> FindVigemBusDeviceIds()
    {
        var ids = new List<string>();
        if (CM_Get_Device_ID_List_SizeW(out uint len, null, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS || len == 0)
            return ids;
        IntPtr buf = Marshal.AllocHGlobal((int)len * 2);
        try
        {
            if (CM_Get_Device_ID_ListW(null, buf, len, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS)
                return ids;
            int offset = 0;
            while (offset < (int)len)
            {
                string? s = Marshal.PtrToStringUni(buf + offset * 2);
                if (string.IsNullOrEmpty(s)) break;
                offset += s.Length + 1;
                if (s.StartsWith("ROOT\\SYSTEM\\", StringComparison.OrdinalIgnoreCase) &&
                    CM_Locate_DevNodeW(out uint dn, s, 0) == CR_SUCCESS)
                {
                    var desc = ReadStringProp(dn, DEVPKEY_Device_DeviceDesc) ?? ReadStringProp(dn, DEVPKEY_Device_FriendlyName) ?? "";
                    if (desc.Contains("ViGEm", StringComparison.OrdinalIgnoreCase))
                        ids.Add(s);
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return ids;
    }

    private static bool IsHidGamepad(string devicePath)
    {
        IntPtr h = CreateFileW(devicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        try
        {
            if (!HidD_GetPreparsedData(h, out IntPtr preparsed) || preparsed == IntPtr.Zero) return false;
            try
            {
                if (HidP_GetCaps(preparsed, out var caps) != HIDP_STATUS_SUCCESS) return false;
                return caps.UsagePage == 0x01 && (caps.Usage == 0x04 || caps.Usage == 0x05);
            }
            finally { HidD_FreePreparsedData(preparsed); }
        }
        finally { CloseHandle(h); }
    }

    private static bool SetSessionIdRecursive(uint devInst, uint? sessionId)
    {
        bool ok = SetSessionIdSingle(devInst, sessionId);
        if (CM_Get_Child(out uint ch, devInst, 0) == CR_SUCCESS)
        {
            while (ch != 0)
            {
                SetSessionIdRecursive(ch, sessionId);
                if (CM_Get_Sibling(out uint sib, ch, 0) != CR_SUCCESS) break;
                ch = sib;
            }
        }
        return ok;
    }

    private static bool SetSessionIdSingle(uint devInst, uint? sessionId)
    {
        var key = DEVPKEY_Device_SessionId;
        if (sessionId is uint sid)
        {
            IntPtr buf = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(buf, (int)sid);
                return CM_Set_DevNode_PropertyW(devInst, ref key, DEVPROP_TYPE_UINT32, buf, 4, 0) == CR_SUCCESS;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return CM_Set_DevNode_PropertyW(devInst, ref key, DEVPROP_TYPE_EMPTY, IntPtr.Zero, 0, 0) == CR_SUCCESS;
    }

    private static uint? ReadSessionId(uint devInst)
    {
        var key = DEVPKEY_Device_SessionId;
        uint sz = 4;
        IntPtr buf = Marshal.AllocHGlobal(4);
        try
        {
            if (CM_Get_DevNode_PropertyW(devInst, ref key, out uint pt, buf, ref sz, 0) == CR_SUCCESS && pt == DEVPROP_TYPE_UINT32)
            {
                uint val = (uint)Marshal.ReadInt32(buf);
                return val > 0 ? val : null;
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string? GetDeviceId(uint devInst)
    {
        var sb = new StringBuilder(512);
        return CM_Get_Device_IDW(devInst, sb, sb.Capacity, 0) == CR_SUCCESS ? sb.ToString() : null;
    }

    private static string? ReadStringProp(uint devInst, DEVPROPKEY key)
    {
        uint sz = 512;
        IntPtr buf = Marshal.AllocHGlobal((int)sz);
        try
        {
            if (CM_Get_DevNode_PropertyW(devInst, ref key, out uint pt, buf, ref sz, 0) == CR_SUCCESS && pt == DEVPROP_TYPE_STRING)
                return Marshal.PtrToStringUni(buf);
            return null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ───────────────────────── P/Invoke ─────────────────────────

    private const int CR_SUCCESS = 0;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const int CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
    private const int CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
    private const uint DEVPROP_TYPE_EMPTY = 0x00000000;
    private const uint DEVPROP_TYPE_UINT32 = 0x00000007;
    private const uint DEVPROP_TYPE_STRING = 0x00000012;
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    private static readonly DEVPROPKEY DEVPKEY_Device_SessionId = new() { fmtid = new Guid("83da6326-97a6-4088-9453-a1923f573b29"), pid = 6 };
    private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 2 };
    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
    private static readonly DEVPROPKEY DEVPKEY_Device_Parent = new() { fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), pid = 8 };

    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct CM_NOTIFY_FILTER
    {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public int FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint CM_NOTIFY_CALLBACK(IntPtr hNotify, IntPtr context, int action, IntPtr eventData, uint eventDataSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage, UsagePage;
        public ushort InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
        public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder Buffer, int BufferLen, uint ulFlags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_ListW(string? pszFilter, IntPtr Buffer, uint BufferLen, uint ulFlags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY PropertyKey, out uint PropertyType, IntPtr PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Set_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY PropertyKey, uint PropertyType, IntPtr PropertyBuffer, uint PropertyBufferSize, uint ulFlags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Register_Notification(ref CM_NOTIFY_FILTER pFilter, IntPtr pContext, CM_NOTIFY_CALLBACK pCallback, out IntPtr pNotifyContext);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Unregister_Notification(IntPtr NotifyContext);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Uninstall_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(IntPtr HidDeviceObject, out IntPtr PreparsedData);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr PreparsedData);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr PreparsedData, out HIDP_CAPS Capabilities);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, ref SP_DEVINFO_DATA DeviceInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
}
