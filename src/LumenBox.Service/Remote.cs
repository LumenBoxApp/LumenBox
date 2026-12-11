using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumenBox.Core;

namespace LumenBox.Service;

// Playing from outside the home: Cloudflare WARP inside each user (installed by the module, Enable-LumenBoxRemote) and
// invitations for friends. An invitation (built by the app) installs WARP with the organization's service token,
// installs Moonlight and pairs it with a PIN of its own. This service watches the pairing requests
// that reach Sunshine through WARP and, if that user has a pending invitation, enters its PIN.

/// <summary>Machine DPAPI, same as Protect-LbSecret / Unprotect-LbSecret in the module ("m:base64" format).</summary>
static class Dpapi
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LumenBox/instance-secret/v1");
    private const int UiForbidden = 0x1, LocalMachine = 0x4;

    public static string Protect(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        return "m:" + Convert.ToBase64String(Call(data, protect: true) ?? throw new CryptographicException("CryptProtectData failed."));
    }

    /// <summary>Null if it doesn't have the "m:" format or can't be decrypted.</summary>
    public static string? Unprotect(string? text)
    {
        if (text is null || !text.StartsWith("m:", StringComparison.Ordinal)) return null;
        try
        {
            var plain = Call(Convert.FromBase64String(text[2..]), protect: false);
            return plain is null ? null : Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    private static byte[]? Call(byte[] input, bool protect)
    {
        var inBlob = new Blob(); var entBlob = new Blob(); var outBlob = new Blob();
        var hIn = GCHandle.Alloc(input, GCHandleType.Pinned);
        var hEnt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            inBlob.cbData = input.Length; inBlob.pbData = hIn.AddrOfPinnedObject();
            entBlob.cbData = Entropy.Length; entBlob.pbData = hEnt.AddrOfPinnedObject();
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden | LocalMachine, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref outBlob);
            if (!ok) return null;
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            hIn.Free(); hEnt.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob dataIn, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);
}

/// <summary>
/// Cloudflare Zero Trust organization and service token (warp\warp.json, written by Set-LumenBoxWarp or by this service).
/// With the broker, the organization and the token are the broker's, and GroupId/GroupSecret identify
/// this PC: only its users and its friends see each other.
/// </summary>
sealed record WarpConfig(string Organization, string ClientId, string ClientSecret, string? Broker = null, string? GroupId = null, string? GroupSecret = null)
{
    public bool UsesBroker => Broker is not null && GroupId is not null && GroupSecret is not null;

    public static string FilePath(string storageRoot) => Path.Combine(storageRoot, "warp", "warp.json");

