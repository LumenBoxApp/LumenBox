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

public sealed class PipeRequest
{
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
