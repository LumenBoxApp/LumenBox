// LumenBox: invitation to play on a LumenBox user from outside the home.
//
// This .exe ("LumenBox Friend") is always the same, so it can be signed and build reputation in SmartScreen and Defender.
// The data of each invitation (Cloudflare WARP organization and token, user address, pairing PIN...)
// goes separately, in a .lumenbox file (Marker + base64 + #END#) that the app puts in a .zip next to the .exe. It looks for it as an
// argument, next to the .exe or by asking the friend.
// When opened, on the friend's PC:
//   1. installs Cloudflare WARP (from the official site, signed by Cloudflare) and joins it to the owner's organization,
//   2. checks that it reaches the LumenBox user through WARP,
//   3. installs LumenBox's Moonlight build (with video super resolution) in %ProgramFiles%\Moonlight LumenBox, checking its SHA-256,
//   4. pairs Moonlight with the invitation PIN (the LumenBox service enters the same PIN in Sunshine),
//   5. copies itself to %LOCALAPPDATA%\LumenBox (with the invitation in invitations\) and leaves a "Play on ..." shortcut
//      on the desktop (with Moonlight's icon) that opens it with --play "<invitation>",
//   6. sets Moonlight up for the internet (10 Mbps, no V-Sync, system shortcuts captured in full screen) and, when its window
//      is closed, the installed copy deletes the downloaded .exe and .lumenbox (--cleanup): only the shortcut is left.
// With --play (not elevated): connects WARP, joins the group again with the current IP (in case it changed) and opens Moonlight.
//
// Compiled with the .NET Framework 4 csc (C# 5), which ships with Windows: see tools\Build-Installer.ps1.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("LumenBox Friend")]
[assembly: System.Reflection.AssemblyProduct("LumenBox")]

namespace LumenBoxInvite
{
    /// <summary>
    /// Translations: the English text is the key. The catalogs (i18n\friend\&lt;code&gt;.json) are resources inside the .exe.
    /// The language is Windows' (or the one chosen in LumenBox, if it is installed too); if there is no catalog, English.
    /// </summary>
    static class L
    {
        static readonly Dictionary<string, string> Map = new Dictionary<string, string>();
        public static System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.CurrentCulture;

        static L()
        {
            try
            {
                string code = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                string chosen = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"LumenBox\language.txt");
                if (File.Exists(chosen)) { string c = File.ReadAllText(chosen).Trim().ToLowerInvariant(); if (c.Length > 0) code = c; }
                if (code == "en") return;
                using (var s = typeof(L).Assembly.GetManifestResourceStream("friend." + code + ".json"))
                {
                    if (s == null) return;
                    string json;
                    using (var r = new StreamReader(s, Encoding.UTF8)) json = r.ReadToEnd();
                    var d = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, string>>(json);
                    foreach (var kv in d) if (!string.IsNullOrEmpty(kv.Value)) Map[kv.Key] = kv.Value;
                }
            }
            catch { }
        }