    public static WarpConfig? Load(string storageRoot)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(FilePath(storageRoot)));
            var r = d.RootElement;
            var org = r.GetProperty("Organization").GetString();
            var id = r.GetProperty("ClientId").GetString();
            var secret = Dpapi.Unprotect(r.GetProperty("ClientSecret").GetString());
            string? Opt(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return string.IsNullOrEmpty(org) || string.IsNullOrEmpty(id) || secret is null
                ? null
                : new WarpConfig(org, id, secret, Opt("Broker"), Opt("GroupId"), Dpapi.Unprotect(Opt("GroupSecret")));
        }
        catch { return null; }
    }

    /// <summary>
    /// Does "Play with friends" go through the broker? Yes if warp.json belongs to a broker group, or if there is no
    /// warp.json yet but there is a broker (it will be used when enabling it). Decrypts nothing: it is called on every "list".
    /// </summary>
    public static bool UsesBrokerQuick(string storageRoot)
    {
        var f = FilePath(storageRoot);
        if (!File.Exists(f)) return LumenBox.Service.Broker.Url(storageRoot) is not null;
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(f));
            return d.RootElement.TryGetProperty("GroupId", out var g) && g.ValueKind == JsonValueKind.String;
        }
        catch { return false; }
    }

    /// <summary>Same as Set-LumenBoxWarp: the secret with machine DPAPI and the file only for SYSTEM and Administrators.</summary>
    public static void Save(string storageRoot, string organization, string clientId, string clientSecret,
                            string? broker = null, string? groupId = null, string? groupSecret = null)
    {
        var f = FilePath(storageRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        var json = new JsonObject { ["Organization"] = organization, ["ClientId"] = clientId, ["ClientSecret"] = Dpapi.Protect(clientSecret) };
        if (broker is not null && groupId is not null && groupSecret is not null)
        {
            json["Broker"] = broker; json["GroupId"] = groupId; json["GroupSecret"] = Dpapi.Protect(groupSecret);
        }
        File.WriteAllText(f, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(f).SetAccessControl(sec);
    }
}

/// <summary>
/// Client of the WARP broker (broker\worker.js): gives this PC a group in the broker's organization and
/// adds or removes WARP IPs to or from that group. The URL comes from &lt;data&gt;\warp\broker.txt or, otherwise, from broker.txt next to the service
/// (put there by the installer).
/// </summary>
static class Broker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static string? Url(string storageRoot)
    {
        foreach (var f in new[] { Path.Combine(storageRoot, "warp", "broker.txt"), Path.Combine(AppContext.BaseDirectory, "broker.txt") })
        {
            try
            {
                if (!File.Exists(f)) continue;
                var u = File.ReadAllText(f).Trim().TrimEnd('/');
                if (Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps) return u;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Configuration ready to use: the saved one or, if there is none and a broker exists, a new group for this PC.</summary>
    public static async Task<(WarpConfig? Config, string? Error)> EnsureConfigAsync(string storageRoot, CancellationToken ct)
    {
        var cfg = WarpConfig.Load(storageRoot);
        if (cfg is not null) return (cfg, null);
        var url = Url(storageRoot);
        if (url is null) return (null, "Cloudflare WARP is not set up on this PC yet (the Zero Trust organization and its service token).");
        try
        {
            var r = await PostAsync(url, "group", new JsonObject(), ct);
            string S(string k) => r[k]?.GetValue<string>() ?? throw new InvalidDataException("Missing " + k);
            WarpConfig.Save(storageRoot, S("organization"), S("clientId"), S("clientSecret"), url, S("groupId"), S("groupSecret"));
            Log.Info($"WARP broker: new group for this PC ({S("groupId")}).");
            return (WarpConfig.Load(storageRoot), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warn("WARP broker: " + ex.Message);
            return (null, "I couldn't connect to the LumenBox WARP broker: " + ex.Message);
        }
    }

    /// <summary>Tags used to join the group: each IP is tied to a user or to an invitation.</summary>
    public static string VmTag(string name) => "vm:" + name;
    public static string InviteTag(string inviteId) => "inv:" + inviteId;

    public static Task JoinAsync(WarpConfig cfg, string ip, string deviceId, string? tag, CancellationToken ct)
    {
        var body = Group(cfg, ip, deviceId);
        if (tag is not null) body["tag"] = tag;
        return PostAsync(cfg.Broker!, "join", body, ct);
    }

    public static Task LeaveAsync(WarpConfig cfg, string ip, CancellationToken ct) =>
        PostAsync(cfg.Broker!, "leave", Group(cfg, ip, null), ct);

    /// <summary>IPs of the group and the tag of each one (those that joined without a tag aren't in Tags).</summary>
    public static async Task<(List<string> Ips, Dictionary<string, string> Tags)> MembersAsync(WarpConfig cfg, CancellationToken ct)
    {
        var body = new JsonObject { ["groupId"] = cfg.GroupId, ["groupSecret"] = cfg.GroupSecret };
        var r = await PostAsync(cfg.Broker!, "members", body, ct);
        var ips = r["ips"] is JsonArray a ? a.Select(x => x?.GetValue<string>()).OfType<string>().ToList() : [];
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r["tags"] is JsonObject o)
            foreach (var (ip, tag) in o) if (tag?.GetValue<string>() is { } t) tags[ip] = t;
        return (ips, tags);
    }

    /// <summary>
    /// Removes from the group every IP that joined with that tag (without failing). With ban, that tag can't join
    /// again: the .exe of a removed invitation is useless even if it is opened again.
    /// </summary>
    public static async Task LeaveTagQuietAsync(string storageRoot, string tag, string why, bool ban = false)
    {
        var cfg = WarpConfig.Load(storageRoot);
        if (cfg is not { UsesBroker: true }) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var body = new JsonObject { ["groupId"] = cfg.GroupId, ["groupSecret"] = cfg.GroupSecret, ["tag"] = tag };
            if (ban) body["ban"] = true;
            var r = await PostAsync(cfg.Broker!, "leave", body, cts.Token);
            if (r["removed"] is JsonArray { Count: > 0 } gone)
                Log.Info($"WARP broker: {string.Join(", ", gone)} out of the group ({why}).");
        }
        catch (Exception ex) { Log.Warn($"WARP broker: couldn't take “{tag}” out of the group ({why}): {ex.Message}"); }
    }

    /// <summary>Removes IPs from the group without failing (when removing a friend or access from outside).</summary>
    public static async Task LeaveQuietAsync(string storageRoot, IEnumerable<string?> ips, string why)
    {
        var cfg = WarpConfig.Load(storageRoot);
        if (cfg is not { UsesBroker: true }) return;
        foreach (var ip in ips.Where(i => i is not null).Distinct())
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await LeaveAsync(cfg, ip!, cts.Token);
                Log.Info($"WARP broker: {ip} out of the group ({why}).");
            }
            catch (Exception ex) { Log.Warn($"WARP broker: couldn't take {ip} out of the group ({why}): {ex.Message}"); }
        }
    }

    private static JsonObject Group(WarpConfig cfg, string ip, string? deviceId)
    {
        var o = new JsonObject { ["groupId"] = cfg.GroupId, ["groupSecret"] = cfg.GroupSecret, ["ip"] = ip };
        if (deviceId is not null) o["deviceId"] = deviceId;
        return o;
    }

    private static async Task<JsonNode> PostAsync(string url, string op, JsonObject body, CancellationToken ct)
    {
        using var resp = await Http.PostAsync($"{url}/v1/{op}", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? node = null;
        try { node = JsonNode.Parse(text); } catch { }
        if (!resp.IsSuccessStatusCode || node?["ok"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(node?["error"]?.GetValue<string>() ?? $"HTTP {(int)resp.StatusCode}");
        return node;
    }
}

/// <summary>An invitation saved in instances\&lt;n&gt;\invites.json. The PIN is encrypted ("m:").</summary>
sealed class InviteRecord
{
    public string Id { get; set; } = "";
    public string Friend { get; set; } = "";
    public string Pin { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime? PairedUtc { get; set; }
    /// <summary>Name its Moonlight has in Sunshine (to unpair it).</summary>
    public string ClientName { get; set; } = "";
    /// <summary>WARP IP it paired from (to remove it from the broker group when its access is removed).</summary>
    public string? FriendIp { get; set; }
    public bool Revoking { get; set; }

    public bool Pending => PairedUtc is null && !Revoking && DateTime.UtcNow < ExpiresUtc;

    public InviteInfo ToInfo() => new() { Id = Id, Friend = Friend, CreatedUtc = CreatedUtc, ExpiresUtc = ExpiresUtc, PairedUtc = PairedUtc, Revoking = Revoking };
}

static class InviteStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string FilePath(string storageRoot, string name) => Path.Combine(storageRoot, "instances", name, "invites.json");

    public static List<InviteRecord> Load(string storageRoot, string name)
    {
        lock (Gate)
        {
            try
            {
                var f = FilePath(storageRoot, name);
                return File.Exists(f) ? JsonSerializer.Deserialize<List<InviteRecord>>(File.ReadAllText(f), Json) ?? [] : [];
            }
            catch (Exception ex) { Log.Warn($"I couldn't read the invitations of '{name}': {ex.Message}"); return []; }
        }
    }

    /// <summary>Reads, changes and saves in one step (so the watcher and the pipe don't overwrite each other).</summary>
    public static T Update<T>(string storageRoot, string name, Func<List<InviteRecord>, T> change)
    {
        lock (Gate)
        {
            var list = Load(storageRoot, name);
            var result = change(list);
            Save(storageRoot, name, list);
            return result;
        }
    }

    private static void Save(string storageRoot, string name, List<InviteRecord> list)
    {
        var f = FilePath(storageRoot, name);
        if (!Directory.Exists(Path.GetDirectoryName(f))) return;   // the user no longer exists
        if (list.Count == 0) { File.Delete(f); return; }
        bool isNew = !File.Exists(f);
        File.WriteAllText(f, JsonSerializer.Serialize(list, Json), new UTF8Encoding(false));
        if (isNew)
        {
            // It holds the PINs: only SYSTEM and Administrators, like instance.json.
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(f).SetAccessControl(sec);
        }
    }
}

/// <summary>Just enough of the Sunshine web UI API to pair and unpair.</summary>
sealed class SunshineApi : IDisposable
{
    private readonly HttpClient _http;

    public SunshineApi(string ip, int basePort, SunshineLogin login)
    {
        // The web UI uses a self-signed certificate and is only reached through the VMs' internal network.
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        _http = new HttpClient(handler) { BaseAddress = new Uri($"https://{ip}:{basePort + 1}/api/"), Timeout = TimeSpan.FromSeconds(70) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.User}:{login.Password}")));
    }

    public void Dispose() => _http.Dispose();

    public sealed record Pending(string Id, string Address);

    /// <summary>Pending pairing requests (GET /api/pin).</summary>
    public async Task<List<Pending>> GetPendingAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        var text = await _http.GetStringAsync("pin", cts.Token);
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return []; }
        var list = new List<Pending>();
        if (node?["pairings"] is JsonArray arr)
            foreach (var p in arr)
                if (p?["id"]?.GetValue<string>() is { } id) list.Add(new Pending(id, p["address"]?.ToString() ?? ""));
        return list;
    }

    /// <summary>Enters the PIN of a request. Sunshine answers when the exchange with Moonlight finishes.</summary>
    public async Task<bool> SendPinAsync(string pairingId, string pin, string clientName, CancellationToken ct)
    {
        var body = new JsonObject { ["pairing_id"] = pairingId, ["pin"] = pin, ["name"] = clientName };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("pin", content, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            var status = JsonNode.Parse(text)?["status"];
            return status is not null && status.ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Lists all paired Moonlight devices.</summary>
    public async Task<List<PairedClientInfo>> ListClientsAsync(CancellationToken ct)
    {
        var text = await _http.GetStringAsync("clients/list", ct);
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return []; }
        var list = new List<PairedClientInfo>();
        if (node?["named_certs"] is JsonArray arr)
            foreach (var c in arr)
                if (c?["uuid"]?.ToString() is { Length: > 0 } uuid)
                    list.Add(new PairedClientInfo { Uuid = uuid, Name = c["name"]?.ToString() ?? "Moonlight" });
        return list;
    }

    /// <summary>Unpairs one device by UUID.</summary>
    public async Task<bool> UnpairByUuidAsync(string uuid, CancellationToken ct)
    {
        var body = new JsonObject { ["uuid"] = uuid };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("clients/unpair", content, ct);
        return resp.IsSuccessStatusCode;
    }

    /// <summary>Unpairs the devices with that name. Returns how many.</summary>
    public async Task<int> UnpairByNameAsync(string clientName, CancellationToken ct)
    {
        var text = await _http.GetStringAsync("clients/list", ct);
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return 0; }
        int n = 0;
        if (node?["named_certs"] is JsonArray arr)
            foreach (var c in arr)
                if (string.Equals(c?["name"]?.ToString(), clientName, StringComparison.Ordinal) && c?["uuid"]?.ToString() is { Length: > 0 } uuid)
                {
                    var body = new JsonObject { ["uuid"] = uuid };
                    using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                    using var resp = await _http.PostAsync("clients/unpair", content, ct);
                    resp.EnsureSuccessStatusCode();
                    n++;
                }
        return n;
    }
}

/// <summary>
/// Every few seconds, on running users with a pending invitation: if a pairing request from WARP (100.64.0.0/10)
/// reaches Sunshine, it enters the invitation PIN. It also finishes removing the accesses
/// that were removed while the user was off.
/// </summary>
sealed class InvitePairer(Settings settings)
{
    private readonly HashSet<string> _tried = new(StringComparer.Ordinal);   // Sunshine requests already answered

    public async Task RunAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn("Invitations: " + ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private readonly HashSet<string> _joined = new(StringComparer.Ordinal);          // "name|ip" already in the group
    private readonly Dictionary<string, DateTime> _joinTried = new(StringComparer.Ordinal);

    /// <summary>With the broker: adds each user's WARP IP to this PC's group (once per service start).</summary>
    private async Task EnsureJoinedAsync(WarpConfig cfg, InstanceDef d, CancellationToken ct)
    {
        var key = d.Name + "|" + d.WarpIp;
        if (_joined.Contains(key)) return;
        if (_joinTried.TryGetValue(key, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(30)) return;
        _joinTried[key] = DateTime.UtcNow;
        try
        {
            await Broker.JoinAsync(cfg, d.WarpIp!, d.WarpDeviceId!, Broker.VmTag(d.Name), ct);
            _joined.Add(key);
            Log.Info($"'{d.Name}': {d.WarpIp} is in this PC's WARP group.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Log.Warn($"'{d.Name}': couldn't put {d.WarpIp} in the WARP group: {ex.Message}"); }
    }

    private DateTime _nextPrune = DateTime.MinValue;
    private int _pruneFailures;
    private string? _lastPruneError;
    private DateTime _lastPruneWarnUtc = DateTime.MinValue;

    /// <summary>
    /// With the broker, every 2 minutes (backing off up to 30 minutes when offline): removes from the group the IPs
    /// that no longer belong there. Each IP joins with a tag ("vm:&lt;user&gt;" or "inv:&lt;invitation&gt;"), so its owner is known even if it changes:
    /// - vm: stays if it is that user's current WARP IP;
    /// - inv: stays if the invitation exists, isn't being removed and is paired or still valid (halfway through pairing);
    /// - no tag (old invitations): if it belongs to a user or to a paired friend, or if there is any pending invitation.
    /// </summary>
    private async Task PruneStrangersAsync(WarpConfig cfg, List<InstanceDef> all, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now < _nextPrune) return;
        _nextPrune = now.AddMinutes(2);
        if (all.Any(d => d.Error is not null)) return;   // without reading a user properly its IP is unknown: better touch nothing
        var vmIps = all.Where(d => d.WarpIp is not null && d.WarpDeviceId is not null).ToDictionary(d => d.Name, d => d.WarpIp!);
        var invites = all.SelectMany(d => InviteStore.Load(settings.StorageRoot, d.Name)).ToList();
        var validInvites = invites.Where(i => !i.Revoking && (i.PairedUtc is not null || i.Pending)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var knownUntagged = vmIps.Values.Concat(invites.Where(i => !i.Revoking && i.FriendIp is not null).Select(i => i.FriendIp!)).ToHashSet(StringComparer.Ordinal);
        bool anyPending = invites.Any(i => i.Pending);
        bool Keep(string ip, string? tag) => tag switch
        {
            null => knownUntagged.Contains(ip) || anyPending,
            _ when tag.StartsWith("vm:", StringComparison.Ordinal) => vmIps.TryGetValue(tag[3..], out var cur) && cur == ip,
            _ when tag.StartsWith("inv:", StringComparison.Ordinal) => validInvites.Contains(tag[4..]),
            _ => false,
        };
        try
        {
            var (ips, tags) = await Broker.MembersAsync(cfg, ct);
            if (_pruneFailures > 0)
            {
                Log.Info("WARP broker: connection restored.");
                _pruneFailures = 0;
                _lastPruneError = null;
            }
            // Two joins at the same time in the same group can overwrite each other in the broker: if a user's IP is missing, it joins again.
            foreach (var (name, ip) in vmIps)
                if (!ips.Contains(ip) && _joined.Remove(name + "|" + ip))
                    Log.Warn($"'{name}': {ip} was no longer in the WARP group; putting it back.");
            var gone = ips.Where(ip => !Keep(ip, tags.GetValueOrDefault(ip))).ToList();
            if (gone.Count > 0) await Broker.LeaveQuietAsync(settings.StorageRoot, gone, "no longer belongs to any user or friend with access");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _pruneFailures++;
            int backoffMin = _pruneFailures switch { 1 => 2, 2 => 4, 3 => 8, 4 => 15, _ => 30 };
            _nextPrune = DateTime.UtcNow.AddMinutes(backoffMin);
            if (!string.Equals(ex.Message, _lastPruneError, StringComparison.Ordinal) || DateTime.UtcNow - _lastPruneWarnUtc >= TimeSpan.FromHours(1))
            {
                _lastPruneError = ex.Message;
                _lastPruneWarnUtc = DateTime.UtcNow;
                Log.Warn($"WARP broker: couldn't check the group: {ex.Message} (retrying in {backoffMin} min).");
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (_tried.Count > 500) _tried.Clear();
        var cfg = WarpConfig.Load(settings.StorageRoot);
        var all = InstanceStore.LoadAll(settings.StorageRoot).ToList();
        if (cfg is { UsesBroker: true }) await PruneStrangersAsync(cfg, all, ct);
        foreach (var d in all)
        {
            if (d.Error is not null || !d.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase)) continue;
            if (cfg is { UsesBroker: true } && d.WarpIp is not null && d.WarpDeviceId is not null)
                await EnsureJoinedAsync(cfg, d, ct);
            if (d.Ip is null || d.Port is not int port) continue;
            var invites = InviteStore.Load(settings.StorageRoot, d.Name);
            var pending = invites.FirstOrDefault(i => i.Pending);
            var revoking = invites.Where(i => i.Revoking).ToList();
            if (pending is null && revoking.Count == 0) continue;
            if (HcsProbe.GetState(d.VmId).State != VmStates.Running) continue;
            if (!await NetProbe.TcpOpenAsync(d.Ip, port, 600)) continue;   // Sunshine isn't answering yet
            var login = InstanceStore.ReadSunshineLogin(settings.StorageRoot, d.Name);
            if (login is null) continue;
            using var api = new SunshineApi(d.Ip, port, login);

            foreach (var r in revoking) await FinishRevokeAsync(api, d.Name, r, ct);

            if (pending is null) continue;
            List<SunshineApi.Pending> reqs;
            try { reqs = await api.GetPendingAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { continue; }
            foreach (var p in reqs)
            {
                if (!IsWarpAddress(p.Address) || !_tried.Add(p.Id)) continue;
                var pin = Dpapi.Unprotect(pending.Pin);
                if (pin is null) { Log.Warn($"Can't read the PIN of {pending.Friend}'s invitation on '{d.Name}'."); continue; }
                Log.Info($"'{d.Name}': pairing request from {p.Address}; using {pending.Friend}'s invitation.");
                await ReplaceSamePcAsync(api, d.Name, pending, PlainIp(p.Address), ct);
                bool ok;
                try { ok = await api.SendPinAsync(p.Id, pin, pending.ClientName, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { Log.Warn($"'{d.Name}': Sunshine didn't answer the PIN: {ex.Message}"); continue; }
                if (ok)
                {
                    InviteStore.Update(settings.StorageRoot, d.Name, list =>
                    {
                        if (list.FirstOrDefault(x => x.Id == pending.Id) is { } x) { x.PairedUtc = DateTime.UtcNow; x.FriendIp = PlainIp(p.Address); }
                        return 0;
                    });
                    Log.Info($"'{d.Name}': {pending.Friend} has paired their Moonlight ({pending.ClientName}).");
                    break;
                }
                Log.Warn($"'{d.Name}': Sunshine didn't accept the PIN of {pending.Friend}'s invitation (request from {p.Address}).");
            }
        }
    }

    /// <summary>
    /// If that PC (same WARP IP) was already paired with another invitation, its Moonlight is almost certainly the same one and has the
    /// same certificate. Sunshine doesn't cope with the repeated certificate: after adding it again it stops recognizing it over HTTPS
    /// ("Client certificate identity is not enabled") and Moonlight's last pairing step hangs.
    /// So the old entry is unpaired first, and the new invitation replaces it.
    /// </summary>
    private async Task ReplaceSamePcAsync(SunshineApi api, string name, InviteRecord pending, string ip, CancellationToken ct)
    {
        var old = InviteStore.Load(settings.StorageRoot, name)
            .Where(x => x.Id != pending.Id && x.PairedUtc is not null && !x.Revoking && x.FriendIp == ip).ToList();
        foreach (var r in old)
        {
            try
            {
                int n = await api.UnpairByNameAsync(r.ClientName, ct);
                InviteStore.Update(settings.StorageRoot, name, list => list.RemoveAll(x => x.Id == r.Id));
                Log.Info($"'{name}': {ip} was already paired with {r.Friend}'s invitation; it is replaced by {pending.Friend}'s ({n} device(s) unpaired).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Log.Warn($"'{name}': couldn't unpair {r.Friend}'s previous invitation: {ex.Message}");
            }
        }
    }

    private async Task FinishRevokeAsync(SunshineApi api, string name, InviteRecord r, CancellationToken ct)
    {
        try
        {
            int n = r.PairedUtc is null ? 0 : await api.UnpairByNameAsync(r.ClientName, ct);
            InviteStore.Update(settings.StorageRoot, name, list => list.RemoveAll(x => x.Id == r.Id));
            Log.Info($"'{name}': {r.Friend}'s access removed ({n} device(s) unpaired).");
            await Broker.LeaveQuietAsync(settings.StorageRoot, [r.FriendIp], $"{r.Friend}'s access removed");
            await Broker.LeaveTagQuietAsync(settings.StorageRoot, Broker.InviteTag(r.Id), $"{r.Friend}'s access removed", ban: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warn($"'{name}': couldn't unpair {r.Friend} yet: {ex.Message}");
        }
    }

    public static string PlainIp(string address)
    {
        var a = address.Trim();
        return a.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? a[7..] : a;
    }

    /// <summary>WARP-to-WARP IPs are in the 100.96.0.0/12 range, inside 100.64.0.0/10 (CGNAT).</summary>
    public static bool IsWarpAddress(string address)
    {
        var a = PlainIp(address);
        if (!IPAddress.TryParse(a, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64;
    }
}
