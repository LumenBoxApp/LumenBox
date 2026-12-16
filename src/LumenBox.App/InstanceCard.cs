using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Card of an isolated user: it only shows what the service says; what isn't known shows as "unknown"/"not available".</summary>
public sealed class InstanceCard : INotifyPropertyChanged
{
    private static readonly CultureInfo Ui = L.Culture;
    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static Brush B(string hex) { var b = new SolidColorBrush(C(hex)); b.Freeze(); return b; }
    private static Brush B(Color c, byte alpha) { var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)); b.Freeze(); return b; }

    // State colors matching the logo (cyan / violet), Session (emerald / teal), and warning states.
    private static readonly Color GreenC = C("#2EF2B8"), GrayC = C("#6B7394"), AmberC = C("#FFB547"), RedC = C("#FF5C7A"), CyanC = C("#1EE8FF"), VioletC = C("#9B4DFF"), BlendC = C("#6C63FF"), TealC = C("#00C2A8");
    private static readonly Brush Muted = B("#8A93B2"), Line = B("#222A44"), CardOn = B(VioletC, 0x66), CardOnSession = B(GreenC, 0x66);
    private static readonly Brush VmAccent = Grad(CyanC, VioletC, horizontal: true), VmAvatar = Grad(CyanC, VioletC, horizontal: false);
    private static readonly Brush SessionAccent = Grad(GreenC, TealC, horizontal: true), SessionAvatar = Grad(GreenC, TealC, horizontal: false);
    private static Brush Grad(Color a, Color b, bool horizontal)
    {
        var g = new LinearGradientBrush(a, b, new Point(0, horizontal ? 0.5 : 0), new Point(1, horizontal ? 0.5 : 1));
        g.Freeze();
        return g;
    }

    public InstanceCard(string name) { Name = name; }

    /// <summary>Internal name (folder, VM, commands); it doesn't change.</summary>
    public string Name { get; }
    /// <summary>The visible name: the one the user gave it or, if none, the internal one.</summary>
    public string Title => string.IsNullOrWhiteSpace(_s?.DisplayName) ? Name : _s!.DisplayName!;
    /// <summary>Internal name under the title when it has been renamed.</summary>
    public string InternalNameText => Title == Name ? "" : L.T("internal: {0}", Name);
    public Visibility InternalNameVisibility => Title == Name ? Visibility.Collapsed : Visibility.Visible;
    public string Initial => Title.Length > 0 ? char.ToUpperInvariant(Title[0]).ToString() : "?";
    public bool CanRename => _s is { Error: null, Placeholder: false } && !_sending;

    private InstanceStatus? _s;
    private string? _localError;
    private bool _sending;
    private bool _copied;
    private int _copyGen;

    public bool IsSession => _s?.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase) == true;
    public bool IsHcs => _s?.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase) == true;
    public Visibility VmOnlyVisibility => IsSession ? Visibility.Collapsed : Visibility.Visible;
    public string DiskLabel => IsSession ? L.T("DISK") : L.T("C: DISK");
    public string NetworkLabel => IsSession ? L.T("WINDOWS SESSION") : L.T("INTERNAL NETWORK");
    public string MoreToolTip => IsSession
        ? L.T("More: display, apps, paired devices, idle shutdown, usage graph…")
        : L.T("More: snapshots, copies, backups, limits, game library, usage…");
    public string DeleteToolTip => IsSession
        ? L.T("Remove this user session from LumenBox")
        : L.T("Delete this user and all its data");

    public string StateText { get; private set; } = L.T("unknown");
    public Brush StateBrush { get; private set; } = B(AmberC, 255);
    public Color StateColor { get; private set; } = AmberC;
    public Brush StateBg { get; private set; } = B(AmberC, 0x22);
    public string StateDetail { get; private set; } = "";
    public string SubtitleText { get; private set; } = "";
    public double AccentOpacity { get; private set; } = 0.2;
    public double GlowOpacity { get; private set; }
    public Color GlowColor { get; private set; } = BlendC;
    public Brush CardBorder { get; private set; } = Line;
    public Brush AccentBrush { get; private set; } = VmAccent;
    public Brush AvatarBrush { get; private set; } = VmAvatar;
    public Brush SubtitleBrush { get; private set; } = Muted;

    public string AddressText { get; private set; } = L.T("not available");
    public string MoonlightPrimary { get; private set; } = L.T("not available");
    public string MoonlightOthers { get; private set; } = "";
    public bool HasMoonlightAddress => MoonlightAddress is not null;
    /// <summary>Address to add the PC in Moonlight (first host IP + base port).</summary>
    public string? MoonlightAddress { get; private set; }
    public string CopyGlyph => _copied ? "" : "";   // ✓ / copy
    public string PortsText { get; private set; } = L.T("Ports: not available");

    public string RamText { get; private set; } = L.T("not available");
    public double RamFraction { get; private set; }

    public string SunshineText { get; private set; } = L.T("unknown");
    public Brush SunshineBrush { get; private set; } = Muted;

    public string ResultText { get; private set; } = "";
    public Brush ResultBrush { get; private set; } = Muted;
    public Brush ResultBg { get; private set; } = Brushes.Transparent;
    public Brush ResultBorder { get; private set; } = Brushes.Transparent;
    public Visibility ResultVisibility => string.IsNullOrEmpty(ResultText) ? Visibility.Collapsed : Visibility.Visible;
    public string? LogPath { get; private set; }
    public Visibility LogVisibility => LogPath is null ? Visibility.Collapsed : Visibility.Visible;

    public bool CanStart { get; private set; }
    public bool CanStop { get; private set; }
    /// <summary>Pairing needs the VM running and Sunshine answering.</summary>
    public bool CanPair { get; private set; }
    public bool CanForceStop { get; private set; }
    public bool CanDelete { get; private set; }
    public bool CanRestart { get; private set; }
    public bool HasOperation => _s?.Operation is not null;
    public bool IsRunning => _s?.State == VmStates.Running;
    public long? RamUsedMB => _s?.RamUsedMB;

    public bool Sending
    {
        get => _sending;
        set { _sending = value; Recompute(); }
    }

    public void SetLocalError(string? error) { _localError = error; Recompute(); }

    /// <summary>Shows a ✓ on the copy button for a moment.</summary>
    public async void FlashCopied()
    {
        int gen = ++_copyGen;
        _copied = true; Raise();
        await Task.Delay(1500);
        if (_copyGen == gen) { _copied = false; Raise(); }
    }

    public string CpuText { get; private set; } = L.T("not available");
    public double CpuFraction { get; private set; }
    public string GpuText { get; private set; } = L.T("not available");
    public double GpuFraction { get; private set; }
    public string DiskText { get; private set; } = L.T("unknown");
    public double DiskFraction { get; private set; }
    public string DiskDetail { get; private set; } = "";
    public bool CanResize { get; private set; }
    public InstanceStatus? Status => _s;

    private static string Ago(DateTime utc)
    {
        var m = (int)Math.Max(0, (DateTime.UtcNow - utc).TotalMinutes);
        return m < 1 ? L.T("now") : m < 60 ? L.T("{0} min ago", m) : m < 48 * 60 ? L.T("{0} h ago", m / 60) : L.T("{0} days ago", m / 1440);
    }

    private int _hostCpus;

    public bool CanChangePort { get; private set; }
    public bool CanEditResources { get; private set; }
    public bool CanOptimize { get; private set; }
    /// <summary>What to enter in Moonlight Web to add this user (empty if Moonlight Web isn't installed).</summary>
    public string WebHostText { get; private set; } = "";
    public Visibility WebHostVisibility => WebHostText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private bool _webOn, _webRunning;
    public bool CanOpenWeb { get; private set; }

    /// <summary>Warning that it has something old (LumenBox files or GPU driver); empty if up to date.</summary>
    public string UpdateText { get; private set; } = "";
    public Visibility UpdateVisibility => UpdateText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanUpdate { get; private set; }
    /// <summary>When updating, if it is running it is restarted.</summary>
    public string UpdateButtonText => IsRunning ? L.T("Update (restarts)") : L.T("Update");

    // "Start with Windows" (toggle)
    public bool AutoStart => _s?.AutoStart == true;
    public bool CanToggleAutoStart { get; private set; }
    /// <summary>Rescue mode: with the VM running, even if it has another action in progress (for example, a start that never finishes).</summary>
    public bool CanRescue { get; private set; }
    public Brush AutoStartTrack => AutoStart ? B(CyanC, 0xCC) : Line;
    public Brush AutoStartKnob => AutoStart ? Brushes.White : Muted;
    public HorizontalAlignment AutoStartKnobAlign => AutoStart ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public string AutoStartText => AutoStart ? L.T("Yes") : L.T("No");

    // "Play with friends" (Cloudflare WARP inside the user + invitations)
    public bool CanFriends => _s is { Error: null, Placeholder: false } s && s.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase);
    public string FriendsText
    {
        get
        {
            if (_s?.WarpIp is null) return L.T("Play with friends");
            int n = _s.Invites.Count(i => i.PairedUtc is not null && !i.Revoking);
            return n == 0 ? L.T("Play with friends · on") : n == 1 ? L.T("Play with friends · 1 friend") : L.T("Play with friends · {0} friends", n);
        }
    }

    public void Update(InstanceStatus s, IReadOnlyList<string> hostAddresses, int hostCpus = 0, bool webInstalled = false, bool webRunning = false)
    {
        _webOn = webInstalled;
        _webRunning = webRunning;
        // A new result from the service replaces the local error.
        if (_s?.LastResult?.FinishedUtc != s.LastResult?.FinishedUtc || s.Operation is not null) _localError = null;
        _s = s;
        _hosts = hostAddresses;
        _hostCpus = hostCpus;
        Recompute();
    }

    private IReadOnlyList<string> _hosts = [];

    private void SetState(string text, Color c)
    {
        StateText = text;
        StateColor = c;
        StateBrush = B(c, 255);
        StateBg = B(c, 0x1F);
    }

    private void Recompute()
    {
        var s = _s;
        if (s is null) { Raise(); return; }

        // State
        if (s.Error is not null) { SetState(L.T("not available"), RedC); StateDetail = s.Error; }
        else if (s.Operation is { } op)
        {
            var secs = (int)Math.Max(0, (DateTime.UtcNow - op.StartedUtc).TotalSeconds);
            var label = op.Kind switch
            {
                OperationKinds.Start => L.T("Starting…"),
                OperationKinds.Stop => L.T("Shutting down…"),
                OperationKinds.Pair => L.T("Pairing…"),
                OperationKinds.Create => L.T("Creating…"),
                OperationKinds.Delete => L.T("Deleting…"),
                OperationKinds.Restart => L.T("Restarting…"),
                OperationKinds.Resize => L.T("Enlarging disk…"),
                OperationKinds.Port => L.T("Changing port…"),
                OperationKinds.Optimize => L.T("Freeing RAM…"),
                OperationKinds.Kill => L.T("Forcing shutdown…"),
                OperationKinds.Resources => L.T("Changing RAM/CPU…"),
                OperationKinds.Update => L.T("Updating…"),
                OperationKinds.Remote => L.T("Installing WARP…"),
                OperationKinds.RemoteOff => L.T("Removing WARP…"),
                OperationKinds.Snapshot => L.T("Taking a snapshot…"),
                OperationKinds.SnapshotRestore => L.T("Going back to a snapshot…"),
                OperationKinds.SnapshotDelete => L.T("Deleting a snapshot…"),
                OperationKinds.Template => L.T("Saving the template…"),
                OperationKinds.Backup => L.T("Backing up…"),
                OperationKinds.Limits => L.T("Changing limits…"),
                OperationKinds.Move => L.T("Moving to another drive…"),
                OperationKinds.Library => L.T("Changing the library…"),
                OperationKinds.LibraryEdit => L.T("Starting to edit the library…"),
                OperationKinds.LibraryDone => L.T("Finishing the library edit…"),
                OperationKinds.Display => L.T("Changing resolution…"),
                _ => L.T("In progress…"),
            };
            SetState($"{label} {secs / 60}:{secs % 60:00}", AmberC);
            StateDetail = "";
        }
        else
        {
            switch (s.State)
            {
                case VmStates.Running: SetState(L.T("On"), GreenC); break;
                case VmStates.Off: SetState(L.T("Off"), GrayC); break;
                case VmStates.Unknown: SetState(L.T("unknown"), AmberC); break;
                default: SetState(s.State, AmberC); break;
            }
            StateDetail = s.StateDetail ?? "";
        }
        bool on = s.State == VmStates.Running && s.Error is null;
        bool isHcs = s.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase);
        bool isSession = s.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);
        AccentOpacity = on ? 1 : 0.22;
        GlowOpacity = on ? 1 : 0;
        GlowColor = isSession ? GreenC : BlendC;
        AccentBrush = isSession ? SessionAccent : VmAccent;
        AvatarBrush = isSession ? SessionAvatar : VmAvatar;
        CardBorder = on ? (isSession ? CardOnSession : CardOn) : (isSession ? B(GreenC, 0x26) : Line);
        SubtitleBrush = isSession ? B(GreenC, 0xDD) : B(VioletC, 0xEE);

        var kind = isHcs ? L.T("Light VM") : isSession ? L.T("Windows user") : s.Backend;
        SubtitleText = isSession
            ? (s.WindowsUser is { Length: > 0 } wu ? L.T("{0}  ·  {1}", kind, wu) : kind)
            : (s.MemoryGB is int g ? L.T("{0}  ·  {1} GB RAM", kind, g) : kind);

        // Network / Session info
        AddressText = isSession
            ? (s.SessionId is int sid && sid > 0 ? L.T("Session #{0}", sid) : (on ? L.T("Active") : L.T("Off")))
            : (s.Ip ?? L.T("not available"));
        if (s.Port is int mp && _hosts.Count > 0)
        {
            MoonlightAddress = $"{_hosts[0]}:{mp}";
            MoonlightPrimary = MoonlightAddress;
            MoonlightOthers = _hosts.Count > 1 ? L.T("also ") + string.Join("   ", _hosts.Skip(1).Select(h => $"{h}:{mp}")) : "";
        }
        else { MoonlightAddress = null; MoonlightPrimary = L.T("not available"); MoonlightOthers = ""; }
        PortsText = s.TcpPorts.Length > 0
            ? $"TCP {string.Join(" · ", s.TcpPorts)}    UDP {string.Join(" · ", s.UdpPorts)}"
            : L.T("Ports: not available");

        // RAM
        string max = s.MemoryGB is int gb ? L.T("{0} GB", gb) : L.T("not available");
        string used = s.RamUsedMB is long mb ? L.T("{0} GB", (mb / 1024.0).ToString("0.0", Ui)) : L.T("not available");
        RamText = isSession ? used : L.T("{0} of {1}", used, max);
        if (isSession)
        {
            var hostRamMB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0);
            RamFraction = s.RamUsedMB is long u && hostRamMB > 0 ? Math.Clamp(u / hostRamMB, 0, 1) : 0;
        }
        else
        {
            RamFraction = s.RamUsedMB is long u && s.MemoryGB is int m && m > 0 ? Math.Clamp(u / (m * 1024.0), 0, 1) : 0;
        }

        // CPU: the service gives the % of the whole PC; here it is also shown over its own virtual CPUs.
        if (s.CpuPercent is double cp)
        {
            var ofVm = s.Cpu is int vc && vc > 0 && _hostCpus > 0 ? Math.Clamp(cp * _hostCpus / vc, 0, 100) : (double?)null;
            CpuText = ofVm is double v ? L.T("{0} % of its {1} CPUs  ·  {2} % of the PC", v.ToString("0", Ui), s.Cpu, cp.ToString("0.0", Ui)) : L.T("{0} % of the PC", cp.ToString("0.0", Ui));
            CpuFraction = (ofVm ?? cp) / 100;
        }
        else { CpuText = s.Cpu is int c0 ? L.T("not available  ·  {0} CPUs", c0) : L.T("not available"); CpuFraction = 0; }

        // GPU
        if (s.GpuPercent is double gp)
        {
            GpuText = $"{gp.ToString("0", Ui)} %" + (s.GpuMemMB is long gm ? L.T("  ·  {0} GB VRAM", (gm / 1024.0).ToString("0.0", Ui)) : "");
            GpuFraction = gp / 100;
        }
        else { GpuText = L.T("not available"); GpuFraction = 0; }

        // Disk: for HCS VMs show C: reading and host VHD size; for Session users show host-shared disk note.
        if (isSession)
        {
            DiskText = L.T("Shared with this PC");
            DiskFraction = 0;
            DiskDetail = L.T("Windows user sessions use this PC’s drives directly (no separate virtual disk).");
        }
        else
        {
            if (s.DiskSizeGB is double ds && ds > 0)
            {
                if (s.DiskFreeGB is double df)
                {
                    var usedGb = Math.Max(0, ds - df);
                    DiskText = L.T("{0} GB used of {1} GB  ·  {2} GB free", usedGb.ToString("0", Ui), ds.ToString("0", Ui), df.ToString("0", Ui));
                    DiskFraction = Math.Clamp(usedGb / ds, 0, 1);
                }
                else { DiskText = L.T("{0} GB  ·  free: unknown", ds.ToString("0", Ui)); DiskFraction = 0; }
            }
            else { DiskText = L.T("unknown"); DiskFraction = 0; }
            var parts = new List<string>();
            if (s.DiskReadUtc is DateTime rd) parts.Add(L.T("read ") + Ago(rd));
            else parts.Add(L.T("read while the user is on"));
            parts.Add(s.DiskFileGB is double fg
                ? (s.Drive is { } dr ? L.T("takes {0} GB on {1}", fg.ToString("0.0", Ui), dr) : L.T("takes {0} GB on the PC", fg.ToString("0.0", Ui)))
                : L.T("on the PC: not available"));
            DiskDetail = string.Join("  ·  ", parts);
        }

        // Sunshine
        (SunshineText, SunshineBrush) = s.Sunshine switch
        {
            SunshineStates.Listening => (L.T("Responding"), B(GreenC, 255)),
            SunshineStates.NotResponding => (L.T("Not responding"), B(AmberC, 255)),
            SunshineStates.NotApplicable => ("—", Muted),
            _ => (L.T("unknown"), Muted),
        };

        // Result of the last action (or error when requesting it)
        if (_localError is not null) { SetResult("✖  " + _localError, RedC); LogPath = null; }
        else if (s.Operation is { } running) { SetResult(L.T("In progress…"), AmberC); LogPath = running.LogPath; }
        else if (s.LastResult is { } r)
        {
            var when = r.FinishedUtc.ToLocalTime().ToString("dd/MM HH:mm", Ui);
            SetResult($"{(r.Ok ? "✔" : "✖")}  {r.Message}  ·  {when}", r.Ok ? GreenC : RedC);
            LogPath = r.LogPath;
        }
        else { ResultText = ""; LogPath = null; }

        bool idle = s.Operation is null && !_sending && s.Error is null && !s.Placeholder;
        CanStart = idle && s.State != VmStates.Running;
        CanStop = idle && s.State != VmStates.Off;
        CanRestart = idle && s.State == VmStates.Running;
        // Pairing doesn't wait for the start to finish: as soon as Sunshine answers it accepts the PIN.
        bool baseOk = !_sending && s.Error is null && !s.Placeholder;
        bool pairAlongside = s.Operation is { } op0 && op0.Kind is OperationKinds.Start or OperationKinds.Restart or OperationKinds.Create or OperationKinds.Optimize;
        CanPair = baseOk && (s.Operation is null || pairAlongside) && s.State == VmStates.Running && s.Sunshine == SunshineStates.Listening;
        // Force shutdown: with the VM running, also halfway through starting, shutting down, restarting or freeing RAM.
        bool interruptible = s.Operation is null || s.Operation.Kind is OperationKinds.Start or OperationKinds.Stop or OperationKinds.Restart or OperationKinds.Optimize or OperationKinds.Pair;
        CanForceStop = baseOk && interruptible && s.State != VmStates.Off && s.Operation?.Kind != OperationKinds.Kill;
        // Delete also works for a broken one (no readable instance.json), but not while it has an action in progress.
        CanDelete = s.Operation is null && !_sending && !s.Placeholder;
        CanResize = idle && isHcs && s.State is VmStates.Running or VmStates.Off;
        CanChangePort = idle && (isHcs || isSession) && s.State is VmStates.Running or VmStates.Off;
        CanEditResources = CanResize;
        CanOptimize = idle && isHcs && s.State == VmStates.Running;
        CanRescue = s.Error is null && !s.Placeholder && s.Ip is not null && s.State == VmStates.Running
                    && isHcs
                    && s.Operation?.Kind is not (OperationKinds.Delete or OperationKinds.Kill or OperationKinds.Stop);
        CanToggleAutoStart = !_sending && s.Error is null && !s.Placeholder && (isHcs || isSession);
        CanOpenWeb = _webOn && s.Ip is not null && s.Port is not null && !s.Placeholder;
        // Update: same as the changes that shut it down and start it again.
        CanUpdate = CanResize && isHcs;
        var outdated = s.Placeholder || !isHcs ? [] : s.Outdated;
        bool guest = outdated.Contains(OutdatedParts.Guest), gpu = outdated.Contains(OutdatedParts.Gpu);
        UpdateText = (guest, gpu) switch
        {
            (true, true) => L.T("There is a new LumenBox version for this user and the PC has a different GPU driver."),
            (true, false) => L.T("There is a new LumenBox version for this user."),
            (false, true) => L.T("The PC has a different GPU driver: update it so games use the same one."),
            _ => "",
        };
        WebHostText = _webOn && s.Ip is not null && s.Port is int wp ? L.T("MoonlightWeb: add it as host {0}:{1}", s.Ip, wp) : "";
        RecomputeExtras(s);
        RecomputeThumb();
        Raise();
    }


    // ── Who plays, idle shutdown, and what else it has (library, template, limits...) ──

    /// <summary>"Playing · 1920x1080 · 60 fps · Desktop · since 21:04", or idle info; empty if off.</summary>
    public string PlayingText { get; private set; } = "";
    public Visibility PlayingVisibility => PlayingText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool IsPlaying => _s?.Stream is not null;
    public Brush PlayingBrush => IsPlaying ? B(CyanC, 255) : Muted;
    public Visibility KickVisibility => IsPlaying ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Disconnect whoever plays (restarts its Sunshine).</summary>
    public bool CanKick { get; private set; }
    /// <summary>Compact Session display badge (e.g. "2560×1440 · 125% · RTX 4070").</summary>
    public string SessionDisplayBadge { get; private set; } = "";
    public Visibility SessionDisplayVisibility => SessionDisplayBadge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ExtrasText { get; private set; } = "";
    public Visibility ExtrasVisibility => ExtrasText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The "More" menu (snapshots, copies, backups, limits, library, usage, on demand).</summary>
    public bool CanMore { get; private set; }
    /// <summary>Changes that need no action in progress (snapshots, backups, limits...).</summary>
    public bool CanChange { get; private set; }

    private void RecomputeExtras(InstanceStatus s)
    {
        bool hcs = s.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase);
        bool session = s.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);
        CanMore = s.Error is null && !s.Placeholder && (hcs || session) && !_sending;
        CanChange = s.Error is null && !s.Placeholder && (hcs || session) && !_sending && s.Operation is null && s.State is VmStates.Running or VmStates.Off;
        CanKick = s.Stream is not null && s.Operation is null && !_sending && (hcs || session);

        if (s.State != VmStates.Running || s.Error is not null) PlayingText = "";
        else if (s.Stream is { } st)
        {
            var bits = new List<string> { L.T("Playing") };
            if (!string.IsNullOrEmpty(st.Resolution)) bits.Add(st.Resolution!);
            if (st.Fps is int fps) bits.Add($"{fps} fps");
            if (!string.IsNullOrEmpty(st.App)) bits.Add(st.App!);
            if (st.SinceUtc is DateTime since) bits.Add(L.T("since {0}", since.ToLocalTime().ToString("HH:mm", Ui)));
            PlayingText = string.Join("  ·  ", bits);
        }
        else if (s.IdleStopUtc is DateTime stop)
            PlayingText = L.T("Nobody is playing  ·  shuts down at {0} if it stays like this", stop.ToLocalTime().ToString("HH:mm", Ui));
        else PlayingText = s.Sunshine == SunshineStates.Listening ? L.T("Nobody is playing") : "";

        var extras = new List<string>();
        if (s.GameMode) extras.Add(L.T("Game mode"));
        if (s.Library) extras.Add(L.T("Game library"));
        if (s.Template is { Length: > 0 } t) extras.Add(L.T("Template: {0}", t));
        if (s.CpuLimit < 100) extras.Add(L.T("CPU max. {0} %", s.CpuLimit));
        if (s.CpuPriority == "Low") extras.Add(L.T("Low priority"));
        else if (s.CpuPriority == "High") extras.Add(L.T("High priority"));
        if (s.OnDemand) extras.Add(L.T("Starts on demand"));
        if (s.IdleMinutes > 0) extras.Add(L.T("Shuts down after {0} min idle", s.IdleMinutes));
        if (s.SnapshotCount > 0) extras.Add(s.SnapshotCount == 1 ? L.T("1 snapshot") : L.T("{0} snapshots", s.SnapshotCount));
        ExtrasText = string.Join("  ·  ", extras);

        if (session)
        {
            var disp = new List<string>
            {
                s.SessionWidth is int sw && s.SessionHeight is int sh ? $"{sw}×{sh}" : L.T("Auto display"),
            };
            if (s.SessionScale is int sc) disp.Add($"{sc}%");
            if (s.RenderAdapter is { Length: > 0 } ra) disp.Add(ShortAdapter(ra));
            if (s.DisplayEngine is { Length: > 0 } de) disp.Add(de);
            SessionDisplayBadge = string.Join(" · ", disp);
        }
        else
        {
            SessionDisplayBadge = "";
        }
    }

    private static string ShortAdapter(string name)
    {
        var s = name.Trim();
        foreach (var prefix in new[] { "NVIDIA GeForce ", "AMD Radeon ", "Intel(R) ", "Intel " })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return s[prefix.Length..].Trim();
        }
        return s;
    }

    // ── Thumbnail of its screen (LumenShot inside the guest) ──

    public ImageSource? Thumb { get; private set; }
    public double ThumbOpacity { get; private set; } = 1;
    /// <summary>Large text in the center when there is no image.</summary>
    public string ThumbCenterText { get; private set; } = "";
    public Visibility ThumbCenterVisibility => ThumbCenterText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Small label at the bottom: phase or how long it has been running.</summary>
    public string ThumbBadge { get; private set; } = "";
    public Visibility ThumbBadgeVisibility => ThumbBadge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Brush ThumbBadgeBrush { get; private set; } = Muted;

    private DateTime? _thumbUtc;
    private long? _uptime;
    private DateTime? _rebootSeenUtc;
    private int _thumbFails;
    /// <summary>The last image is of the Windows screen (lock, sign-in, UAC or updates), not of the desktop.</summary>
    private bool _secureDesktop;

    /// <summary>Result of asking for the thumbnail: image and seconds its Windows has been running, or null if it didn't answer.</summary>
    public void SetThumb(ImageSource? img, long? uptimeSec, string? desktop = null)
    {
        if (img is not null)
        {
            if (_uptime is long prev && uptimeSec is long now && now + 30 < prev) _rebootSeenUtc = DateTime.UtcNow;
            Thumb = img; _thumbUtc = DateTime.UtcNow; _uptime = uptimeSec; _thumbFails = 0;
            _secureDesktop = string.Equals(desktop, "Winlogon", StringComparison.OrdinalIgnoreCase);
        }
        else _thumbFails++;
        RecomputeThumb();
        Raise();
    }

    private void RecomputeThumb()
    {
        var s = _s;
        if (s is null) return;
        bool running = s.State == VmStates.Running && s.Error is null;
        if (!running)
        {
            Thumb = null; _thumbUtc = null; _uptime = null; _rebootSeenUtc = null; _secureDesktop = false;
            ThumbOpacity = 1;
            ThumbCenterText = s.Placeholder ? "" : s.Operation?.Kind is OperationKinds.Start or OperationKinds.Restart or OperationKinds.Create ? L.T("Starting…") : L.T("Off");
            ThumbBadge = ""; return;
        }
        if (s.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase))
        {
            Thumb = null;
            ThumbOpacity = 1;
            if (s.Operation?.Kind is OperationKinds.Stop or OperationKinds.Kill)
            {
                ThumbCenterText = L.T("Shutting down…");
                ThumbBadge = "";
            }
            else if (s.Sunshine == SunshineStates.Listening)
            {
                ThumbCenterText = s.SessionId is int sid && sid > 0
                    ? L.T("Windows session #{0} active\nReady to connect in Moonlight", sid)
                    : L.T("Windows session active\nReady to connect in Moonlight");
                ThumbBadge = s.WindowsUser is { Length: > 0 } wu ? L.T("Session · {0}", wu) : L.T("Windows session");
                ThumbBadgeBrush = B(GreenC, 255);
            }
            else
            {
                ThumbCenterText = L.T("Starting Windows session and Sunshine…");
                ThumbBadge = s.SessionId is int sid && sid > 0 ? L.T("Session #{0}", sid) : "";
                ThumbBadgeBrush = B(AmberC, 255);
            }
            return;
        }
        bool fresh = _thumbUtc is DateTime t && (DateTime.UtcNow - t).TotalSeconds < 12 && _thumbFails < 2;
        ThumbOpacity = fresh ? 1 : 0.35;
        string phase = s.Sunshine == SunshineStates.Listening
            ? L.T("Windows running, no picture (locked screen, or LumenShot missing: update its system)")
            : s.Operation?.Kind is OperationKinds.Stop or OperationKinds.Kill ? L.T("Shutting down…")
            : L.T("Windows loading, updating or restarting");
        if (fresh)
        {
            ThumbCenterText = "";
            if (_rebootSeenUtc is DateTime rb && (DateTime.UtcNow - rb).TotalMinutes < 3) { ThumbBadge = L.T("Just restarted"); ThumbBadgeBrush = B(AmberC, 255); }
            else if (_secureDesktop) { ThumbBadge = L.T("Live  ·  Windows screen (lock, sign-in or updates)"); ThumbBadgeBrush = B(AmberC, 255); }
            else if (_uptime is long up) { ThumbBadge = L.T("Live  ·  Windows on for {0}", Dur(up)); ThumbBadgeBrush = B(GreenC, 255); }
            else { ThumbBadge = L.T("Live"); ThumbBadgeBrush = B(GreenC, 255); }
        }
        else
        {
            ThumbCenterText = Thumb is null ? phase : "";
            ThumbBadge = Thumb is null ? "" : L.T("No response for {0}  ·  {1}", Dur((long)(DateTime.UtcNow - _thumbUtc!.Value).TotalSeconds), phase);
            ThumbBadgeBrush = B(AmberC, 255);
        }
    }

    private static string Dur(long secs) => secs < 60 ? $"{secs} s" : secs < 3600 ? $"{secs / 60} min" : $"{secs / 3600} h {secs % 3600 / 60} min";

    /// <summary>Whether its thumbnail should be requested (running HCS VM with an IP).</summary>
    public bool WantsThumb => _s is { State: VmStates.Running, Ip: not null, Error: null, Placeholder: false } && _s.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase);
    public string? Ip => _s?.Ip;

    private void SetResult(string text, Color c)
    {
        ResultText = text;
        ResultBrush = B(c, 255);
        ResultBg = B(c, 0x14);
        ResultBorder = B(c, 0x40);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? _ = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}