        public static string T(string en, params object[] args)
        {
            string s;
            if (!Map.TryGetValue(en, out s)) s = en;
            return args == null || args.Length == 0 ? s : string.Format(s, args);
        }
    }

    /// <summary>The inviter removed the access (410): there is no point in retrying.</summary>
    sealed class RevokedException : Exception { public RevokedException(string m) : base(m) { } }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // --auto: starts by itself and closes when done (exit code 0 = ready). For unattended tests.
            if (args.Length > 0 && args[0] == "--cleanup") return Cleanup(args);
            bool auto = Array.IndexOf(args, "--auto") >= 0;
            bool play = Array.IndexOf(args, "--play") >= 0;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // The invitation is a separate .lumenbox file (as an argument, or next to the .exe).
            string path = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--user") { i++; continue; }   // its value is a SID, not the invitation
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) { path = args[i]; break; }
            }
            Invite inv;
            string error;
            if (!Invite.TryLoad(path, auto, out inv, out error))
            {
                if (!auto && error != null) MessageBox.Show(error, "LumenBox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            if (!play && !IsAdmin() && !IsLumenBoxHost())
            {
                // Installing WARP and Moonlight needs administrator: it relaunches elevated (Windows asks once).
                string again = (auto ? "--auto " : "") + "--user " + CurrentSid() + " \"" + inv.FilePath + "\"";
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, again) { UseShellExecute = true, Verb = "runas" }))
                    {
                        if (p == null) return 3;
                        p.WaitForExit();
                        return p.ExitCode;
                    }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    if (!auto) MessageBox.Show(L.T("Installing Cloudflare WARP and Moonlight needs administrator permission. Open the invitation again and click “Yes”."),
                        "LumenBox", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 3;
                }
            }
            // Elevated with another account's password (a standard account, and someone else typed theirs in the UAC prompt):
            // Moonlight, its pairing and the shortcut would end up in that other account, not in the friend's.
            int u = Array.IndexOf(args, "--user");
            if (u >= 0 && u + 1 < args.Length && !string.Equals(args[u + 1], CurrentSid(), StringComparison.OrdinalIgnoreCase))
            {
                if (!auto) MessageBox.Show(L.T("Windows was unlocked with another account’s password, so everything would be set up in that account instead of yours.") + "\n\n" +
                    L.T("Sign in to Windows with an administrator account (or make yours one) and open the invitation again."),
                    "LumenBox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 4;
            }
            var form = new MainForm(inv, auto, play);
            Application.Run(form);
            return form.Succeeded ? 0 : 1;
        }

        /// <summary>The copy that the desktop shortcut opens (it stays: it reconnects before each session).</summary>
        static string InstalledCopy()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"LumenBox\LumenBox Friend.exe");
        }

        /// <summary>
        /// After a successful setup, the downloaded installer (this .exe and its .lumenbox) is no longer needed: only the shortcut on
        /// the desktop is. A running .exe can't delete itself, so the installed copy does it once this one (and its
        /// non-elevated parent) have closed.
        /// </summary>
        public static void StartCleanup(string invitePath)
        {
            try
            {
                string copy = InstalledCopy(), self = Application.ExecutablePath;
                if (!File.Exists(copy) || string.Equals(Path.GetFullPath(copy), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase)) return;
                string files = "\"" + self + "\"";
                if (!string.IsNullOrEmpty(invitePath) && File.Exists(invitePath)) files += " \"" + invitePath + "\"";
                Process.Start(new ProcessStartInfo(copy, "--cleanup " + files) { UseShellExecute = false, CreateNoWindow = true });
            }
            catch { }
        }

        /// <summary>--cleanup "file"...: deletes the installer's .exe and .lumenbox (never anything else) when they are no longer in use, and their folder if it ends up empty.</summary>
        static int Cleanup(string[] args)
        {
            string keep = Path.GetDirectoryName(InstalledCopy());
            var dirs = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                string f;
                try { f = Path.GetFullPath(args[i]); } catch { continue; }
                string ext = Path.GetExtension(f);
                if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !ext.Equals(Invite.Extension, StringComparison.OrdinalIgnoreCase)) continue;
                if (f.StartsWith(keep + "\\", StringComparison.OrdinalIgnoreCase)) continue;   // the installed copy and its saved invitations stay
                for (int t = 0; t < 120 && File.Exists(f); t++)   // up to a minute: the installer is still closing
                {
                    try { File.Delete(f); } catch { Thread.Sleep(500); }
                }
                string d = Path.GetDirectoryName(f);
                if (!dirs.Contains(d)) dirs.Add(d);
            }
            foreach (string d in dirs)
            {
                try { if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d); } catch { }
            }
            return 0;
        }

        /// <summary>LumenBox itself is installed here (its service exists): this is the inviter's PC, not a friend's.</summary>
        public static bool IsLumenBoxHost()
        {
            try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LumenBox")) return k != null; }
            catch { return false; }
        }

        static string CurrentSid()
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) return id.User.Value;
        }

        static bool IsAdmin()
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }

    sealed class Invite
    {
        public const string Marker = "#LUMENBOX-INVITE-V1#";
        public string Organization, ClientId, ClientSecret, Host, Machine, Owner, Friend, Pin, App;
        public string Broker, GroupId, GroupSecret;   // with the WARP broker (otherwise null)
        public string Tag;                            // "inv:<id>": which invitation it joins the group with (optional)
        public int Port;
        public DateTime ExpiresUtc;

        public string Address { get { return Host + ":" + Port; } }
        /// <summary>The .lumenbox file it came from.</summary>
        public string FilePath;
        /// <summary>The Marker...#END# block as is, to save it next to the shortcut.</summary>
        public string Block;

        public const string Extension = ".lumenbox";

        /// <summary>
        /// Finds the invitation: the file passed in; otherwise, the only .lumenbox next to the .exe;
        /// and otherwise, it asks the friend for it. error == null: cancelled.
        /// </summary>
        public static bool TryLoad(string path, bool auto, out Invite inv, out string error)
        {
            inv = null; error = null;
            string text = null;
            try
            {
                if (path == null)
                {
                    string dir = Path.GetDirectoryName(Application.ExecutablePath);
                    string[] found = Directory.GetFiles(dir, "*" + Extension);
                    if (found.Length == 1) path = found[0];
                    else if (auto) { error = L.T("There is no invitation ({0}) next to the program.", Extension); return false; }
                    else
                    {
                        using (var dlg = new OpenFileDialog())
                        {
                            dlg.Title = found.Length == 0 ? L.T("Choose the LumenBox invitation (the {0} file)", Extension) : L.T("There are several invitations: choose the one you want to use");
                            dlg.Filter = L.T("LumenBox invitation") + " (*" + Extension + ")|*" + Extension;
                            dlg.InitialDirectory = found.Length > 0 ? dir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads";
                            if (found.Length == 0)
                                MessageBox.Show(L.T("I can’t find the invitation next to this program.") + "\n\n" +
                                    L.T("If you got a .zip, right-click it → “Extract All” and open “LumenBox Friend” from the extracted folder.") + "\n\n" +
                                    L.T("If you have the invitation file (it ends in {0}) somewhere else, choose it in the window that opens now.", Extension),
                                    "LumenBox", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            if (dlg.ShowDialog() != DialogResult.OK) return false;
                            path = dlg.FileName;
                        }
                    }
                }
                if (!File.Exists(path)) { error = L.T("I can’t find the invitation “{0}”. Ask the person who invited you for another one.", path); return false; }
                if (new FileInfo(path).Length > 65536) throw new FormatException("file too large");
                text = File.ReadAllText(path);
                path = Path.GetFullPath(path);
                int a = text.LastIndexOf(Marker, StringComparison.Ordinal);
                int b = a < 0 ? -1 : text.IndexOf("#END#", a, StringComparison.Ordinal);
                if (a < 0 || b < 0)
                {
                    error = L.T("That file is not a LumenBox invitation. Ask the person who invited you to send theirs from the LumenBox app.");
                    return false;
                }
                string block = text.Substring(a, b + 5 - a);
                text = Encoding.UTF8.GetString(Convert.FromBase64String(text.Substring(a + Marker.Length, b - a - Marker.Length).Trim()));
                var d = new Dictionary<string, string>();
                foreach (string line in text.Split('\n'))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                inv = new Invite();
                inv.FilePath = path; inv.Block = block;
                inv.Organization = Get(d, "org"); inv.ClientId = Get(d, "cid"); inv.ClientSecret = Get(d, "csec");
                inv.Host = Get(d, "host"); inv.Port = int.Parse(Get(d, "port"), System.Globalization.CultureInfo.InvariantCulture);
                inv.Machine = Get(d, "machine"); inv.Owner = Get(d, "owner"); inv.Friend = Get(d, "friend");
                inv.Pin = Get(d, "pin"); inv.App = d.ContainsKey("app") ? d["app"] : "Desktop";
                inv.ExpiresUtc = DateTime.Parse(Get(d, "expires"), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                IPAddress hostIp;
                byte[] hostBytes = IPAddress.TryParse(inv.Host, out hostIp) && hostIp.AddressFamily == AddressFamily.InterNetwork && hostIp.ToString() == inv.Host
                    ? hostIp.GetAddressBytes() : null;
                if (!Regex.IsMatch(inv.Organization, "^[a-z0-9-]{3,63}$") || !Regex.IsMatch(inv.Pin, "^\\d{4}$") ||
                    inv.Port < 1 || inv.Port > 65535 ||
                    hostBytes == null || hostBytes[0] != 100 || hostBytes[1] < 96 || hostBytes[1] > 127)
                    throw new FormatException("data out of range");
                // They end up in mdm.xml and on Moonlight's command line: no quotes, tags or line breaks.
                if (!Regex.IsMatch(inv.ClientId, "^[A-Za-z0-9._-]{1,128}$") || !Regex.IsMatch(inv.ClientSecret, "^[A-Za-z0-9._-]{1,256}$") ||
                    !Regex.IsMatch(inv.App, "^[^\"\\\\<>\\r\\n]{1,100}$"))
                    throw new FormatException("wrong token or app");
                if (d.ContainsKey("broker"))
                {
                    inv.Broker = Get(d, "broker").TrimEnd('/'); inv.GroupId = Get(d, "gid"); inv.GroupSecret = Get(d, "gsec");
                    Uri brokerUri;
                    if (!Uri.TryCreate(inv.Broker, UriKind.Absolute, out brokerUri) ||
                        !string.Equals(brokerUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrEmpty(brokerUri.Host) ||
                        !Regex.IsMatch(inv.GroupId, "^[0-9a-f]{16}$") ||
                        !Regex.IsMatch(inv.GroupSecret, "^[0-9a-f]{48}$"))
                        throw new FormatException("wrong broker");
                    if (d.ContainsKey("tag"))
                    {
                        inv.Tag = Get(d, "tag");
                        if (!Regex.IsMatch(inv.Tag, "^inv:[0-9a-f]{6,32}$")) throw new FormatException("wrong tag");
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = L.T("The invitation is damaged ({0}). Ask the person who invited you for another one.", ex.Message);
                return false;
            }
        }

        static string Get(Dictionary<string, string> d, string k)
        {
            string v;
            if (!d.TryGetValue(k, out v) || v.Length == 0) throw new FormatException("missing " + k);
            return v;
        }
    }

    // ---------- Drawing helpers ----------

    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(9, 12, 22), Panel = Color.FromArgb(17, 22, 38), PanelHi = Color.FromArgb(24, 30, 50), Line = Color.FromArgb(38, 46, 74);
        public static readonly Color Text1 = Color.FromArgb(234, 240, 255), Muted = Color.FromArgb(138, 147, 178), Faint = Color.FromArgb(90, 99, 132);
        public static readonly Color Cyan = Color.FromArgb(30, 232, 255), Violet = Color.FromArgb(155, 77, 255), Blend = Color.FromArgb(108, 99, 255);
        public static readonly Color Green = Color.FromArgb(46, 242, 184), Red = Color.FromArgb(255, 92, 122), Amber = Color.FromArgb(255, 181, 71);

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Color Alpha(Color c, int a) { return Color.FromArgb(a, c.R, c.G, c.B); }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        /// <summary>Dark scroll bars (the dark Explorer theme), so the details don't show a white bar.</summary>
        public static void DarkScrollBars(Control c) { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } }

        /// <summary>Dark title bar (Windows 10 20H1+) in the window's own color (Windows 11).</summary>
        public static void DarkTitleBar(Form f)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
                int caption = Bg.R | (Bg.G << 8) | (Bg.B << 16);
                DwmSetWindowAttribute(f.Handle, 35, ref caption, 4);
            }
            catch { }
        }
    }

    /// <summary>Base for the painted controls: double-buffered, with the parent's background.</summary>
    class Painted : Control
    {
        public Painted()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
        }
        protected float K { get { return DeviceDpi / 96f; } }
    }

    /// <summary>Rounded button: gradient (primary) or dark with a border.</summary>
    sealed class RoundButton : Painted
    {
        public bool Primary;
        bool _hover, _down;

        public RoundButton()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
            Cursor = Cursors.Hand; TabStop = true;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) OnClick(EventArgs.Empty); base.OnKeyUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.Round(r, 10 * K))
            {
                int a = Enabled ? 255 : 90;
                if (Primary)
                    using (var b = new LinearGradientBrush(r, Theme.Alpha(Theme.Cyan, a), Theme.Alpha(Theme.Violet, a), LinearGradientMode.Horizontal))
                        g.FillPath(b, path);
                else
                {
                    using (var b = new SolidBrush(Theme.PanelHi)) g.FillPath(b, path);
                    using (var p = new Pen(Focused ? Theme.Cyan : Theme.Line)) g.DrawPath(p, path);
                }
                if (Enabled && (_hover || _down))
                    using (var b = new SolidBrush(Color.FromArgb(_down ? 40 : 22, 255, 255, 255))) g.FillPath(b, path);
            }
            Color fore = !Enabled ? Theme.Faint : Primary ? Color.FromArgb(4, 18, 26) : Theme.Text1;
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    /// <summary>One step: a rounded card with a state indicator (waiting, running, done, failed).</summary>
    sealed class StepRow : Painted
    {
        public string State = "wait";
        public float Angle;

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg);
            float k = K;
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color border = State == "run" ? Theme.Alpha(Theme.Cyan, 110) : State == "fail" ? Theme.Alpha(Theme.Red, 110) : Theme.Line;
            using (var path = Theme.Round(r, 12 * k))
            {
                using (var b = new SolidBrush(State == "wait" ? Theme.Bg : Theme.Panel)) g.FillPath(b, path);
                using (var p = new Pen(border)) g.DrawPath(p, path);
            }
            float d = 20 * k, x = 16 * k, y = (Height - d) / 2;
            var c = new RectangleF(x, y, d, d);
            if (State == "ok" || State == "fail")
            {
                using (var b = new SolidBrush(State == "ok" ? Theme.Green : Theme.Red)) g.FillEllipse(b, c);
                using (var p = new Pen(Theme.Bg, 2.2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    if (State == "ok")
                        g.DrawLines(p, new[] { new PointF(x + d * .28f, y + d * .52f), new PointF(x + d * .44f, y + d * .68f), new PointF(x + d * .74f, y + d * .36f) });
                    else
                    {
                        g.DrawLine(p, x + d * .34f, y + d * .34f, x + d * .66f, y + d * .66f);
                        g.DrawLine(p, x + d * .66f, y + d * .34f, x + d * .34f, y + d * .66f);
                    }
                }
            }
            else
            {
                using (var p = new Pen(State == "run" ? Theme.Alpha(Theme.Cyan, 50) : Theme.Line, 2.2f * k)) g.DrawEllipse(p, c);
                if (State == "run")
                    using (var p = new Pen(Theme.Cyan, 2.2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(p, c, Angle, 100);
            }
            var tr = new Rectangle((int)(x + d + 14 * k), 0, Width - (int)(x + d + 28 * k), Height);
            TextRenderer.DrawText(g, Text, Font, tr, State == "wait" ? Theme.Muted : Theme.Text1,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Message box inside the window: tinted with its color, hidden while empty.</summary>
    sealed class StatusBox : Painted
    {
        public Color Tone = Theme.Muted;

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg);
            if (string.IsNullOrEmpty(Text)) return;
            float k = K;
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.Round(r, 12 * k))
            {
                using (var b = new SolidBrush(Theme.Alpha(Tone, 22))) g.FillPath(b, path);
                using (var p = new Pen(Theme.Alpha(Tone, 80))) g.DrawPath(p, path);
            }
            var tr = Rectangle.Inflate(ClientRectangle, -(int)(14 * k), -(int)(8 * k));
            TextRenderer.DrawText(g, Text, Font, tr, Tone, TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Header: logo, title in the brand gradient and who invites.</summary>
    sealed class Header : Painted
    {
        public string Title = "", Subtitle = "";
        public Image Logo;
        public Font TitleFont;

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Theme.Bg);
            float k = K, logo = 52 * k, tx = 0;
            if (Logo != null) { g.DrawImage(Logo, 0, 0, logo, logo); tx = logo + 16 * k; }
            var size = g.MeasureString(Title, TitleFont);
            var tr = new RectangleF(tx, -2 * k, Math.Max(1f, size.Width), Math.Max(1f, size.Height));
            float bw = Math.Max(1f, Math.Min(tr.Width, Math.Max(1f, Width - tx)) + 1f);
            using (var b = new LinearGradientBrush(new RectangleF(tr.X, tr.Y, bw, tr.Height), Theme.Cyan, Theme.Violet, LinearGradientMode.Horizontal))
                g.DrawString(Title, TitleFont, b, tr.X, tr.Y);
            TextRenderer.DrawText(g, Subtitle, Font, new Rectangle((int)tx, (int)(size.Height - 2 * k), Math.Max(1, Width - (int)tx), Height), Theme.Muted,
                TextFormatFlags.WordBreak | TextFormatFlags.Top);
        }
    }

    sealed class MainForm : Form
    {
        static readonly Color Text1 = Theme.Text1, Muted = Theme.Muted, Cyan = Theme.Cyan, Green = Theme.Green, Red = Theme.Red, Amber = Theme.Amber;

        readonly Invite _inv;
        readonly Header _header;
        readonly Label _intro;
        readonly StepRow[] _steps = new StepRow[4];
        readonly StatusBox _status;
        readonly LinkLabel _details;
        readonly Panel _logBox;
        readonly TextBox _log;
        readonly RoundButton _go, _play, _close;
        readonly System.Windows.Forms.Timer _spin = new System.Windows.Forms.Timer { Interval = 30 };
        readonly string _logFile = Path.Combine(Path.GetTempPath(), "LumenBox-Invite.log");
        bool _detailsOpen;
        string _moonlight;
        readonly bool _auto, _playMode;
        /// <summary>This PC runs LumenBox itself: the invitation is for another PC, so nothing is touched here.</summary>
        readonly bool _isHost;
        public bool Succeeded { get; private set; }

        public MainForm(Invite inv, bool auto, bool play)
        {
            _inv = inv;
            _auto = auto;
            _playMode = play;
            _isHost = Program.IsLumenBoxHost();
            if ((auto || play) && !_isHost) Shown += delegate { Start(); };
            Text = "LumenBox: " + L.T("play on “{0}”", inv.Machine);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BackColor = Theme.Bg; ForeColor = Text1;
            Font = new Font("Segoe UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            HandleCreated += delegate { Theme.DarkTitleBar(this); };

            Image logo = null;
            try { using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("friend.logo.png")) if (s != null) logo = Image.FromStream(s); } catch { }
            _header = new Header
            {
                Logo = logo, Title = L.T("Play on “{0}”", inv.Machine), TitleFont = new Font("Segoe UI Semibold", 19f),
                Subtitle = play ? L.T("Connecting to {0}’s PC...", inv.Owner) : L.T("{0} has invited you to their gaming PC.", inv.Owner)
            };
            _intro = new Label
            {
                Text = L.T("This installs Cloudflare WARP (only to reach that PC: the rest of your internet does not change) and Moonlight, and gets everything ready."),
                ForeColor = Muted, Visible = !play
            };
            Controls.Add(_header); Controls.Add(_intro);

            string[] steps = play
                ? new[] { L.T("Secure connection (Cloudflare WARP)"), L.T("Join {0}’s network", inv.Owner), L.T("Reach {0}’s PC", inv.Owner), L.T("Open Moonlight") }
                : new[] { L.T("Secure connection (Cloudflare WARP)"), L.T("Reach {0}’s PC", inv.Owner), "Moonlight", L.T("Pair") };
            for (int k = 0; k < 4; k++) { _steps[k] = new StepRow { Text = steps[k] }; Controls.Add(_steps[k]); }

            _status = new StatusBox();
            Controls.Add(_status);

            _details = new LinkLabel
            {
                Text = L.T("Show details"), AutoSize = true, LinkColor = Theme.Faint, ActiveLinkColor = Cyan, VisitedLinkColor = Theme.Faint,
                LinkBehavior = LinkBehavior.HoverUnderline, Font = new Font("Segoe UI", 9f), TabStop = true
            };
            _details.LinkClicked += delegate { _detailsOpen = !_detailsOpen; _details.Text = L.T(_detailsOpen ? "Hide details" : "Show details"); DoLayout(); };
            Controls.Add(_details);

            _log = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Panel, ForeColor = Muted,
                BorderStyle = BorderStyle.None, Font = new Font("Consolas", 8.5f), Dock = DockStyle.Fill, TabStop = false, Cursor = Cursors.Arrow
            };
            _log.HandleCreated += delegate { Theme.DarkScrollBars(_log); };
            _logBox = new Panel { BackColor = Theme.Panel, Visible = false };
            _logBox.Controls.Add(_log);
            Controls.Add(_logBox);

            _go = new RoundButton { Text = L.T("Connect"), Primary = true, Font = new Font("Segoe UI Semibold", 10f) };
            _go.Click += delegate { Start(); };
            _play = new RoundButton { Text = L.T("Play"), Primary = true, Font = new Font("Segoe UI Semibold", 10f), Visible = false, Enabled = false };
            _play.Click += delegate { Play(); };
            _close = new RoundButton { Text = L.T("Close"), Font = new Font("Segoe UI Semibold", 10f) };
            _close.Click += delegate { Close(); };
            Controls.Add(_go); Controls.Add(_play); Controls.Add(_close);

            _spin.Tick += delegate
            {
                foreach (var s in _steps) if (s.State == "run") { s.Angle = (s.Angle + 9) % 360; s.Invalidate(); }
            };
            _spin.Start();
            FormClosed += delegate { _spin.Stop(); if (Succeeded && !_auto && !_playMode) Program.StartCleanup(_inv.FilePath); };

            if (play) _go.Visible = false;
            if (_isHost)
            {
                // The PC with LumenBox: WARP and the invitation are for the friend's PC. Here nothing is installed or changed.
                _go.Visible = false;
                SetStatus(L.T("This PC is the one running LumenBox: the invitation is for your friend’s PC.") + " " +
                          L.T("To play on “{0}” from here, open Moonlight and add the address shown on its card in the LumenBox app. Nothing was changed on this PC.", inv.Machine), Amber);
            }
            else if (!play && DateTime.UtcNow > inv.ExpiresUtc)
                SetStatus(L.T("This invitation expired on {0}. If you had already paired, it may still work; if not, ask for another one.", inv.ExpiresUtc.ToLocalTime().ToString("d", L.Culture)), Amber);
            DoLayout();
        }

        int S(float v) { return (int)Math.Round(v * DeviceDpi / 96f); }

        /// <summary>Places everything for the current DPI (the window is per-monitor aware) and the details being open or not.</summary>
        void DoLayout()
        {
            int pad = S(28), w = S(520), y = S(24);
            _header.SetBounds(pad, y, w, S(84)); y += S(84);
            // (Visible of a child reads false until the window is shown: the layout uses its own state instead.)
            _intro.Visible = !_playMode;
            if (!_playMode)
            {
                var sz = TextRenderer.MeasureText(_intro.Text, _intro.Font, new Size(w, 0), TextFormatFlags.WordBreak);
                _intro.SetBounds(pad, y, w, sz.Height + S(4)); y += sz.Height + S(16);
            }
            else y += S(8);
            foreach (var s in _steps) { s.SetBounds(pad, y, w, S(46)); y += S(54); }
            y += S(2);
            bool hasStatus = !string.IsNullOrEmpty(_status.Text);
            _status.Visible = hasStatus;
            if (hasStatus)
            {
                var sz = TextRenderer.MeasureText(_status.Text, _status.Font, new Size(w - S(28), 0), TextFormatFlags.WordBreak);
                int h = Math.Max(S(46), sz.Height + S(20));
                _status.SetBounds(pad, y, w, h); y += h + S(10);
            }
            _details.Location = new Point(pad, y); y += S(28);
            _logBox.Visible = _detailsOpen;
            if (_detailsOpen) { _logBox.SetBounds(pad, y, w, S(120)); _logBox.Padding = new Padding(S(10)); y += S(132); }
            y += S(6);
            _go.SetBounds(pad, y, S(170), S(42));
            _play.SetBounds(pad, y, S(170), S(42));
            _close.SetBounds(pad + w - S(130), y, S(130), S(42));
            ClientSize = new Size(pad * 2 + w, y + S(42) + S(24));
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e) { base.OnDpiChanged(e); DoLayout(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _spin.Stop();
                _spin.Dispose();
                if (_header != null)
                {
                    if (_header.Logo != null) { _header.Logo.Dispose(); _header.Logo = null; }
                    if (_header.TitleFont != null) { _header.TitleFont.Dispose(); _header.TitleFont = null; }
                }
            }
            base.Dispose(disposing);
        }

        // ---------- UI (from any thread) ----------

        void Ui(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke((Action)delegate { if (!IsDisposed) a(); });
                else a();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        void Step(int k, string state, string text)
        {
            Ui(delegate
            {
                _steps[k].State = state;
                if (text != null) _steps[k].Text = text;
                _steps[k].Invalidate();
            });
        }

        void SetStatus(string text, Color color)
        {
            Ui(delegate
            {
                _status.Tone = color; _status.Text = text; _status.Invalidate();
                DoLayout();
            });
        }

        void Log(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
            try { File.AppendAllText(_logFile, line + Environment.NewLine); } catch { }
            Ui(delegate { _log.AppendText(line + Environment.NewLine); });
        }

        // ---------- steps ----------

        void Start()
        {
            _go.Enabled = false;
            var t = new Thread(_playMode ? (ThreadStart)RunPlay : Run) { IsBackground = true };
            t.Start();
        }

        static string WarpCli() { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Cloudflare\Cloudflare WARP\warp-cli.exe"); }

        // "Play" from the shortcut (not elevated): WARP connected, back in the group with the current IP, and Moonlight.
        void RunPlay()
        {
            int k = 0;
            try
            {
                string cli = WarpCli();
                if (!File.Exists(cli)) throw new Exception(L.T("Cloudflare WARP is not installed. Open the invitation {0} sent you again.", _inv.Owner));
                k = 0; Step(0, "run", null);
                string st = RunOutput(cli, "--accept-tos status", 20);
                if (!st.Contains("Connected"))
                {
                    Log("WARP was not connected: connecting...");
                    RunOutput(cli, "--accept-tos connect", 20);
                    for (int t = 0; t < 30 && !(st = RunOutput(cli, "--accept-tos status", 20)).Contains("Connected"); t++) Thread.Sleep(2000);
                    if (!st.Contains("Connected")) throw new Exception(L.T("Cloudflare WARP does not connect ({0}). Open the invitation again to repair it.", st.Trim().Replace("\r", "").Replace("\n", " ")));
                }
                Step(0, "ok", null);
                HideWarpUi(false);
                k = 1; Step(1, "run", null);
                if (_inv.Broker != null) JoinGroup(cli);
                Step(1, "ok", null);
                k = 2; Step(2, "run", null); SetStatus(L.T("Looking for {0}’s PC...", _inv.Owner), Muted);
                WaitReachable(); Step(2, "ok", null);
                k = 3; Step(3, "run", null);
                _moonlight = FindMoonlight();
                if (_moonlight == null) throw new Exception(L.T("I can’t find Moonlight. Open the invitation again to install it."));
                Succeeded = true;
                Step(3, "ok", null);
                Ui(delegate { Play(); });
            }
            catch (Exception ex)
            {
                Step(k, "fail", null);
                Log("ERROR: " + ex.Message);
                SetStatus(ex.Message, Red);
                Ui(delegate
                {
                    for (int i = 0; i < 4; i++) if (i != k) Step(i, "wait", null);
                    _go.Text = L.T("Retry"); _go.Visible = true; _go.Enabled = true;
                });
            }
        }

        void Run()
        {
            Log("Invitation to '" + _inv.Machine + "' from " + _inv.Owner + " (" + _inv.Address + ").");
            int k = 0;
            try
            {
                k = 0; Step(0, "run", null); SetStatus(L.T("Installing and connecting Cloudflare WARP (1-3 minutes)..."), Muted);
                SetupWarp(); Step(0, "ok", null);

                k = 1; Step(1, "run", null); SetStatus(L.T("Looking for {0}’s PC...", _inv.Owner), Muted);
                WaitReachable(); Step(1, "ok", null);

                k = 2; Step(2, "run", null); SetStatus(L.T("Preparing Moonlight..."), Muted);
                _moonlight = EnsureMoonlight(); ConfigureMoonlight(); Step(2, "ok", null);

                k = 3; Step(3, "run", null); SetStatus(L.T("Pairing Moonlight with “{0}” (up to 2 minutes)...", _inv.Machine), Muted);
                Pair(); Step(3, "ok", null);

                CreateShortcut();
                HideWarpUi(true);   // in case the WARP app opened after installing
                Succeeded = true;
                Log("Done.");
                SetStatus(L.T("Done! Click “Play”. You also have “Play on {0}” on your desktop.", _inv.Machine) + " " +
                    L.T("This installer deletes itself when you close this window: from now on, use that shortcut."), Green);
                Ui(delegate { _go.Visible = false; _play.Visible = true; _play.Enabled = true; _play.Focus(); });
            }
            catch (Exception ex)
            {
                Step(k, "fail", null);
                Log("ERROR: " + ex.Message);
                SetStatus(ex.Message, Red);
                Ui(delegate { _go.Text = L.T("Retry"); _go.Enabled = true; });
            }
            if (_auto) { Thread.Sleep(3000); Ui(delegate { Close(); }); }
        }

        /// <summary>An installer next to this .exe (for PCs without fast internet, or tests); null if there is none.</summary>
        static string Beside(string pattern)
        {
            try
            {
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                string[] f = Directory.GetFiles(dir, pattern);
                Array.Sort(f);
                return f.Length > 0 ? f[f.Length - 1] : null;
            }
            catch { return null; }
        }

        // 1) Cloudflare WARP in managed mode (mdm.xml) with the service token: it doesn't ask to sign in.
        void SetupWarp()
        {
            string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Cloudflare\Cloudflare WARP\warp-cli.exe");
            string mdm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Cloudflare\mdm.xml");
            if (Program.IsLumenBoxHost()) throw new Exception(L.T("This PC is the one running LumenBox: the invitation is for your friend’s PC."));
            if (File.Exists(cli) && WarpServiceDisabled())
                throw new Exception(L.T("Cloudflare WARP is turned off on this PC (its service is disabled), so I can’t use it. Turn on the “Cloudflare WARP” service and click “Retry”."));
            if (File.Exists(mdm))
            {
                var m = Regex.Match(File.ReadAllText(mdm), "<key>organization</key>\\s*<string>([^<]*)</string>");
                if (m.Success && m.Groups[1].Value != _inv.Organization)
                {
                    bool ok = false;
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            Invoke((Action)delegate
                            {
                                if (IsDisposed) return;
                                ok = MessageBox.Show(this, L.T("Your Cloudflare WARP is already set up for another organization (“{0}”).", m.Groups[1].Value) + "\n\n" +
                                    L.T("If you continue, it switches to {0}’s and you will leave the other one. Continue?", _inv.Owner), "LumenBox",
                                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                            });
                        }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { }
                    }
                    if (!ok) throw new Exception(L.T("Cancelled: your Cloudflare WARP was not touched."));
                }
            }
            if (!File.Exists(cli))
            {
                string local = Beside("Cloudflare_WARP*.msi");
                // Checked and installed from a folder only administrators can write: nothing can swap it in between.
                string msi = Path.Combine(SecureWorkDir(), "Cloudflare_WARP.msi");
                try
                {
                    if (local == null)
                    {
                        Log("Downloading Cloudflare WARP from downloads.cloudflareclient.com...");
                        Download("https://downloads.cloudflareclient.com/v1/download/windows/ga", msi);
                    }
                    else { Log("Using the WARP installer next to the invitation: " + Path.GetFileName(local)); File.Copy(local, msi, true); }
                    string signer = VerifySignature(msi);
                    if (signer == null || !Regex.IsMatch(signer, "O=\"?Cloudflare, Inc")) throw new Exception(L.T("The WARP installer is not signed by Cloudflare: I won’t install it."));
                    Log("Valid signature (Cloudflare). Installing...");
                    int code = RunWait("msiexec.exe", "/i \"" + msi + "\" /qn /norestart ORGANIZATION=" + _inv.Organization, 600);
                    if (code != 0 && code != 3010) throw new Exception(L.T("Cloudflare WARP could not be installed (code {0}).", code));
                }
                finally { try { Directory.Delete(Path.GetDirectoryName(msi), true); } catch { } }
            }
            else Log("Cloudflare WARP was already installed.");

            // After installing: the installer rewrites mdm.xml with only the organization.
            Directory.CreateDirectory(Path.GetDirectoryName(mdm));
            string xml = "<dict>\n  <key>organization</key>\n  <string>" + _inv.Organization + "</string>\n" +
                         "  <key>auth_client_id</key>\n  <string>" + _inv.ClientId + "</string>\n" +
                         "  <key>auth_client_secret</key>\n  <string>" + _inv.ClientSecret + "</string>\n" +
                         "  <key>auto_connect</key>\n  <integer>1</integer>\n  <key>onboarding</key>\n  <false/>\n</dict>\n";
            // Registered earlier with other credentials: that registration is no longer valid, the client registers again with these.
            string oldXml = File.Exists(mdm) ? File.ReadAllText(mdm) : "";
            if (File.Exists(cli) && oldXml != xml) RunOutput(cli, "--accept-tos registration delete", 30);
            File.WriteAllText(mdm, xml, new UTF8Encoding(false));
            RunWait("icacls.exe", "\"" + mdm + "\" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F", 30);
            Log("WARP configuration written. Restarting the service...");
            RestartWarp();
            string st = "";
            bool renewed = false;
            for (int t = 0; t < 60; t++)
            {
                Thread.Sleep(3000);
                st = RunOutput(cli, "--accept-tos status", 20);
                if (st.Contains("Registration Missing") && !renewed && t >= 5)
                {
                    // Enrollment with the token failed and the client doesn't retry by itself: restarting the service repeats it
                    // ("registration new" would open the browser).
                    Log("WARP not registered: trying again.");
                    RunOutput(cli, "--accept-tos registration delete", 30);
                    RestartWarp();
                    renewed = true;
                }
                if (st.Contains("Connected")) { Log("WARP connected."); HideWarpUi(true); if (_inv.Broker != null) JoinGroup(cli); return; }
                if (t == 10 || t == 30) RunOutput(cli, "--accept-tos connect", 20);
            }
            throw new Exception(L.T("Cloudflare WARP does not manage to connect ({0}). Check your internet connection and click “Retry”.", Regex.Replace(st, "\\s+", " ").Trim()));
        }

        /// <summary>The CloudflareWARP service is disabled (start type 4): it can't be started, so nothing is changed.</summary>
        static bool WarpServiceDisabled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\CloudflareWARP"))
                    return k != null && Convert.ToInt32(k.GetValue("Start", 2)) == 4;
            }
            catch { return false; }
        }

        // WARP without a window: its service (warp-svc) makes the connection; the tray app isn't needed and, since the
        // organization doesn't install its root certificate (traffic isn't inspected), it shows a "missing certificate" warning.
        // It is removed from the startup programs (if permissions allow) and the one in this session is closed.
        void HideWarpUi(bool machine)
        {
            if (machine)
                try
                {
                    using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                        if (k != null && k.GetValue("CloudflareWARP") != null) { k.DeleteValue("CloudflareWARP", false); Log("The WARP app no longer opens when Windows starts (WARP keeps working in the background)."); }
                }
                catch { }
            int me = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName("Cloudflare WARP"))
                try { if (p.SessionId == me) p.Kill(); } catch { }
        }

        // 1b) With the broker: this PC joins the inviter's group (otherwise Gateway blocks the traffic to their user).
        void RestartWarp()
        {
            using (var sc = new ServiceController("CloudflareWARP"))
            {
                try { if (sc.Status != ServiceControllerStatus.Stopped) { sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); } } catch (Exception ex) { Log("Stopping WARP: " + ex.Message); }
                sc.Start(); sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
        }

        void JoinGroup(string cli)
        {
            string last = "";
            for (int t = 0; t < 30; t++)
            {
                string ip = WarpIp();
                string dev = DeviceId(cli);
                if (ip != null && dev != null)
                {
                    try
                    {
                        string body = "{\"groupId\":\"" + _inv.GroupId + "\",\"groupSecret\":\"" + _inv.GroupSecret + "\",\"ip\":\"" + ip + "\",\"deviceId\":\"" + dev + "\"" +
                                      (_inv.Tag != null ? ",\"tag\":\"" + _inv.Tag + "\"" : "") + "}";
                        using (var w = NewClient())
                        {
                            w.Headers[HttpRequestHeader.ContentType] = "application/json";
                            w.UploadString(_inv.Broker + "/v1/join", body);
                        }
                        Log("This PC is in " + _inv.Owner + "'s group (" + ip + ").");
                        return;
                    }
                    catch (WebException ex)
                    {
                        last = ex.Message;
                        HttpStatusCode? status = null;
                        using (var resp = ex.Response)
                        {
                            if (resp != null)
                            {
                                var http = resp as HttpWebResponse;
                                if (http != null) status = http.StatusCode;
                                try { using (var r = new StreamReader(resp.GetResponseStream())) last = r.ReadToEnd(); } catch { }
                            }
                        }
                        string errText = JsonError(last);
                        last = errText + " [" + ip + "]";
                        if (status == (HttpStatusCode)410)
                            throw new RevokedException(L.T("{0} has removed your access to “{1}”. If it is a mistake, ask them for a new invitation.", _inv.Owner, _inv.Machine));
                        if (status == HttpStatusCode.NotFound || status == (HttpStatusCode)400)
                            throw new Exception(L.T("The invitation is no longer valid ({0}). Ask {1} for another one.", errText, _inv.Owner));
                    }
                }
                else last = ip == null ? L.T("no WARP IP yet") : L.T("no device ID yet");
                Thread.Sleep(3000);
            }
            throw new Exception(L.T("I couldn’t join {0}’s group: {1}. Click “Retry”.", _inv.Owner, JsonError(last)));
        }

        static string JsonError(string s)
        {
            var m = Regex.Match(s ?? "", "\"error\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return (s ?? "").Trim();
            try { return Regex.Unescape(m.Groups[1].Value); }
            catch { return m.Groups[1].Value; }
        }

        // IP of this PC on the WARP network (Cloudflare adapter, 100.96.0.0/12).
        // Other VPNs (Tailscale, ZeroTier, Radmin...) also use 100.64.0.0/10: the Cloudflare adapter first.
        static string WarpIp()
        {
            string any = null;
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                bool cf = Regex.IsMatch(ni.Name + " " + ni.Description, "Cloudflare|WARP", RegexOptions.IgnoreCase);
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = a.Address.GetAddressBytes();
                    if (b[0] != 100 || b[1] < 96 || b[1] > 111) continue;
                    if (cf) return a.Address.ToString();
                    if (any == null) any = a.Address.ToString();
                }
            }
            return any;
        }

        // Device id in Cloudflare (warp-cli registration show).
        static string DeviceId(string cli)
        {
            string o = RunOutput(cli, "--accept-tos registration show", 20);
            var m = Regex.Match(o, "Device ID:\\s*([0-9a-fA-F-]{8,64})");
            return m.Success ? m.Groups[1].Value : null;
        }

        // 2) The user's Sunshine answers through WARP.
        // With WARP a TCP connection proves nothing: Cloudflare's proxy accepts the connection even if Gateway blocks it afterwards.
        // A reply from Sunshine is needed. After joining the group, the Gateway rule takes 1-2 minutes to apply.
        void WaitReachable()
        {
            // When playing it was already in the group: if it doesn't answer in 2.5 minutes, most likely the PC is off.
            DateTime start = DateTime.UtcNow, end = start.AddMinutes(_playMode ? 2.5 : 4);
            int rejoins = 0;
            for (int t = 0; DateTime.UtcNow < end; t++)
            {
                if (SunshineAnswers(_inv.Host, _inv.Port, 5000)) { Log("The PC answers at " + _inv.Address + "."); return; }
                if (t == 3) Log("Waiting for Cloudflare to open the way (it can take a couple of minutes)...");
                // If another device joined the group at the same time, the join may have been lost: it is repeated (no change if it is already in).
                if (_inv.Broker != null && rejoins < 2 && DateTime.UtcNow - start > TimeSpan.FromSeconds(75 * (rejoins + 1)))
                {
                    rejoins++;
                    try { JoinGroup(WarpCli()); } catch (RevokedException) { throw; } catch (Exception ex) { Log(ex.Message); }
                }
                Thread.Sleep(3000);
            }
            throw new Exception(L.T("I can’t reach “{0}”. It may be off: ask {1} to turn it on and click “Retry”.", _inv.Machine, _inv.Owner));
        }

        // 3) Moonlight: LumenBox's build (Moonlight with video super resolution and microphone, github.com/Mau8283/moonlight-qt),
        // always the exact version below. It is unsigned, so instead of a signature the .zip must have this SHA-256: a different
        // file is never installed. To update it, publish a new release on the fork and change these three values.
        const string MoonlightBuild = "050bc1c";
        const string MoonlightZipUrl = "https://github.com/Mau8283/moonlight-qt/releases/download/lumenbox-050bc1c/Moonlight-LumenBox-x64-050bc1c.zip";
        const string MoonlightZipSha256 = "b2ef2d57d3229da2ae2d65a82eef1e158fa6ba74e4c0ab7ef6ed748d75c972a3";

        /// <summary>Where LumenBox's Moonlight lives (in Program Files: only an administrator can change it).</summary>
        static string MoonlightDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Moonlight LumenBox");
        }

        string EnsureMoonlight()
        {
            string dir = MoonlightDir(), exe = Path.Combine(dir, "Moonlight.exe"), stamp = Path.Combine(dir, "lumenbox-build.txt");
            if (File.Exists(exe) && File.Exists(stamp) && File.ReadAllText(stamp).Trim() == MoonlightZipSha256)
            {
                Log("Moonlight (LumenBox build " + MoonlightBuild + ") was already installed.");
                return exe;
            }
            string local = Beside("Moonlight-LumenBox-x64-*.zip");   // for PCs without fast internet, or tests
            // Checked and unpacked from a folder only administrators can write: nothing can swap it in between.
            string zip = Path.Combine(SecureWorkDir(), Path.GetFileName(MoonlightZipUrl));
            bool downloaded = true;
            if (local == null)
            {
                Log("Downloading Moonlight (LumenBox build " + MoonlightBuild + ")...");
                Download(MoonlightZipUrl, zip);
            }
            else { Log("Using the Moonlight next to the invitation: " + Path.GetFileName(local)); File.Copy(local, zip, true); }
            try
            {
                if (Sha256(zip) != MoonlightZipSha256)
                    throw new Exception(L.T("The Moonlight download is not the expected one (its fingerprint doesn’t match): I won’t install it. Click “Retry”; if it happens again, tell the person who invited you."));
                Log("Fingerprint OK (SHA-256).");
                InstallMoonlightZip(zip, dir);
                File.WriteAllText(stamp, MoonlightZipSha256);
                Log("Moonlight installed in " + dir + ".");
            }
            finally { if (downloaded) try { Directory.Delete(Path.GetDirectoryName(zip), true); } catch { } }
            return exe;
        }

        /// <summary>
        /// A work folder inside Program Files: only administrators can write there (and this program runs elevated here), so
        /// nothing running as the user can swap a file between checking it and installing it. %ProgramData% or %TEMP% would not do.
        /// </summary>
        static string SecureWorkDir()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LumenBox Friend download");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            return dir;
        }
        static string Sha256(string file)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Unpacks the Moonlight .zip into a new folder next to the final one and then swaps them, so a failure halfway leaves the old one working.</summary>
        static void InstallMoonlightZip(string zip, string dir)
        {
            string fresh = dir + ".new", old = dir + ".old-" + DateTime.UtcNow.Ticks;
            // Earlier leftovers: a Moonlight that was open during an update keeps its old folder locked until it closes.
            foreach (string d in Directory.GetDirectories(Path.GetDirectoryName(dir), Path.GetFileName(dir) + ".old*"))
                try { Directory.Delete(d, true); } catch { }
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, fresh);   // it refuses entries that would land outside the folder
            if (!File.Exists(Path.Combine(fresh, "Moonlight.exe"))) throw new Exception(L.T("The Moonlight download is damaged. Click “Retry”."));
            if (Directory.Exists(dir))
            {
                // An open Moonlight doesn't prevent renaming its folder: it keeps running from the old one until it closes.
                try { Directory.Move(dir, old); }
                catch (IOException) { throw new Exception(L.T("Close Moonlight and click “Retry”: it has to be updated.")); }
            }
            Directory.Move(fresh, dir);
            try { if (Directory.Exists(old)) Directory.Delete(old, true); } catch { }
        }

        /// <summary>
        /// Moonlight's settings for playing over the internet: 10 Mbps (and no automatic bitrate, which would raise it again when
        /// the resolution changes), no V-Sync (less latency) and the system keyboard shortcuts (Alt+Tab, Windows key...) go to
        /// the game in full screen. Moonlight keeps them in HKCU (QSettings: integers as DWORD, booleans as "true"/"false").
        /// The friend can change them later in Moonlight; only this setup writes them.
        /// </summary>
        void ConfigureMoonlight()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Moonlight Game Streaming Project\Moonlight"))
                {
                    k.SetValue("bitrate", 10000, Microsoft.Win32.RegistryValueKind.DWord);
                    k.SetValue("autoadjustbitrate", "false", Microsoft.Win32.RegistryValueKind.String);
                    k.SetValue("vsync", "false", Microsoft.Win32.RegistryValueKind.String);
                    k.SetValue("capturesyskeys", 1, Microsoft.Win32.RegistryValueKind.DWord);   // 0 never, 1 in full screen, 2 always
                }
                Log("Moonlight: 10 Mbps, V-Sync off, system keyboard shortcuts captured in full screen.");
            }
            catch (Exception ex) { Log("Could not set Moonlight's settings: " + ex.Message); }
        }

        static string FindMoonlight()
        {
            string own = Path.Combine(MoonlightDir(), "Moonlight.exe");
            if (File.Exists(own)) return own;   // LumenBox's build first; the official one if this setup never ran (old shortcuts)
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string p = Path.Combine(root, @"Moonlight Game Streaming\Moonlight.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        // 4) Pair with the invitation PIN. The LumenBox service sees the request in Sunshine and enters the same PIN.
        // Moonlight 6.x, in "pair" mode, keeps its window open after pairing until someone closes the message.
        // That's why success is seen in its registry: the host with this address gets the server certificate (srvcert).
        void Pair()
        {
            string before = MoonlightCert();
            // Opening the same invitation again (to repair WARP) doesn't pair again. A new invitation does, even if
            // Moonlight keeps the earlier certificate (for example, if the access was removed and they were invited again).
            if (before != null && PairedMarkerExists()) { Log("Moonlight was already paired with this PC."); return; }
            Log("Moonlight pair " + _inv.Address + " (invitation PIN)...");
            bool reset = before == null;   // when it starts, Moonlight leaves the certificate empty; the real one arrives at the end
            var psi = new ProcessStartInfo(_moonlight, "pair " + _inv.Address + " --pin " + _inv.Pin) { UseShellExecute = false };
            using (var p = Process.Start(psi))
            {
                DateTime end = DateTime.UtcNow.AddSeconds(150), nextList = DateTime.UtcNow.AddSeconds(12);
                while (DateTime.UtcNow < end)
                {
                    // If Moonlight already had this PC's certificate, pairing again doesn't change the registry:
                    // it is checked by asking for the app list, which only answers with a paired PC.
                    if (!reset && DateTime.UtcNow >= nextList)
                    {
                        nextList = DateTime.UtcNow.AddSeconds(10);
                        if (MoonlightPaired())
                        {
                            Log("Paired.");
                            SavePairedMarker();
                            try { p.CloseMainWindow(); } catch { }
                            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } }
                            return;
                        }
                    }
                    if (p.WaitForExit(1000))
                    {
                        if (p.ExitCode == 0 || (reset && MoonlightCert() != null)) { Log("Paired."); SavePairedMarker(); return; }
                        break;
                    }
                    string now = MoonlightCert();
                    if (now == null) reset = true;
                    else if (reset || now != before)
                    {
                        Log("Paired.");
                        SavePairedMarker();
                        Thread.Sleep(1500);   // let Moonlight finish saving
                        try { p.CloseMainWindow(); } catch { }
                        if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } }
                        return;
                    }
                }
                if (!p.HasExited) try { p.Kill(); } catch { }
            }
            throw new Exception(L.T("Pairing failed. Check that {0} has LumenBox open or its service running, and click “Retry”.", _inv.Owner) + " " +
                                L.T("If the invitation is old, ask for a new one."));
        }

        // "moonlight list <address> --csv" writes the apps (rows that start with quotes) only if the PC is paired.
        // Moonlight doesn't exit by itself after listing: the output is read for a few seconds and it is closed.
        bool MoonlightPaired()
        {
            try
            {
                var sb = new StringBuilder();
                var psi = new ProcessStartInfo(_moonlight, "list " + _inv.Address + " --csv") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    for (int k = 0; k < 16 && !p.HasExited; k++)
                    {
                        Thread.Sleep(500);
                        lock (sb) if (Regex.IsMatch(sb.ToString(), "^\"[^\"]+\",\\d+", RegexOptions.Multiline)) break;
                    }
                    if (!p.HasExited) try { p.Kill(); } catch { }
                    lock (sb) return Regex.IsMatch(sb.ToString(), "^\"[^\"]+\",\\d+", RegexOptions.Multiline);
                }
            }
            catch { return false; }
        }

        // Invitations already paired on this PC (one fingerprint per invitation, without the PIN in clear).
        static string MarkerFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"LumenBox\paired.txt"); } }


        string MarkerKey()
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(_inv.Address + "|" + _inv.Pin + "|" + _inv.ExpiresUtc.Ticks));
                return BitConverter.ToString(h, 0, 12).Replace("-", "");
            }
        }

        bool PairedMarkerExists()
        {
            try { return File.Exists(MarkerFile) && Array.IndexOf(File.ReadAllLines(MarkerFile), MarkerKey()) >= 0; } catch { return false; }
        }

        void SavePairedMarker()
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(MarkerFile)); File.AppendAllText(MarkerFile, MarkerKey() + Environment.NewLine); } catch { }
        }

        // srvcert of the Moonlight host that points to this invitation (manual or local address with the same port), or null.
        string MoonlightCert()
        {
            try
            {
                using (var hosts = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Moonlight Game Streaming Project\Moonlight\hosts"))
                {
                    if (hosts == null) return null;
                    foreach (string n in hosts.GetSubKeyNames())
                    {
                        using (var h = hosts.OpenSubKey(n))
                        {
                            if (h == null) continue;
                            bool match = (Convert.ToString(h.GetValue("manualaddress")) == _inv.Host && Convert.ToString(h.GetValue("manualport")) == _inv.Port.ToString())
                                      || (Convert.ToString(h.GetValue("localaddress")) == _inv.Host && Convert.ToString(h.GetValue("localport")) == _inv.Port.ToString());
                            if (!match) continue;
                            object v = h.GetValue("srvcert");
                            string cert = v is byte[] ? Convert.ToBase64String((byte[])v) : Convert.ToString(v);
                            // When pairing starts, Moonlight saves an empty certificate ("BEGIN"/"END" with nothing in between):
                            // it only counts if it carries the real certificate (hundreds of characters).
                            if (cert != null && cert.Contains("BEGIN CERTIFICATE") && cert.Length > 300) return cert;
                            if (v is byte[] && ((byte[])v).Length > 300) return cert;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        void CreateShortcut()
        {
            try
            {
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnk = Path.Combine(desk, L.T("Play on {0}", SafeName(_inv.Machine)) + ".lnk");
                // The invitation stays in %LOCALAPPDATA%\LumenBox and the shortcut opens it with --play: so, before each
                // session, it checks WARP and joins the group again (in case the IP changed). Without the broker, it opens Moonlight directly.
                string target = _moonlight, arguments = "stream " + _inv.Address + " \"" + _inv.App + "\"";
                if (_inv.Broker != null)
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumenBox");
                    Directory.CreateDirectory(dir);
                    // A single "LumenBox Friend.exe" (always the same, signable) and the invitation next to it, in its folder.
                    string copy = Path.Combine(dir, "LumenBox Friend.exe");
                    if (!SamePath(copy, Application.ExecutablePath))
                    {
                        try { File.Copy(Application.ExecutablePath, copy, true); }
                        catch (IOException) { if (!File.Exists(copy)) throw; }   // in use by another session: the existing one is fine
                    }
                    string invDir = Path.Combine(dir, "invitations");
                    Directory.CreateDirectory(invDir);
                    string saved = Path.Combine(invDir, SafeName(_inv.Machine) + " (" + SafeName(_inv.Owner) + ")" + Invite.Extension);
                    if (!SamePath(saved, _inv.FilePath)) File.WriteAllText(saved, _inv.Block + "\r\n");
                    target = copy; arguments = "--play \"" + saved + "\"";
                }
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                object sc = null;
                try
                {
                    sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                    Type st = sc.GetType();
                    st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target });
                    st.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { arguments });
                    st.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { L.T("Play on “{0}” from {1}", _inv.Machine, _inv.Owner) });
                    st.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { _moonlight + ",0" });   // Moonlight's icon
                    st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                }
                finally
                {
                    if (sc != null) try { Marshal.FinalReleaseComObject(sc); } catch { }
                    if (shell != null) try { Marshal.FinalReleaseComObject(shell); } catch { }
                }
                Log("Desktop shortcut: " + Path.GetFileName(lnk));
            }
            catch (Exception ex) { Log("Could not create the shortcut: " + ex.Message); }
        }

        void Play()
        {
            try { Process.Start(new ProcessStartInfo(_moonlight, "stream " + _inv.Address + " \"" + _inv.App + "\"") { UseShellExecute = false }); Close(); }
            catch (Exception ex) { SetStatus(L.T("I couldn’t open Moonlight: {0}", ex.Message), Red); }
        }

        static bool SamePath(string a, string b) { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }

        static string SafeName(string s)
        {
            s = s ?? "";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.');
            return s.Length > 0 ? s : "PC";
        }

        // ---------- utilities ----------

        static WebClient NewClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;   // TLS 1.2 and 1.3
            var w = new WebClient();
            w.Headers[HttpRequestHeader.UserAgent] = "LumenBox-Invite/1.0";
            return w;
        }

        static void Download(string url, string file) { using (var w = NewClient()) w.DownloadFile(url, file); }
        static string DownloadString(string url) { using (var w = NewClient()) return w.DownloadString(url); }

        static bool SunshineAnswers(string host, int port, int ms)
        {
            try
            {
                var rq = (HttpWebRequest)WebRequest.Create("http://" + host + ":" + port + "/serverinfo");
                rq.Timeout = ms; rq.ReadWriteTimeout = ms; rq.Proxy = null;
                using (var rs = (HttpWebResponse)rq.GetResponse()) return true;
            }
            catch (WebException ex) { using (ex.Response) return ex.Response != null; }   // an HTTP error is also a reply from Sunshine
            catch { return false; }
        }

        int RunWait(string file, string args, int timeoutSec)
        {
            var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true };
            using (var p = Process.Start(psi))
            {
                if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } return -1; }
                return p.ExitCode;
            }
        }

        static string RunOutput(string file, string args, int timeoutSec)
        {
            try
            {
                var sb = new StringBuilder();
                var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } }
                    else { p.WaitForExit(); }
                    lock (sb) return sb.ToString();
                }
            }
            catch (Exception ex) { return ex.Message; }
        }

        // Valid Authenticode signature (WinVerifyTrust) -> certificate subject; null if it has none or it isn't valid.
        static string VerifySignature(string file)
        {
            var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)), pcwszFilePath = file };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(fileInfo));
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)), dwUIChoice = 2 /* WTD_UI_NONE */, fdwRevocationChecks = 0,
                dwUnionChoice = 1 /* WTD_CHOICE_FILE */, pFile = pFile, dwStateAction = 0, dwProvFlags = 0x10 /* WTD_CACHE_ONLY_URL_RETRIEVAL */
            };
            int r;
            try { var g = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); r = WinVerifyTrust(IntPtr.Zero, ref g, ref data); }
            finally
            {
                Marshal.DestroyStructure(pFile, typeof(WINTRUST_FILE_INFO));
                Marshal.FreeHGlobal(pFile);
            }
            if (r != 0) return null;
            try
            {
                using (var cert = X509Certificate.CreateFromSignedFile(file)) return cert.Subject;
            }
            catch { return null; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WINTRUST_FILE_INFO { public uint cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_DATA
        {
            public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public uint dwUIChoice; public uint fdwRevocationChecks;
            public uint dwUnionChoice; public IntPtr pFile; public uint dwStateAction; public IntPtr hWVTStateData; public IntPtr pwszURLReference;
            public uint dwProvFlags; public uint dwUIContext; public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
    }
}
