using System.Text.Json;
using System.Text.Json.Serialization;

namespace LumenBox.Core;

/// <summary>
/// Protocol between the app and the service: one JSON request per connection, on one line, and one JSON response on one line.
/// </summary>
public static class Protocol
{
    public const string PipeName = "LumenBox";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public static class Commands
{
    public const string Ping = "ping";
    public const string List = "list";
    public const string Start = "start";
    public const string Stop = "stop";
    /// <summary>Clean shutdown and start, waiting until it is ready again.</summary>
    public const string Restart = "restart";
    /// <summary>Grows the disk (C:) to DiskGB. If it is running, it shuts it down cleanly, grows it and starts it again.</summary>
    public const string Resize = "resize";
    /// <summary>Pairs a Moonlight with the PIN. Waits for the result (up to ~1 min) instead of returning it later.</summary>
    public const string Pair = "pair";
    /// <summary>Creates a new user (Name, MemoryGB, Cpu) and starts it for the first time.</summary>
    public const string Create = "create";
    /// <summary>Deletes a user: its VM, its disk, its network and its firewall rules.</summary>
    public const string Delete = "delete";
    /// <summary>Changes the Moonlight base port (Port). If it is running, it shuts it down cleanly, changes it and starts it again.</summary>
    public const string SetPort = "port";
    /// <summary>Returns to the PC the RAM the user no longer uses (Optimize-LumenBoxMemory). Without shutting it down.</summary>
    public const string Optimize = "optimize";
    /// <summary>Cuts the user off now (like unplugging it) and cancels whatever action it has in progress.</summary>
    public const string Kill = "kill";
    /// <summary>Changes the maximum RAM and the CPUs (MemoryGB, Cpu). If it is running, it shuts it down cleanly and starts it again.</summary>
    public const string SetResources = "resources";
    /// <summary>Marks or unmarks a user to start by itself when the PC turns on (Name, Enabled).</summary>
    public const string SetAutoStart = "autostart";
    /// <summary>
    /// Tests without shutting down the PC: Mode "preshutdown" (shuts down as when the PC shuts down) or "boot" (starts the marked ones as when the PC turns on),
    /// only for the users in Names. Answers right away; the result goes to the service log.
    /// </summary>
    public const string Simulate = "simulate";
    /// <summary>
    /// Rescue mode through WinRM (Name, Action: SyncKey, Sunshine, Logoff, Reboot, Processes or Kill with ProcessId).
    /// Waits for the result. Processes returns a JSON with the list in Message.
    /// </summary>
    public const string Rescue = "rescue";
    /// <summary>Rescue mode key of the user (Name), to talk to its LumenShot. It goes in Message.</summary>
    public const string RescueKey = "rescue-key";
    /// <summary>
    /// Prepares the PC the first time (IsoPath, InputLocale): checks the requirements, creates the VM network
    /// and the Windows base image. Answers right away; the progress shows in ListResult.Setup.
    /// </summary>
    public const string Prepare = "prepare";
    /// <summary>
    /// Brings a user (Name) up to date: its LumenBox files (setup.ps1, LumenShot) and the GPU driver, matching the PC's.
    /// If it is running, it shuts it down cleanly, updates it and starts it again.
    /// </summary>
    public const string Update = "update";
    /// <summary>
    /// Playing from outside: installs Cloudflare WARP inside the user (Name, running) and joins it to the Zero Trust organization.
    /// Answers right away; the result shows on the card.
    /// </summary>
    public const string Remote = "remote";
    /// <summary>Removes Cloudflare WARP from inside the user (Name, running) and deletes its invitations.</summary>
    public const string RemoteOff = "remote-off";
    /// <summary>
    /// Creates an invitation for a friend (Name, Friend). Message holds a JSON <see cref="InvitePayload"/> with what the .exe carries.
    /// A new invitation replaces the one not yet used on that user.
    /// </summary>
    public const string Invite = "invite";
    /// <summary>Removes a friend's access (Name, InviteId): deletes the invitation and unpairs it from Sunshine.</summary>
    public const string InviteRevoke = "invite-revoke";
    /// <summary>Saves the Cloudflare Zero Trust organization and its service token (WarpOrganization, WarpClientId, WarpClientSecret).</summary>
    public const string WarpConfig = "warp-config";
    /// <summary>
    /// Changes a user's visible name (Name, DisplayName; empty = back to the internal name). The internal name
    /// (folder, VM, network, firewall) doesn't change.
    /// </summary>
    public const string Rename = "rename";

    // ── Disks: snapshots, templates, clones and backups ──
    /// <summary>Saves the current state of a user's disk (Name, Label). If it is running, it shuts it down cleanly and starts it again.</summary>
    public const string Snapshot = "snapshot";
    /// <summary>Goes back to a snapshot (Name, SnapshotId, SaveCurrent: take one of the current state first).</summary>
    public const string SnapshotRestore = "snapshot-restore";
    /// <summary>Deletes a snapshot (Name, SnapshotId), merging it into the next one.</summary>
    public const string SnapshotDelete = "snapshot-delete";
    /// <summary>A user's snapshots (Name). Message holds a JSON list of <see cref="SnapshotInfo"/>.</summary>
    public const string Snapshots = "snapshots";
    /// <summary>Saves a user's disk as a template (Name, Template = its id, Label).</summary>
    public const string Template = "template";
    /// <summary>Deletes a template (Template). Refused while a user comes from it.</summary>
    public const string TemplateDelete = "template-delete";
    /// <summary>All the templates. Message holds a JSON list of <see cref="TemplateInfo"/>.</summary>
    public const string Templates = "templates";
    /// <summary>Backs a user up into a folder (Name, BackupPath, Portable + BackupPassword).</summary>
    public const string Backup = "backup";
    /// <summary>What a backup folder holds (BackupPath). Message holds a JSON <see cref="BackupInfo"/>.</summary>
    public const string BackupInfo = "backup-info";

    /// <summary>Moves a user's folder (Name) to another drive (Drive, a letter). If it is on, it is shut down and started again.</summary>
    public const string Move = "move";

    // ── Limits, game library and starting on demand ──
    /// <summary>CPU limit (CpuLimit, 10-100 %) and priority (CpuPriority: Low, Normal, High) of a user (Name).</summary>
    public const string Limits = "limits";
    /// <summary>Gives a user (Name) the shared game library or takes it away (Enabled).</summary>
    public const string Library = "library";
    /// <summary>Creates the shared game library (SizeGB).</summary>
    public const string LibraryCreate = "library-create";
    /// <summary>Deletes the shared game library.</summary>
    public const string LibraryDelete = "library-delete";
    /// <summary>Starts a user (Name, off) with the library writable, to install or update games.</summary>
    public const string LibraryEdit = "library-edit";
    /// <summary>Finishes editing the library (Name = the editing user): shuts it down and the new library goes to everyone.</summary>
    public const string LibraryDone = "library-done";
    /// <summary>
    /// Starting on demand (Name, Enabled: Moonlight's Wake-on-LAN starts it) and shutting down when idle
    /// (IdleMinutes: 0 = never; it shuts down after that long on with nobody playing).
    /// </summary>
    public const string OnDemand = "on-demand";
    /// <summary>Usage of the last hours (Name). Message holds a JSON list of <see cref="HistoryPoint"/>.</summary>
    public const string History = "history";
    /// <summary>Web panel: Enabled, WebPort, WebPassword (empty = keep the current one).</summary>
    public const string WebPanel = "web-panel";
    /// <summary>Validates local Windows credentials (WindowsUser, WindowsPassword) for a Session user.</summary>
    public const string TestCredentials = "test-credentials";
    /// <summary>Lists detected physical and virtual (ViGEmBus) gamepads and their session isolation state.</summary>
    public const string Gamepads = "gamepads";
    /// <summary>Assigns a gamepad (GamepadId) to "console", a Session user name, or "" (automatic/shared).</summary>
    public const string AssignGamepad = "assign-gamepad";
    /// <summary>Sets a Session user's RDP desktop resolution (Width, Height).</summary>
    public const string SetDisplay = "display";
    /// <summary>Resizes a running Session user's RDP display live (Width, Height), called by Sunshine prep_cmd on Moonlight connect.</summary>
    public const string ResizeSession = "session-resize";
    /// <summary>Lists paired Moonlight clients from a user's Sunshine instance.</summary>
    public const string Clients = "clients";
    /// <summary>Unpairs a Moonlight client by UUID (Name, ClientUuid).</summary>
    public const string UnpairClient = "unpair-client";
    /// <summary>Sunshine web UI address and account of a user (Name). The reply's Message is a <see cref="SunshineWebInfo"/>.</summary>
    public const string SunshineWeb = "sunshine-web";
    /// <summary>Runs host diagnostics (TermService, TermWrap, LumenRds, ViGEmBus, GPU NVENC, storage).</summary>
    public const string HealthCheck = "health-check";
    /// <summary>Repairs a host health item (Target: "termservice", "termwrap", "lumenrds", or "all").</summary>
    public const string HealthFix = "health-fix";
    /// <summary>Lists Sunshine apps for a Session user (Name).</summary>
    public const string SessionApps = "session-apps";
    /// <summary>Saves Sunshine apps for a Session user (Name, Apps).</summary>
    public const string SaveSessionApps = "save-session-apps";
}

/// <summary>A snapshot of a user's disk.</summary>
public sealed class SnapshotInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>What it takes on the PC's disk.</summary>
    public double? SizeGB { get; set; }
    /// <summary>The user's current disk comes from this one (the last one it took or went back to).</summary>
    public bool Current { get; set; }
}

