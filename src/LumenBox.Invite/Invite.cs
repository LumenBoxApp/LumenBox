// LumenBox: invitation to play on a LumenBox user from outside the home.
//
// This .exe ("LumenBox Friend") is always the same, so it can be signed and build reputation in SmartScreen and Defender.
// The data of each invitation (Cloudflare WARP organization and token, user address, pairing PIN...)
// goes separately, in a .lumenbox file (Marker + base64 + #END#) that the app puts in a .zip next to the .exe. It looks for it as an
// argument, next to the .exe or by asking the friend.
// When opened, on the friend's PC:
//   1. installs Cloudflare WARP (from the official site, signed by Cloudflare) and joins it to the owner's organization,
//   2. checks that it reaches the LumenBox user through WARP,
//   3. installs Moonlight if missing (from its official GitHub),
//   4. pairs Moonlight with the invitation PIN (the LumenBox service enters the same PIN in Sunshine),
//   5. copies itself to %LOCALAPPDATA%\LumenBox (with the invitation in invitations\) and leaves a "Play on ..." shortcut
//      on the desktop that opens it with --play "<invitation>".
// With --play (not elevated): connects WARP, joins the group again with the current IP (in case it changed) and opens Moonlight.
//
// Compiled with the .NET Framework 4 csc (C# 5), which ships with Windows: see tools\Build-Installer.ps1.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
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
            bool auto = Array.IndexOf(args, "--auto") >= 0;
            bool play = Array.IndexOf(args, "--play") >= 0;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // The invitation is a separate .lumenbox file (as an argument, or next to the .exe).
            string path = null;
            foreach (string a in args) if (!a.StartsWith("--", StringComparison.Ordinal)) { path = a; break; }
            Invite inv;
            string error;
            if (!Invite.TryLoad(path, auto, out inv, out error))
            {
                if (!auto && error != null) MessageBox.Show(error, "LumenBox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            if (!play && !IsAdmin())
            {
                // Installing WARP and Moonlight needs administrator: it relaunches elevated (Windows asks once).
                string again = (auto ? "--auto " : "") + "\"" + inv.FilePath + "\"";
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, again) { UseShellExecute = true, Verb = "runas" }))
                    {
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
            var form = new MainForm(inv, auto, play);
            Application.Run(form);
            return form.Succeeded ? 0 : 1;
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
                inv.Host = Get(d, "host"); inv.Port = int.Parse(Get(d, "port"));
                inv.Machine = Get(d, "machine"); inv.Owner = Get(d, "owner"); inv.Friend = Get(d, "friend");
                inv.Pin = Get(d, "pin"); inv.App = d.ContainsKey("app") ? d["app"] : "Desktop";
                inv.ExpiresUtc = DateTime.Parse(Get(d, "expires"), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                if (!Regex.IsMatch(inv.Organization, "^[a-z0-9-]{3,63}$") || !Regex.IsMatch(inv.Pin, "^\\d{4}$") ||
                    !Regex.IsMatch(inv.Host, "^100\\.(9[6-9]|1[01][0-9]|12[0-7])\\.\\d{1,3}\\.\\d{1,3}$"))
                    throw new FormatException("data out of range");
                if (d.ContainsKey("broker"))
                {
                    inv.Broker = Get(d, "broker").TrimEnd('/'); inv.GroupId = Get(d, "gid"); inv.GroupSecret = Get(d, "gsec");
                    if (!inv.Broker.StartsWith("https://", StringComparison.Ordinal) || !Regex.IsMatch(inv.GroupId, "^[0-9a-f]{16}$") ||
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

    sealed class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(7, 9, 18), Panel = Color.FromArgb(14, 18, 32), Line = Color.FromArgb(34, 42, 68);
        static readonly Color Text1 = Color.FromArgb(234, 240, 255), Muted = Color.FromArgb(138, 147, 178);
        static readonly Color Cyan = Color.FromArgb(30, 232, 255), Green = Color.FromArgb(46, 242, 184), Red = Color.FromArgb(255, 92, 122), Amber = Color.FromArgb(255, 181, 71);

        readonly Invite _inv;
        readonly Label[] _icons = new Label[4];
        readonly Label[] _texts = new Label[4];
        readonly Label _status;
        readonly Button _go, _play;
        readonly TextBox _log;
        readonly string _logFile = Path.Combine(Path.GetTempPath(), "LumenBox-Invite.log");
        string _moonlight;
        readonly bool _auto, _playMode;
        public bool Succeeded { get; private set; }

        public MainForm(Invite inv, bool auto, bool play)
        {
            _inv = inv;
            _auto = auto;
            _playMode = play;
            if (auto || play) Shown += delegate { Start(); };
            Text = "LumenBox: " + L.T("play on “{0}”", inv.Machine);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BackColor = Bg; ForeColor = Text1;
            Font = new Font("Segoe UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            ClientSize = new Size(560, 520);
            StartPosition = FormStartPosition.CenterScreen;

            var title = new Label { Text = L.T("Play on “{0}”", inv.Machine), Font = new Font("Segoe UI Semibold", 18f), ForeColor = Text1, AutoSize = true, Location = new Point(28, 22) };
            var sub = new Label
            {
                Text = L.T("{0} has invited you to their gaming PC.", inv.Owner) + "\n" + L.T("This installs Cloudflare WARP (only to reach that PC: the rest of your internet does not change) and Moonlight, and gets everything ready."),
                ForeColor = Muted, Location = new Point(30, 66), Size = new Size(500, 64)
            };
            Controls.Add(title); Controls.Add(sub);

            if (play) sub.Text = L.T("Connecting to {0}’s PC...", inv.Owner);
            string[] steps = play
                ? new[] { L.T("Secure connection (Cloudflare WARP)"), L.T("Join {0}’s network", inv.Owner), L.T("Reach {0}’s PC", inv.Owner), L.T("Open Moonlight") }
                : new[] { L.T("Secure connection (Cloudflare WARP)"), L.T("Reach {0}’s PC", inv.Owner), "Moonlight", L.T("Pair") };
            for (int k = 0; k < 4; k++)
            {
                int y = 146 + k * 40;
                _icons[k] = new Label { Text = "○", ForeColor = Muted, Font = new Font("Segoe UI Symbol", 13f), Location = new Point(32, y - 2), Size = new Size(30, 30) };
                _texts[k] = new Label { Text = steps[k], ForeColor = Muted, Location = new Point(66, y + 2), Size = new Size(460, 26) };
                Controls.Add(_icons[k]); Controls.Add(_texts[k]);
            }
            _status = new Label { Text = "", ForeColor = Muted, Location = new Point(30, 312), Size = new Size(500, 44) };
            Controls.Add(_status);

            _log = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Panel, ForeColor = Muted,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 8.5f), Location = new Point(30, 360), Size = new Size(500, 92)
            };
            Controls.Add(_log);

            _go = MakeButton(L.T("Connect"), true); _go.Location = new Point(30, 466); _go.Click += delegate { Start(); };
            _play = MakeButton(L.T("Play"), true); _play.Location = new Point(196, 466); _play.Enabled = false; _play.Visible = false;
            _play.Click += delegate { Play(); };
            var close = MakeButton(L.T("Close"), false); close.Location = new Point(430, 466); close.Width = 100; close.Click += delegate { Close(); };
            Controls.Add(_go); Controls.Add(_play); Controls.Add(close);

            if (play) _go.Visible = false;
            else if (DateTime.UtcNow > inv.ExpiresUtc)
                SetStatus(L.T("This invitation expired on {0}. If you had already paired, it may still work; if not, ask for another one.", inv.ExpiresUtc.ToLocalTime().ToString("d", L.Culture)), Amber);
        }

        Button MakeButton(string text, bool primary)
        {
            var b = new Button
            {
                Text = text, Size = new Size(150, 38), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
                BackColor = primary ? Color.FromArgb(108, 99, 255) : Panel, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 10f)
            };
            b.FlatAppearance.BorderColor = primary ? Color.FromArgb(108, 99, 255) : Line;
            return b;
        }

        // ---------- UI (from any thread) ----------

        void Ui(Action a) { if (InvokeRequired) BeginInvoke(a); else a(); }

        void Step(int k, string state, string text)
        {
            Ui(delegate
            {
                _icons[k].Text = state == "run" ? "◔" : state == "ok" ? "✓" : state == "fail" ? "✗" : "○";
                _icons[k].ForeColor = state == "run" ? Cyan : state == "ok" ? Green : state == "fail" ? Red : Muted;
                _texts[k].ForeColor = state == "wait" ? Muted : Text1;
                if (text != null) _texts[k].Text = text;
            });
        }

        void SetStatus(string text, Color color) { Ui(delegate { _status.Text = text; _status.ForeColor = color; }); }

        void Log(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
            try { File.AppendAllText(_logFile, line + Environment.NewLine); } catch { }
            Ui(delegate { _log.AppendText(line + Environment.NewLine); });
        }

        // ---------- pasos ----------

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
                _moonlight = EnsureMoonlight(); Step(2, "ok", null);

                k = 3; Step(3, "run", null); SetStatus(L.T("Pairing Moonlight with “{0}” (up to 2 minutes)...", _inv.Machine), Muted);
                Pair(); Step(3, "ok", null);

                CreateShortcut();
                HideWarpUi(true);   // in case the WARP app opened after installing
                Succeeded = true;
                Log("Done.");
                SetStatus(L.T("Done! Click “Play”. You also have “Play on {0}” on your desktop.", _inv.Machine), Green);
                Ui(delegate { _go.Visible = false; _play.Location = new Point(30, 466); _play.Visible = true; _play.Enabled = true; _play.Focus(); });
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
            if (File.Exists(mdm))
            {
                var m = Regex.Match(File.ReadAllText(mdm), "<key>organization</key>\\s*<string>([^<]*)</string>");
                if (m.Success && m.Groups[1].Value != _inv.Organization)
                {
                    bool ok = false;
                    Invoke((Action)delegate
                    {
                        ok = MessageBox.Show(this, L.T("Your Cloudflare WARP is already set up for another organization (“{0}”).", m.Groups[1].Value) + "\n\n" +
                            L.T("If you continue, it switches to {0}’s and you will leave the other one. Continue?", _inv.Owner), "LumenBox",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                    });
                    if (!ok) throw new Exception(L.T("Cancelled: your Cloudflare WARP was not touched."));
                }
            }
            if (!File.Exists(cli))
            {
                string msi = Beside("Cloudflare_WARP*.msi");
                bool downloaded = msi == null;
                if (downloaded)
                {
                    msi = Path.Combine(Path.GetTempPath(), "LumenBox-Cloudflare_WARP.msi");
                    Log("Downloading Cloudflare WARP from downloads.cloudflareclient.com...");
                    Download("https://downloads.cloudflareclient.com/v1/download/windows/ga", msi);
                }
                else Log("Using the WARP installer next to the invitation: " + Path.GetFileName(msi));
                string signer = VerifySignature(msi);
                if (signer == null || !Regex.IsMatch(signer, "O=\"?Cloudflare, Inc")) throw new Exception(L.T("The WARP installer is not signed by Cloudflare: I won’t install it."));
                Log("Valid signature (Cloudflare). Installing...");
                int code = RunWait("msiexec.exe", "/i \"" + msi + "\" /qn /norestart ORGANIZATION=" + _inv.Organization, 600);
                if (code != 0 && code != 3010) throw new Exception(L.T("Cloudflare WARP could not be installed (code {0}).", code));
                if (downloaded) try { File.Delete(msi); } catch { }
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
                        if (ex.Response != null)
                            try { using (var r = new StreamReader(ex.Response.GetResponseStream())) last = r.ReadToEnd(); } catch { }
                        last = JsonError(last) + " [" + ip + "]";
                        var http = ex.Response as HttpWebResponse;
                        if (http != null && http.StatusCode == (HttpStatusCode)410)
                            throw new RevokedException(L.T("{0} has removed your access to “{1}”. If it is a mistake, ask them for a new invitation.", _inv.Owner, _inv.Machine));
                        if (http != null && (http.StatusCode == HttpStatusCode.NotFound || http.StatusCode == (HttpStatusCode)400))
                            throw new Exception(L.T("The invitation is no longer valid ({0}). Ask {1} for another one.", JsonError(last), _inv.Owner));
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
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : (s ?? "").Trim();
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

        // 3) Moonlight: the installed one or, if there is none, the latest from its official GitHub.
        string EnsureMoonlight()
        {
            string exe = FindMoonlight();
            if (exe != null) { Log("Moonlight was already installed."); return exe; }
            string setup = Beside("MoonlightSetup-*.exe");
            bool downloaded = setup == null;
            if (downloaded)
            {
                Log("Looking for the latest Moonlight version on GitHub...");
                string api = DownloadString("https://api.github.com/repos/moonlight-stream/moonlight-qt/releases/latest");
                var m = Regex.Match(api, "\"browser_download_url\"\\s*:\\s*\"(https://github\\.com/moonlight-stream/moonlight-qt/releases/download/[^\"]+/MoonlightSetup-[0-9.]+\\.exe)\"");
                if (!m.Success) throw new Exception(L.T("I can’t find the Moonlight installer. Install it yourself from moonlight-stream.org and click “Retry”."));
                setup = Path.Combine(Path.GetTempPath(), "LumenBox-" + Path.GetFileName(m.Groups[1].Value));
                Log("Downloading " + Path.GetFileName(setup).Substring(9) + "...");
                Download(m.Groups[1].Value, setup);
            }
            else Log("Using the Moonlight installer next to the invitation: " + Path.GetFileName(setup));
            string signer = VerifySignature(setup);
            if (signer == null) throw new Exception(L.T("The Moonlight installer has no valid digital signature: I won’t install it. Install it yourself from moonlight-stream.org and click “Retry”."));
            Log("Valid signature: " + signer);
            Log("Installing Moonlight...");
            int code = RunWait(setup, "/quiet /norestart", 600);
            if (downloaded) try { File.Delete(setup); } catch { }
            exe = FindMoonlight();
            if (exe == null) throw new Exception(L.T("Moonlight could not be installed (code {0}). Install it yourself from moonlight-stream.org and click “Retry”.", code));
            return exe;
        }

        static string FindMoonlight()
        {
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
                object sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { arguments });
                st.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { L.T("Play on “{0}” from {1}", _inv.Machine, _inv.Owner) });
                st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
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

        static string SafeName(string s) { foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s; }

        // ---------- utilidades ----------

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
            catch (WebException ex) { return ex.Response != null; }   // an HTTP error is also a reply from Sunshine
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
                var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(timeoutSec * 1000);
                    return o;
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
            finally { Marshal.FreeHGlobal(pFile); }
            if (r != 0) return null;
            try { return X509Certificate.CreateFromSignedFile(file).Subject; } catch { return null; }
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
