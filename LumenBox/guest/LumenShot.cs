// LumenShot: thumbnail of the user's screen for the LumenBox app on the PC.
// It only works when asked for an image:
//   GET /shot?w=384  -> JPEG of the primary display, scaled to that width (64-1280). X-Uptime and X-Desktop headers.
//   GET /            -> "LumenShot <seconds running>".
//   GET /status      -> JSON: whether someone is playing through Sunshine (since when, app, resolution, fps) and game mode.
//   POST /input      -> App rescue mode: mouse and keyboard inside the VM, without Sunshine. Only the system capturer.
//                       X-Key header with the key in C:\LumenBox\rescue.key (without that file, nothing is accepted).
//                       Body: one command per line, ASCII only:
//                         m X Y          move the mouse to X,Y (0-65535 over the screen)
//                         d l|r|m        press button        u l|r|m   release button
//                         w N            wheel (N = 120 per step; negative is down)
//                         kd VK SC E     key down (virtual key, scan code, E=1 if extended)   ku VK SC E   key up
//                         t HHHH ...     text, in UTF-16 units in hexadecimal
//                         sas            a real Ctrl+Alt+Del (SendSAS; needs the SoftwareSASGeneration policy).
//                                        SendSAS does nothing (and gives no error) outside session 0: the capturer asks
//                                        the watcher for it with the Global\LumenShotSas event.
// TCP port 47100. The guest firewall only lets the PC in (192.168.251.1).
//
// Three modes:
//   --launcher  "LumenBox Preview" scheduled task (SYSTEM, session 0, from boot). Keeps a capturer
//               in the console session, and replaces it when the session changes.
//   --capture   The capturer. Runs as SYSTEM in the console session and captures whatever desktop is shown at each moment:
//               the user's, the lock screen, the sign-in screen, UAC or "Working on updates".
//   (none)      Old mode, in the user's session (launched by setup.ps1 -Stage Display if the task doesn't exist). It only sees
//               the user's desktop. It retires by itself if there is already a system capturer.
// C# 5: compiled with the .NET Framework csc.exe that ships with Windows.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static class LumenShot
{
    const int Port = 47100;
    const string CaptureMutex = "Global\\LumenShotCapture";
    const string LauncherMutex = "Global\\LumenShotLauncher";
    const string SasEvent = "Global\\LumenShotSas";

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, int length, out int needed);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr newToken);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LookupPrivilegeValue(string system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int length, IntPtr prev, IntPtr ret);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr token, string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                           IntPtr env, string dir, ref StartupInfo si, out ProcessInformation pi);

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("sas.dll")] static extern void SendSAS(bool asUser);

    // 64-bit INPUT: type (4) + padding (4) + union (32).
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeybdInput Key;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput { public int Dx, Dy; public int Data; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct KeybdInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    // The system capturer sees the active desktop; the old mode, only its own.
    static bool _systemCapture;

    // After each image it gives the capture memory back to the system (it is PC RAM: each user is a VM).
    static void Trim()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    static void Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (mode == "--launcher") { Launcher(); return; }
        Mutex mutex;
        bool created;
        if (mode == "--capture")
        {
            _systemCapture = true;
            mutex = new Mutex(true, CaptureMutex, out created);
        }
        else
        {
            // Old mode: if there is already a system capturer, it isn't needed.
            if (Exists(CaptureMutex)) return;
            mutex = new Mutex(true, "Local\\LumenShot", out created);
        }
        if (!created) return;
        SetProcessDPIAware();
        if (_systemCapture) new Thread(GameModeLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
        Serve();
        GC.KeepAlive(mutex);
    }

    static bool Exists(string name)
    {
        try { using (Mutex.OpenExisting(name)) { } return true; }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (UnauthorizedAccessException) { return true; }   // it belongs to SYSTEM: it exists, even if it can't be opened
        catch { return false; }
    }

    static void Serve()
    {
        TcpListener listener = null;
        // The system one always keeps trying: the port may still be held by an old LumenShot that the watcher is about to close.
        for (int i = 0; listener == null && (_systemCapture || i < 30); i++)
        {
            try { listener = new TcpListener(IPAddress.Any, Port); listener.Start(); }
            catch (SocketException) { listener = null; Thread.Sleep(_systemCapture ? 1000 : 2000); }
        }
        if (listener == null) return;
        Trim();
        while (true)
        {
            TcpClient c = null;
            bool trim = true;
            try { c = listener.AcceptTcpClient(); trim = Handle(c); }
            catch { }
            finally { if (c != null) c.Close(); if (trim) Trim(); }
        }
    }

    // ---- Watcher (SYSTEM, session 0) ----

    static void Launcher()
    {
        bool created;
        var mutex = new Mutex(true, LauncherMutex, out created);
        if (!created) return;
        EnablePrivilege("SeTcbPrivilege");
        EnablePrivilege("SeAssignPrimaryTokenPrivilege");
        EnablePrivilege("SeIncreaseQuotaPrivilege");
        string exe = Process.GetCurrentProcess().MainModule.FileName;
        int self = Process.GetCurrentProcess().Id;
        IntPtr child = IntPtr.Zero;
        int childPid = 0;
        uint childSession = 0xFFFFFFFF;
        // The capturer (console session) sets it to ask for a Ctrl+Alt+Del: SendSAS only works from session 0.
        var sas = new EventWaitHandle(false, EventResetMode.AutoReset, SasEvent);
        Trim();
        while (true)
        {
            try
            {
                uint session = WTSGetActiveConsoleSessionId();
                bool alive = child != IntPtr.Zero && WaitForSingleObject(child, 0) != 0;
                if (alive && session != childSession)
                {
                    // Another session on the console (someone signed out or another user signed in): new capturer there.
                    TerminateProcess(child, 0);
                    WaitForSingleObject(child, 3000);
                    alive = false;
                }
                if (!alive)
                {
                    if (child != IntPtr.Zero) { CloseHandle(child); child = IntPtr.Zero; childPid = 0; }
                    if (session != 0xFFFFFFFF && session != 0)
                    {
                        child = Spawn(exe, session, out childPid);
                        childSession = session;
                        // If there is an old LumenShot (from the user's session), it holds the port: it is closed, the new one sees more.
                        // Only if the new one started: otherwise the old one keeps providing images.
                        if (child != IntPtr.Zero)
                        {
                            foreach (var p in Process.GetProcessesByName("LumenShot"))
                            {
                                try { if (p.Id != self && p.Id != childPid) p.Kill(); } catch { }
                                p.Dispose();
                            }
                        }
                    }
                }
            }
            catch { }
            if (sas.WaitOne(2000))
            {
                try { SendSAS(false); } catch { }
            }
        }
        // GC.KeepAlive(mutex, sas): the loop never ends.
    }

    static void EnablePrivilege(string name)
    {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out token)) return;   // ADJUST_PRIVILEGES | QUERY
        long luid;
        if (LookupPrivilegeValue(null, name, out luid))
        {
            var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };   // SE_PRIVILEGE_ENABLED
            AdjustTokenPrivileges(token, false, ref tp, Marshal.SizeOf(tp), IntPtr.Zero, IntPtr.Zero);
        }
        CloseHandle(token);
    }

    // The same LumenShot.exe as SYSTEM in the console session (as Sunshine does with its sunshine.exe).
    static IntPtr Spawn(string exe, uint session, out int pid)
    {
        pid = 0;
        IntPtr token, dup;
        if (!OpenProcessToken(GetCurrentProcess(), 0x02000000, out token)) return IntPtr.Zero;   // MAXIMUM_ALLOWED
        try
        {
            if (!DuplicateTokenEx(token, 0x02000000, IntPtr.Zero, 2, 1, out dup)) return IntPtr.Zero;   // SecurityImpersonation, TokenPrimary
            try
            {
                uint s = session;
                if (!SetTokenInformation(dup, 12, ref s, 4)) return IntPtr.Zero;   // TokenSessionId
                var si = new StartupInfo();
                si.cb = Marshal.SizeOf(si);
                si.lpDesktop = "winsta0\\default";
                ProcessInformation pi;
                string cmd = "\"" + exe + "\" --capture";
                // CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS
                if (!CreateProcessAsUser(dup, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000000 | 0x00004000,
                                         IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi)) return IntPtr.Zero;
                CloseHandle(pi.hThread);
                pid = pi.dwProcessId;
                return pi.hProcess;
            }
            finally { CloseHandle(dup); }
        }
        finally { CloseHandle(token); }
    }

    // ---- HTTP ----

    // Returns whether memory must be trimmed afterwards (not after every mouse command: many arrive in a row).
    static bool Handle(TcpClient c)
    {
        c.ReceiveTimeout = 3000;
        c.SendTimeout = 5000;
        NetworkStream s = c.GetStream();
        var reader = new StreamReader(s, Encoding.ASCII);
        string line = reader.ReadLine();
        if (line == null) return false;
        string h, key = null;
        int length = 0;
        while (!string.IsNullOrEmpty(h = reader.ReadLine()))
        {
            int colon = h.IndexOf(':');
            if (colon <= 0) continue;
            string name = h.Substring(0, colon).Trim(), value = h.Substring(colon + 1).Trim();
            if (name.Equals("X-Key", StringComparison.OrdinalIgnoreCase)) key = value;
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out length);
        }
        string[] parts = line.Split(' ');
        string path = parts.Length > 1 ? parts[1] : "/";
        if (parts[0] == "POST" && path.StartsWith("/input"))
        {
            if (length < 0 || length > 65536) { Write(s, "413 Payload Too Large", "text/plain", Encoding.ASCII.GetBytes("too large"), null); return false; }
            var buf = new char[length];
            int got = 0, n;
            while (got < length && (n = reader.Read(buf, got, length - got)) > 0) got += n;
            string status, text;
            DoInput(key, new string(buf, 0, got), out status, out text);
            Write(s, status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text), null);
            return false;
        }
        if (path.StartsWith("/status"))
        {
            Write(s, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(StatusJson()), null);
            return false;
        }
        if (path.StartsWith("/shot"))
        {
            int w = 384;
            int q = path.IndexOf("w=");
            if (q >= 0)
            {
                int end = q + 2;
                while (end < path.Length && char.IsDigit(path[end])) end++;
                int v;
                if (int.TryParse(path.Substring(q + 2, end - q - 2), out v)) w = Math.Max(64, Math.Min(1920, v));
            }
            byte[] jpg = null; string err = null, desk = null;
            if (_systemCapture)
            {
                // Each capture on a new thread: SetThreadDesktop only works on a thread without windows.
                var t = new Thread(() => { CaptureInput(w, out jpg, out err, out desk); });
                t.Start();
                if (!t.Join(5000)) err = "the capture didn't finish";
            }
            else Capture(w, out jpg, out err);
            if (jpg != null) Write(s, "200 OK", "image/jpeg", jpg, desk);
            else Write(s, "503 Service Unavailable", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(err ?? "error"), desk);
        }
        else
        {
            Write(s, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("LumenShot " + Uptime() + (_systemCapture ? " system" : " user") + " input"), null);
        }
        return true;
    }

    // ---- Who is playing (from Sunshine's log) and game mode ----

    sealed class StreamInfo
    {
        public bool Playing;
        public DateTime Since;
        public string App, Resolution;
        public int Fps;
    }

    static string FindSunshineLog()
    {
        foreach (string dir in new[] { @"C:\Program Files\Sunshine\config", @"C:\Program Files\LizardByte\Sunshine\config" })
        {
            string f = Path.Combine(dir, "sunshine.log");
            if (File.Exists(f)) return f;
        }
        return null;
    }

    // Reads the end of the log of the running Sunshine: "New streaming session started", "CLIENT CONNECTED",
    // "CLIENT DISCONNECTED", "Executing [app]", and the mode it set on the display.
    static StreamInfo ReadStream()
    {
        var r = new StreamInfo();
        string log = FindSunshineLog();
        if (log == null) return r;
        string text;
        try
        {
            using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - 512 * 1024);
                fs.Seek(start, SeekOrigin.Begin);
                text = new StreamReader(fs, Encoding.UTF8).ReadToEnd();
            }
        }
        catch { return r; }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            DateTime when = DateTime.MinValue;
            bool dated = line.Length > 25 && line[0] == '[' &&
                DateTime.TryParse(line.Substring(1, 23), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out when);
            if (!dated) continue;
            if (line.Contains("CLIENT CONNECTED") || line.Contains("New streaming session started"))
            {
                if (!r.Playing) { r.Playing = true; r.Since = when; }
            }
            else if (line.Contains("CLIENT DISCONNECTED") || line.Contains("active sessions: 0]"))
            {
                r.Playing = false; r.Resolution = null; r.Fps = 0;
            }
            int a = line.IndexOf("Executing [");
            if (a >= 0) { int b = line.IndexOf(']', a + 11); if (b > a) r.App = line.Substring(a + 11, b - a - 11); }
            if (!r.Playing) continue;
            a = line.IndexOf("Desktop resolution [");
            if (a >= 0) { int b = line.IndexOf(']', a + 20); if (b > a) r.Resolution = line.Substring(a + 20, b - a - 20); }
            a = line.IndexOf(" exactly ");
            if (a >= 0)
            {
                int b = line.IndexOf(" fps", a);
                double fps;
                if (b > a && double.TryParse(line.Substring(a + 9, b - a - 9), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out fps))
                    r.Fps = (int)Math.Round(fps);
            }
        }
        return r;
    }

    static string Js(string v) { return v == null ? "null" : "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

    static string StatusJson()
    {
        StreamInfo st = ReadStream();
        return "{\"playing\":" + (st.Playing ? "true" : "false") +
               ",\"since\":" + (st.Playing ? Js(st.Since.ToUniversalTime().ToString("o")) : "null") +
               ",\"app\":" + Js(st.App) +
               ",\"resolution\":" + Js(st.Playing ? st.Resolution : null) +
               ",\"fps\":" + (st.Playing && st.Fps > 0 ? st.Fps.ToString() : "null") +
               ",\"gameMode\":" + (File.Exists(GameModeFile) ? "true" : "false") + "}";
    }

    // Game mode: while someone plays, Windows Update is paused (no downloads or restarts in the middle of a game),
    // and the pause is removed when the game ends. Only the pause LumenBox set: one the user set by hand is left alone.
    static readonly string GameModeFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gamemode.on");
    const string WuKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    static readonly string[] WuStart = { "PauseUpdatesStartTime", "PauseFeatureUpdatesStartTime", "PauseQualityUpdatesStartTime" };
    static readonly string[] WuEnd = { "PauseUpdatesExpiryTime", "PauseFeatureUpdatesEndTime", "PauseQualityUpdatesEndTime" };

    static void GameModeLoop()
    {
        while (true)
        {
            try
            {
                bool playing = ReadStream().Playing;
                bool on = File.Exists(GameModeFile);
                if (playing)
                {
                    // Renewed while the game lasts: if the VM goes off in the middle, the pause runs out by itself in 4 hours.
                    using (var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(WuKey))
                    {
                        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), end = DateTime.UtcNow.AddHours(4).ToString("yyyy-MM-ddTHH:mm:ssZ");
                        if (!on)
                        {
                            object manual = k.GetValue("PauseUpdatesExpiryTime");
                            DateTime until;
                            if (manual != null && DateTime.TryParse(manual.ToString(), out until) && until.ToUniversalTime() > DateTime.UtcNow.AddHours(4)) { Thread.Sleep(30000); continue; }
                            foreach (string n in WuStart) k.SetValue(n, now);
                        }
                        foreach (string n in WuEnd) k.SetValue(n, end);
                    }
                    if (!on) File.WriteAllText(GameModeFile, DateTime.UtcNow.ToString("o"));
                }
                else if (on)
                {
                    using (var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(WuKey))
                        foreach (string n in WuStart.Concat2(WuEnd)) k.DeleteValue(n, false);
                    File.Delete(GameModeFile);
                }
            }
            catch { }
            Thread.Sleep(30000);
        }
    }

    static string[] Concat2(this string[] a, string[] b)
    {
        var r = new string[a.Length + b.Length];
        a.CopyTo(r, 0); b.CopyTo(r, a.Length);
        return r;
    }

    // ---- Rescue mode: mouse and keyboard ----

    static readonly string KeyFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rescue.key");

    static bool KeyOk(string key)
    {
        string expected;
        try { expected = File.ReadAllText(KeyFile).Trim(); } catch { return false; }
        if (expected.Length < 32 || key == null || key.Length != expected.Length) return false;
        int diff = 0;
        for (int i = 0; i < key.Length; i++) diff |= key[i] ^ expected[i];
        return diff == 0;
    }

    static void DoInput(string key, string body, out string status, out string text)
    {
        if (!_systemCapture) { status = "409 Conflict"; text = "this LumenShot is not the system one"; return; }
        if (!File.Exists(KeyFile)) { status = "403 Forbidden"; text = "no key"; return; }
        if (!KeyOk(key)) { status = "403 Forbidden"; text = "wrong key"; return; }
        string err = null;
        // Like the capture: a new thread attached to the desktop shown now (the user's or Winlogon's).
        var t = new Thread(() =>
        {
            IntPtr d = OpenInputDesktop(0, false, 0x10000000);
            if (d == IntPtr.Zero) { err = "no active desktop"; return; }
            try
            {
                if (!SetThreadDesktop(d)) { err = "I can't use the desktop (" + Marshal.GetLastWin32Error() + ")"; return; }
                foreach (var raw in body.Split('\n'))
                {
                    string l = raw.Trim();
                    if (l.Length == 0) continue;
                    string e = Run(l.Split(' '));
                    if (e != null) { err = e; return; }
                }
            }
            catch (Exception ex) { err = ex.Message; }
            finally { CloseDesktop(d); }
        });
        t.Start();
        if (!t.Join(5000)) err = "it didn't finish";
        if (err == null) { status = "200 OK"; text = "ok"; }
        else { status = "400 Bad Request"; text = err; }
    }

    static string Run(string[] a)
    {
        const uint MOVE = 0x1, LDOWN = 0x2, LUP = 0x4, RDOWN = 0x8, RUP = 0x10, MDOWN = 0x20, MUP = 0x40, WHEEL = 0x800, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000;
        const uint KEYUP = 0x2, UNICODE = 0x4, EXTENDED = 0x1;
        int x, y;
        switch (a[0])
        {
            case "m":
                if (a.Length < 3 || !int.TryParse(a[1], out x) || !int.TryParse(a[2], out y)) return "m: missing X Y";
                return Mouse(Clamp(x), Clamp(y), 0, MOVE | ABSOLUTE | VIRTUALDESK);
            case "d":
            case "u":
            {
                if (a.Length < 2) return a[0] + ": missing button";
                bool down = a[0] == "d";
                uint f = a[1] == "r" ? (down ? RDOWN : RUP) : a[1] == "m" ? (down ? MDOWN : MUP) : (down ? LDOWN : LUP);
                return Mouse(0, 0, 0, f);
            }
            case "w":
                if (a.Length < 2 || !int.TryParse(a[1], out x)) return "w: missing N";
                return Mouse(0, 0, Math.Max(-1200, Math.Min(1200, x)), WHEEL);
            case "kd":
            case "ku":
            {
                int vk, sc = 0, ext = 0;
                if (a.Length < 2 || !int.TryParse(a[1], out vk) || vk <= 0 || vk > 254) return a[0] + ": invalid key";
                if (a.Length > 2) int.TryParse(a[2], out sc);
                if (a.Length > 3) int.TryParse(a[3], out ext);
                uint f = (a[0] == "ku" ? KEYUP : 0) | (ext != 0 ? EXTENDED : 0);
                var i = new Input { Type = 1 };
                i.Key.Vk = (ushort)vk; i.Key.Scan = (ushort)(sc & 0xFFFF); i.Key.Flags = f;
                return Send(new[] { i });
            }
            case "t":
            {
                // One character per SendInput and with a pause: WinUI apps (the new Notepad)
                // lose characters if many VK_PACKETs arrive at once.
                var units = new System.Collections.Generic.List<ushort>();
                for (int k = 1; k < a.Length; k++)
                {
                    int u;
                    if (!int.TryParse(a[k], System.Globalization.NumberStyles.HexNumber, null, out u) || u < 1 || u > 0xFFFF) return "t: invalid text";
                    units.Add((ushort)u);
                }
                if (units.Count > 4000) return "t: text too long";
                foreach (var u in units)
                {
                    var dn = new Input { Type = 1 }; dn.Key.Scan = u; dn.Key.Flags = UNICODE;
                    var up = new Input { Type = 1 }; up.Key.Scan = u; up.Key.Flags = UNICODE | KEYUP;
                    string err = Send(new[] { dn, up });
                    if (err != null) return err;
                    Thread.Sleep(10);
                }
                return null;
            }
            case "sas":
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(SasEvent)) ev.Set();
                    return null;
                }
                catch (WaitHandleCannotBeOpenedException) { return "Ctrl+Alt+Del: the LumenShot watcher is not running (task “LumenBox Preview”)"; }
                catch (Exception ex) { return "Ctrl+Alt+Del: " + ex.Message; }
            default:
                return "unknown command: " + a[0];
        }
    }

    static int Clamp(int v) { return Math.Max(0, Math.Min(65535, v)); }

    static string Mouse(int x, int y, int data, uint flags)
    {
        var i = new Input { Type = 0 };
        i.Mouse.Dx = x; i.Mouse.Dy = y; i.Mouse.Data = data; i.Mouse.Flags = flags;
        return Send(new[] { i });
    }

    static string Send(Input[] inputs)
    {
        uint n = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input)));
        return n == inputs.Length ? null : "SendInput: " + Marshal.GetLastWin32Error();
    }

    static long Uptime() { return (Environment.TickCount & int.MaxValue) / 1000; }

    // Captures the desktop shown now: Default (user) or Winlogon (lock, sign-in, UAC, updates).
    static void CaptureInput(int w, out byte[] jpg, out string err, out string desk)
    {
        jpg = null; err = null; desk = null;
        IntPtr d = OpenInputDesktop(0, false, 0x10000000);   // GENERIC_ALL
        if (d == IntPtr.Zero) { err = "no active desktop (" + Marshal.GetLastWin32Error() + ")"; return; }
        try
        {
            var sb = new StringBuilder(64);
            int needed;
            if (GetUserObjectInformation(d, 2, sb, sb.Capacity * 2, out needed)) desk = sb.ToString();   // UOI_NAME
            if (!SetThreadDesktop(d)) { err = "I can't use the desktop " + desk + " (" + Marshal.GetLastWin32Error() + ")"; return; }
            Capture(w, out jpg, out err);
        }
        finally { CloseDesktop(d); }
    }

    static bool Capture(int w, out byte[] jpg, out string err)
    {
        jpg = null; err = null;
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);   // SM_CXSCREEN / SM_CYSCREEN: primary display, live
        if (sw <= 0 || sh <= 0) { err = "no screen"; return false; }
        try
        {
            using (var full = new Bitmap(sw, sh, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(full)) g.CopyFromScreen(0, 0, 0, 0, new Size(sw, sh), CopyPixelOperation.SourceCopy);
                int hh = Math.Max(1, (int)Math.Round((double)sh * w / sw));
                using (var small = new Bitmap(w, hh, PixelFormat.Format24bppRgb))
                {
                    using (var g2 = Graphics.FromImage(small))
                    {
                        g2.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g2.DrawImage(full, 0, 0, w, hh);
                    }
                    ImageCodecInfo codec = null;
                    foreach (var ci in ImageCodecInfo.GetImageEncoders()) if (ci.MimeType == "image/jpeg") codec = ci;
                    var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
                    using (var ms = new MemoryStream())
                    {
                        small.Save(ms, codec, ep);
                        jpg = ms.ToArray();
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            // Old mode: the lock screen, UAC or a desktop switch can't be captured from the session.
            err = "can't capture: " + ex.Message;
            return false;
        }
    }

    static void Write(Stream s, string status, string type, byte[] body, string desk)
    {
        string head = "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length +
                      "\r\nCache-Control: no-store\r\nX-Uptime: " + Uptime() +
                      (desk != null ? "\r\nX-Desktop: " + desk : "") + "\r\nConnection: close\r\n\r\n";
        byte[] hb = Encoding.ASCII.GetBytes(head);
        s.Write(hb, 0, hb.Length);
        s.Write(body, 0, body.Length);
        s.Flush();
    }
}