/// <summary>A template to create users from.</summary>
public sealed class TemplateInfo
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>User it was made from.</summary>
    public string? Source { get; set; }
    public DateTime CreatedUtc { get; set; }
    public int? MemoryGB { get; set; }
    public int? Cpu { get; set; }
    public int? DiskGB { get; set; }
    public double? SizeGB { get; set; }
    /// <summary>Users created from it.</summary>
    public List<string> Users { get; set; } = new();
}

/// <summary>What a backup folder holds (backup.json).</summary>
public sealed class BackupInfo
{
    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>It carries the whole Windows (it can go to another PC) and needs its password.</summary>
    public bool Portable { get; set; }
    public string? Machine { get; set; }
    public int? MemoryGB { get; set; }
    public int? Cpu { get; set; }
    public double? SizeGB { get; set; }
}

/// <summary>The shared game library.</summary>
public sealed class LibraryInfo
{
    public int SizeGB { get; set; }
    /// <summary>What it takes on the PC's disk.</summary>
    public double? FileGB { get; set; }
    public int Version { get; set; }
    /// <summary>User that is installing games on it (null = nobody).</summary>
    public string? EditingBy { get; set; }
    public List<string> Users { get; set; } = new();
}

/// <summary>A point of the usage history (one every 10 s).</summary>
public sealed class HistoryPoint
{
    public DateTime T { get; set; }
    public double? Cpu { get; set; }
    public double? Gpu { get; set; }
    public long? RamMB { get; set; }
    public bool Playing { get; set; }
}

/// <summary>Someone is playing on the user through Sunshine.</summary>
public sealed class StreamStatus
{
    public DateTime? SinceUtc { get; set; }
    public string? App { get; set; }
    public string? Resolution { get; set; }
    public int? Fps { get; set; }
}

/// <summary>Host readiness for concurrent Windows user sessions (Backend = "Session").</summary>
public sealed class SessionCapabilities
{
    public bool TermServiceRunning { get; set; }
    public bool ConcurrentRdpReady { get; set; }
    public bool SunshineMsiReady { get; set; }
}

/// <summary>Detected physical or virtual (ViGEmBus) controller and its Windows session isolation state.</summary>
public sealed class GamepadInfo
{
    public string InstanceId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsVirtual { get; set; }
    public uint? SessionId { get; set; }
    /// <summary>"" = automatic, "console" = host console, or an instance name.</summary>
    public string AssignedTo { get; set; } = "";
}

/// <summary>A Moonlight client paired with a user's Sunshine.</summary>
public sealed class PairedClientInfo
{
    public string Uuid { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>Reply of <see cref="Commands.SunshineWeb"/>: where a user's Sunshine web UI is and its account.</summary>
public sealed class SunshineWebInfo
{
    /// <summary>https address of the web UI as seen from this PC (null if the user has no address yet).</summary>
    public string? Url { get; set; }
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
}

/// <summary>Host diagnostic item returned by <see cref="Commands.HealthCheck"/>.</summary>
public sealed class HealthItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"ok", "warn", or "error".</summary>
    public string Status { get; set; } = "ok";
    public string Detail { get; set; } = "";
    public bool Fixable { get; set; }
    public string? FixLabel { get; set; }
}

/// <summary>A Sunshine application entry from apps.json.</summary>
public sealed class SunshineAppEntry
{
    public string Name { get; set; } = "";
    public string? Cmd { get; set; }
    public string? WorkingDir { get; set; }
    public string? ImagePath { get; set; }
    public bool Elevated { get; set; }
}

/// <summary>The web panel (manage the users from the phone).</summary>
public sealed class WebPanelInfo
{
    public bool Enabled { get; set; }
    public int Port { get; set; }
    public bool HasPassword { get; set; }
    /// <summary>Addresses it can be opened at on the home network.</summary>
    public List<string> Urls { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>What the invitation carries (besides the names of the friend and of who invites, which the app adds).</summary>
public sealed class InvitePayload
{
    public string Organization { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>WARP IP of the user (100.96.x).</summary>
    public string Host { get; set; } = "";
    /// <summary>Moonlight base port (Sunshine HTTP).</summary>
    public int Port { get; set; }
    public string Machine { get; set; } = "";
    public string Friend { get; set; } = "";
    public string Pin { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }
    /// <summary>Sunshine app the shortcut opens.</summary>
    public string App { get; set; } = "Desktop";
    /// <summary>With the WARP broker: its URL and this PC's group (the friend's .exe joins the group).</summary>
    public string? Broker { get; set; }
    public string? GroupId { get; set; }
    public string? GroupSecret { get; set; }
    /// <summary>Tag the friend joins the group with ("inv:&lt;id&gt;"): so they can be removed even if their IP changes.</summary>
    public string? Tag { get; set; }
}

/// <summary>An invitation of a user (without the PIN).</summary>
public sealed class InviteInfo
{
    public string Id { get; set; } = "";
    public string Friend { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    /// <summary>When its Moonlight paired (null = not yet).</summary>
    public DateTime? PairedUtc { get; set; }
    /// <summary>Access was removed, but it still has to be unpaired in Sunshine (done when it starts).</summary>
    public bool Revoking { get; set; }
}

public static class RescueActions
{
    public const string SyncKey = "SyncKey";
    public const string Sunshine = "Sunshine";
    public const string Logoff = "Logoff";
    public const string Reboot = "Reboot";
    public const string Processes = "Processes";
    public const string Kill = "Kill";
    public static readonly string[] All = [SyncKey, Sunshine, Logoff, Reboot, Processes, Kill];
}

/// <summary>A guest process (Processes action of rescue mode).</summary>
public sealed class GuestProcess
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>% of all its CPUs, measured over 1 s.</summary>
    public double Cpu { get; set; }
    public long MemMB { get; set; }
    public int? Session { get; set; }
}

public static class Backends
{
    public const string Hcs = "Hcs";
    public const string HyperV = "HyperV";
    public const string Session = "Session";
}

public sealed class PipeRequest
{
    /// <summary>Only for create: "Hcs" (light VM, default) or "Session" (concurrent Windows user session).</summary>
    public string? Backend { get; set; }
    /// <summary>Only for create (Session backend): existing local Windows user name, or null to create one automatically.</summary>
    public string? WindowsUser { get; set; }
    /// <summary>Only for create (Session backend): password for an existing local Windows user (never logged).</summary>
    public string? WindowsPassword { get; set; }
    /// <summary>Only for create.</summary>
    public int? MemoryGB { get; set; }
    /// <summary>Only for create.</summary>
    public int? Cpu { get; set; }
    /// <summary>create (size of C:; null = the Zygote's) and resize (new size of C:).</summary>
    public int? DiskGB { get; set; }
    /// <summary>Only for port: new base port.</summary>
    public int? Port { get; set; }
    public string Cmd { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Only for pair: 4-digit PIN Moonlight shows.</summary>
    public string? Pin { get; set; }
    /// <summary>Only for pair: name Sunshine saves the device under.</summary>
    public string? ClientName { get; set; }
    /// <summary>Only for autostart.</summary>
    public bool? Enabled { get; set; }
    /// <summary>Only for simulate: "preshutdown" or "boot".</summary>
    public string? Mode { get; set; }
    /// <summary>Only for simulate: which users it affects.</summary>
    public List<string>? Names { get; set; }
    /// <summary>Only for rescue.</summary>
    public string? Action { get; set; }
    /// <summary>Only for rescue with Action Kill.</summary>
    public int? ProcessId { get; set; }
    /// <summary>Only for prepare: path of the Windows 11 ISO.</summary>
    public string? IsoPath { get; set; }
    /// <summary>Only for prepare: keyboard of the app's user (e.g. "0409:00000409").</summary>
    public string? InputLocale { get; set; }
    /// <summary>Only for invite: the friend's name.</summary>
    public string? Friend { get; set; }
    /// <summary>Only for invite-revoke.</summary>
    public string? InviteId { get; set; }
    /// <summary>Only for warp-config.</summary>
    public string? WarpOrganization { get; set; }
    public string? WarpClientId { get; set; }
    public string? WarpClientSecret { get; set; }
    /// <summary>Only for rename.</summary>
    public string? DisplayName { get; set; }
    /// <summary>snapshot and template: name to show.</summary>
    public string? Label { get; set; }
    /// <summary>snapshot-restore and snapshot-delete.</summary>
    public string? SnapshotId { get; set; }
    /// <summary>snapshot-restore: take a snapshot of the current state first.</summary>
    public bool? SaveCurrent { get; set; }
    /// <summary>create (from a template), template and template-delete.</summary>
    public string? Template { get; set; }
    /// <summary>create: as a copy of this user.</summary>
    public string? CloneFrom { get; set; }
    /// <summary>create (restore a backup), backup (folder to save it in) and backup-info.</summary>
    public string? BackupPath { get; set; }
    /// <summary>backup (portable) and create from a portable backup.</summary>
    public string? BackupPassword { get; set; }
    /// <summary>backup: the whole Windows, to take it to another PC.</summary>
    public bool? Portable { get; set; }
    /// <summary>library-create.</summary>
    public int? SizeGB { get; set; }
    /// <summary>limits: % of CPU (10-100).</summary>
    public int? CpuLimit { get; set; }
    /// <summary>limits: Low, Normal or High.</summary>
    public string? CpuPriority { get; set; }
    /// <summary>on-demand: minutes with nobody playing before shutting down (0 = never).</summary>
    public int? IdleMinutes { get; set; }
    /// <summary>create and move: drive letter for the user's folder (null = the data folder's).</summary>
    public string? Drive { get; set; }
    /// <summary>web-panel.</summary>
    public int? WebPort { get; set; }
    public string? WebPassword { get; set; }
    /// <summary>assign-gamepad: PnP device instance ID and target ("", "console", or instance name).</summary>
    public string? GamepadId { get; set; }
    public string? GamepadTarget { get; set; }
    /// <summary>display: Session desktop resolution (0 = Automatic / match Moonlight) and DPI scale (0 = Automatic, or 100..200).</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? Scale { get; set; }
    /// <summary>create / display (Session backend): preferred DXGI GPU render adapter (empty = Automatic).</summary>
    public string? RenderAdapter { get; set; }
    /// <summary>unpair-client: Sunshine client UUID.</summary>
    public string? ClientUuid { get; set; }
    /// <summary>health-fix: target component id ("termservice", "termwrap", "lumenrds", "all").</summary>
    public string? Target { get; set; }
    /// <summary>save-session-apps: updated Sunshine app list.</summary>
    public List<SunshineAppEntry>? Apps { get; set; }

    public PipeRequest() { }
    public PipeRequest(string cmd, string? name = null) { Cmd = cmd; Name = name; }
}

public sealed class PipeResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public ListResult? List { get; set; }

    public static PipeResponse Fail(string error) => new() { Ok = false, Error = error };
    public static PipeResponse Done(string? message = null) => new() { Ok = true, Message = message };
}

public sealed class ListResult
{
    public DateTime TimeUtc { get; set; }
    /// <summary>Host IPv4 addresses on the local network (the ones used in Moonlight).</summary>
    public List<string> HostAddresses { get; set; } = new();
    public List<InstanceStatus> Instances { get; set; } = new();

    /// <summary>Logical CPUs of the PC.</summary>
    public int HostCpuCount { get; set; }
    /// <summary>PC drive where the users' disks are (e.g. "D:").</summary>
    public string? StorageDrive { get; set; }
    public double? StorageFreeGB { get; set; }
    public double? StorageTotalGB { get; set; }
    /// <summary>Fixed NTFS or ReFS drives of the PC that can hold users (the data folder's first).</summary>
    public List<StorageDriveInfo> Drives { get; set; } = new();
    /// <summary>Size of the Zygote (the base shared by all users).</summary>
    public double? ZygoteFileGB { get; set; }

    /// <summary>The PC is already prepared: the base image (Zygote) the users come from exists.</summary>
    public bool BaseImageReady { get; set; }
    /// <summary>PC preparation in progress (null if there is none).</summary>
    public OperationInfo? Setup { get; set; }
    /// <summary>Result of the last PC preparation.</summary>
    public OperationResult? SetupLastResult { get; set; }
    /// <summary>Where LumenBox keeps the users (data folder).</summary>
    public string? StorageRoot { get; set; }
    /// <summary>The Cloudflare Zero Trust organization for playing from outside is configured (warp\warp.json).</summary>
    public bool WarpConfigured { get; set; }
    /// <summary>Playing from outside goes through the LumenBox broker (no Cloudflare account; "Remove access" also cuts the network).</summary>
    public bool WarpBroker { get; set; }
    /// <summary>The shared game library (null = there is none).</summary>
    public LibraryInfo? Library { get; set; }
    /// <summary>Templates there are.</summary>
    public int TemplateCount { get; set; }
    public WebPanelInfo? WebPanel { get; set; }
    /// <summary>Action in progress on the library (create or delete it).</summary>
    public OperationInfo? LibraryOperation { get; set; }
    public OperationResult? LibraryLastResult { get; set; }
    /// <summary>Enabled local Windows accounts on the PC (for creating a Session user linked to an existing account).</summary>
    public List<string> LocalUsers { get; set; } = new();
    /// <summary>Host readiness for concurrent Windows user sessions (TermService, TermWrap/multi-session, Sunshine MSI).</summary>
    public SessionCapabilities? SessionCapabilities { get; set; }
    /// <summary>Hardware DXGI GPU render adapters detected on the host PC (for Session Render Adapter selection).</summary>
    public List<string> RenderAdapters { get; set; } = new();
}

public static class VmStates
{
    public const string Running = "Running";
    public const string Off = "Off";
    /// <summary>Couldn't be determined (for example, HCS gave an unexpected error).</summary>
    public const string Unknown = "Unknown";
}

public static class SunshineStates
{
    public const string Listening = "listening";
    public const string NotResponding = "not-responding";
    /// <summary>Not applicable: the VM is off.</summary>
    public const string NotApplicable = "n/a";
    public const string Unknown = "unknown";
}

public sealed class InstanceStatus
{
    public string Name { get; set; } = "";
    /// <summary>Name the user gave it (null = the internal name is shown).</summary>
    public string? DisplayName { get; set; }
    public string Backend { get; set; } = "";
    /// <summary>Running, Off, Unknown or another HCS state as is.</summary>
    public string State { get; set; } = VmStates.Unknown;
    public string? StateDetail { get; set; }
    public string? Ip { get; set; }
    public int? Port { get; set; }
    public int[] TcpPorts { get; set; } = [];
    public int[] UdpPorts { get; set; } = [];
    public int? MemoryGB { get; set; }
    /// <summary>RAM it takes on the host (vmmem process). Null = not available.</summary>
    public long? RamUsedMB { get; set; }
    public string Sunshine { get; set; } = SunshineStates.Unknown;
    public OperationInfo? Operation { get; set; }
    public OperationResult? LastResult { get; set; }
    /// <summary>If its instance.json couldn't be read.</summary>
    public string? Error { get; set; }
    /// <summary>It doesn't exist yet (being created) or no longer exists (being deleted, or creation failed).</summary>
    public bool Placeholder { get; set; }

    /// <summary>Virtual CPUs it has.</summary>
    public int? Cpu { get; set; }
    /// <summary>CPU it uses, in % of the whole PC (all its logical CPUs). Null = not available (off or first sample).</summary>
    public double? CpuPercent { get; set; }
    /// <summary>GPU it uses, in % (busiest engine, like Task Manager). Null = not available.</summary>
    public double? GpuPercent { get; set; }
    /// <summary>Dedicated GPU memory it takes.</summary>
    public long? GpuMemMB { get; set; }

    /// <summary>Size of its C: in GB (from the last reading, or the one it was given). Null = unknown.</summary>
    public double? DiskSizeGB { get; set; }
    /// <summary>Free space on its C: in GB (last reading). Null = unknown.</summary>
    public double? DiskFreeGB { get; set; }
    /// <summary>When the free space of C: was read (it is read with the VM running, every few minutes).</summary>
    public DateTime? DiskReadUtc { get; set; }
    /// <summary>What its disk takes on the PC's disk (the disk.vhdx file, not counting the shared Zygote).</summary>
    public double? DiskFileGB { get; set; }
    /// <summary>Drive its folder is on (e.g. "E:"); null = unknown.</summary>
    public string? Drive { get; set; }

    /// <summary>Starts by itself when the PC turns on.</summary>
    public bool AutoStart { get; set; }

    /// <summary>
    /// What it has that is older than the PC (empty if up to date or unknown):
    /// "guest" = LumenBox files from an earlier version; "gpu" = GPU driver different from the PC's.
    /// </summary>
    public string[] Outdated { get; set; } = [];

    /// <summary>Cloudflare WARP IP inside the user (100.96.x); null = can't be reached from outside.</summary>
    public string? WarpIp { get; set; }
    /// <summary>Friend invitations.</summary>
    public List<InviteInfo> Invites { get; set; } = new();

    /// <summary>% of the CPU it can use (100 = no limit).</summary>
    public int CpuLimit { get; set; } = 100;
    /// <summary>Low, Normal or High.</summary>
    public string CpuPriority { get; set; } = "Normal";
    /// <summary>It has the shared game library (G:).</summary>
    public bool Library { get; set; }
    /// <summary>Template it was created from.</summary>
    public string? Template { get; set; }
    public int SnapshotCount { get; set; }
    /// <summary>Moonlight's Wake-on-LAN starts it.</summary>
    public bool OnDemand { get; set; }
    /// <summary>It shuts down after this many minutes with nobody playing (0 = never).</summary>
    public int IdleMinutes { get; set; }
    /// <summary>When it will shut down for being idle (null = it won't).</summary>
    public DateTime? IdleStopUtc { get; set; }
    /// <summary>Someone is playing (null = nobody, or unknown).</summary>
    public StreamStatus? Stream { get; set; }
    /// <summary>Game mode is on: Windows Update paused while playing, and more priority on the PC.</summary>
    public bool GameMode { get; set; }
    /// <summary>MAC of its network card (what Moonlight sends Wake-on-LAN to).</summary>
    public string? Mac { get; set; }
    /// <summary>For Session backend: local Windows account name.</summary>
    public string? WindowsUser { get; set; }
    /// <summary>For Session backend: active Windows Session ID when running.</summary>
    public int? SessionId { get; set; }
    /// <summary>For Session backend: configured initial desktop width/height (null = Automatic / match Moonlight).</summary>
    public int? SessionWidth { get; set; }
    public int? SessionHeight { get; set; }
    /// <summary>For Session backend: configured RDP display DPI scale % (null = Automatic: 100% 1080p, 125% 2K, 150% 4K).</summary>
    public int? SessionScale { get; set; }
    /// <summary>For Session backend: preferred DXGI GPU render adapter (null = Automatic).</summary>
    public string? RenderAdapter { get; set; }
    /// <summary>For Session backend: display/capture engine identifier (e.g. "LumenRds", "RDP").</summary>
    public string? DisplayEngine { get; set; }
}

public static class OutdatedParts
{
    public const string Guest = "guest";
    public const string Gpu = "gpu";
}

public static class OperationKinds
{
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Pair = "pair";
    public const string Create = "create";
    public const string Delete = "delete";
    public const string Restart = "restart";
    public const string Resize = "resize";
    public const string Port = "port";
    public const string Optimize = "optimize";
    public const string Kill = "kill";
    public const string Resources = "resources";
    public const string Rescue = "rescue";
    public const string Prepare = "prepare";
    public const string Update = "update";
    public const string Remote = "remote";
    public const string RemoteOff = "remote-off";
    public const string Snapshot = "snapshot";
    public const string SnapshotRestore = "snapshot-restore";
    public const string SnapshotDelete = "snapshot-delete";
    public const string Template = "template";
    public const string TemplateDelete = "template-delete";
    public const string Backup = "backup";
    public const string Limits = "limits";
    public const string Move = "move";
    public const string Library = "library";
    public const string LibraryCreate = "library-create";
    public const string LibraryDelete = "library-delete";
    public const string LibraryEdit = "library-edit";
    public const string LibraryDone = "library-done";
    public const string Display = "display";
}

public sealed class OperationInfo
{
    public string Kind { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public string? LogPath { get; set; }
}

public sealed class OperationResult
{
    public string Kind { get; set; } = "";
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string? LogPath { get; set; }
    public DateTime FinishedUtc { get; set; }
}

public static class SunshinePorts
{
    /// <summary>Same as Get-LbSunshinePorts in the module: HTTPS, HTTP, RTSP.</summary>
    public static int[] Tcp(int basePort) => [basePort - 5, basePort, basePort + 21];
    /// <summary>Video, control, audio and mic.</summary>
    public static int[] Udp(int basePort) => [basePort + 9, basePort + 10, basePort + 11, basePort + 13];
}

/// <summary>A drive of the PC that can hold users.</summary>
public sealed class StorageDriveInfo
{
    /// <summary>"D:"</summary>
    public string Letter { get; set; } = "";
    public string? Label { get; set; }
    public double FreeGB { get; set; }
    public double TotalGB { get; set; }
    /// <summary>The data folder's drive (base image, templates, game library).</summary>
    public bool IsDataDrive { get; set; }
}
