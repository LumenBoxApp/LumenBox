using System.Text.Json;
using System.Text.RegularExpressions;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Snapshots, templates, clones and backups; limits; the shared game library; starting on demand; usage history and the web panel.
/// </summary>
sealed partial class ServiceCore
{
    private UsageMonitor? _monitor;
    private UsageMonitor Monitor => _monitor ??= new UsageMonitor(settings, _ops, _auto, _sessions, _gamepads);
    private WebPanel? _web;

    /// <summary>Key of the game library actions in Operations (create and delete; it isn't a user).</summary>
    public const string LibraryKey = "@library";
    /// <summary>Key of the template actions that belong to no user (delete).</summary>
    public const string TemplatesKey = "@templates";

    private const int MaxSnapshots = 20;
    /// <summary>Guest revision that puts the game library on G: (Set-LbLibraryDrive in setup.ps1).</summary>
    private const int LibraryGuestVersion = 4;

    /// <summary>The commands of this file; null if the command isn't one of them.</summary>
    private async Task<PipeResponse?> DispatchFeaturesAsync(PipeRequest req)
    {
        switch (req.Cmd)
        {
            case Commands.Snapshot: return TakeSnapshot(req);
            case Commands.SnapshotRestore:
            case Commands.SnapshotDelete: return SnapshotChange(req);
            case Commands.Snapshots:
            {
                var (def, fail) = User(req);
                if (def is null) return fail;
                return PipeResponse.Done(JsonSerializer.Serialize(ReadSnapshots(def), Protocol.Json));
            }
            case Commands.Template: return SaveTemplate(req);
            case Commands.TemplateDelete:
            {
                var t = req.Template?.Trim().ToLowerInvariant() ?? "";
                if (!ReadTemplates().Any(x => x.Name == t)) return PipeResponse.Fail("That template doesn't exist.");
                var error = _ops.TryStart(TemplatesKey, OperationKinds.TemplateDelete, ["-Template", t], out var task);
                if (error is not null) return PipeResponse.Fail(error);
                var r = await task!;
                return r.Ok ? PipeResponse.Done(r.Message) : PipeResponse.Fail(r.Message);
            }
            case Commands.Templates: return PipeResponse.Done(JsonSerializer.Serialize(ReadTemplates(), Protocol.Json));
            case Commands.Backup: return Backup(req);
            case Commands.BackupInfo:
            {
                var (info, error) = ReadBackupInfo(req.BackupPath);
                return info is null ? PipeResponse.Fail(error!) : PipeResponse.Done(JsonSerializer.Serialize(info, Protocol.Json));
            }
            case Commands.Limits: return Limits(req);
            case Commands.Library:
            case Commands.LibraryCreate:
            case Commands.LibraryDelete:
            case Commands.LibraryEdit:
            case Commands.LibraryDone: return LibraryCommand(req);
            case Commands.OnDemand: return OnDemand(req);
            case Commands.History:
            {
                var (def, fail) = User(req, allowSession: true);
                if (def is null) return fail;
                return PipeResponse.Done(JsonSerializer.Serialize(Monitor.History(def.Name), Protocol.Json));
            }
            case Commands.WebPanel: return ConfigureWebPanel(req);
            default: return null;
        }
    }

    /// <summary>Starts the monitor (history, who plays, idle, Wake-on-LAN) and the web panel, if it is on.</summary>
    private void StartFeatures(CancellationToken ct)
    {
        _ = Task.Run(() => Monitor.RunAsync(ct));
        try
        {
            _web = new WebPanel(settings, this);
            _web.Start();
        }
        catch (Exception ex) { Log.Warn("Web panel: " + ex.Message); }
    }

    /// <summary>The user of the request, readable. By default light VMs only; pass allowSession for features shared with Session users.</summary>
    private (InstanceDef? Def, PipeResponse? Fail) User(PipeRequest req, bool allowSession = false)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return (null, PipeResponse.Fail("Invalid user name."));
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return (null, PipeResponse.Fail($"The isolated user '{name}' doesn't exist."));
        if (def.Error is not null) return (null, PipeResponse.Fail(def.Error));
        bool ok = def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase) || (allowSession && IsSession(def));
        if (!ok) return (null, PipeResponse.Fail("Only available for light VMs."));
        return (def, null);
    }

    private static string? CleanLabel(string? label, out string? error)
    {
        error = null;
        var l = string.Join(' ', (label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (l.Length > 60) { error = "The name can be at most 60 characters."; return null; }
        if (l.Any(char.IsControl)) { error = "The name has invalid characters."; return null; }
        return l;
    }

    // ── Snapshots ──

    private List<SnapshotInfo> ReadSnapshots(InstanceDef def)
    {
        var list = new List<SnapshotInfo>();
        var dir = Path.Combine(settings.StorageRoot, "instances", def.Name);
        var f = Path.Combine(dir, "snapshots.json");
        if (!File.Exists(f)) return list;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList()
                      : doc.RootElement.ValueKind == JsonValueKind.Object ? [doc.RootElement] : [];
            foreach (var e in items)
            {
                string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var id = Str("Id");
                if (id is null) continue;
                var vhd = new FileInfo(Path.Combine(dir, "snapshots", id + ".vhdx"));
                list.Add(new SnapshotInfo
                {
                    Id = id,
                    Label = Str("Label") ?? id,
                    CreatedUtc = DateTime.TryParse(Str("CreatedUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var c) ? c.ToUniversalTime() : default,
                    SizeGB = vhd.Exists ? Math.Round(vhd.Length / 1073741824.0, 1) : null,
                    Current = id == def.DiskParent,
                });
            }
        }
        catch (Exception ex) { Log.Warn($"I couldn't read the snapshots of '{def.Name}': {ex.Message}"); }
        return list.OrderBy(s => s.CreatedUtc).ToList();
    }

    private PipeResponse TakeSnapshot(PipeRequest req)
    {
        var (def, fail) = User(req);
        if (def is null) return fail!;
        var label = CleanLabel(req.Label, out var err);
        if (label is null) return PipeResponse.Fail(err!);
        if (ReadSnapshots(def).Count >= MaxSnapshots) return PipeResponse.Fail($"'{def.Name}' already has {MaxSnapshots} snapshots: delete an old one first.");
        var args = new List<string>();
        if (label.Length > 0) { args.Add("-Label"); args.Add(label); }
        var error = _ops.TryStart(def.Name, OperationKinds.Snapshot, args);
        return error is null ? PipeResponse.Done($"Taking a snapshot of '{def.Name}'.") : PipeResponse.Fail(error);
    }

    private PipeResponse SnapshotChange(PipeRequest req)
    {
        var (def, fail) = User(req);
        if (def is null) return fail!;
        var id = req.SnapshotId?.Trim() ?? "";
        if (!Regex.IsMatch(id, @"^\d{8}-\d{6}$") || !ReadSnapshots(def).Any(s => s.Id == id)) return PipeResponse.Fail("That snapshot doesn't exist.");
        bool restore = req.Cmd == Commands.SnapshotRestore;
        var args = new List<string> { "-SnapshotId", id };
        if (restore && req.SaveCurrent == true) args.Add("-SaveCurrent");
        var error = _ops.TryStart(def.Name, restore ? OperationKinds.SnapshotRestore : OperationKinds.SnapshotDelete, args);
        return error is null
            ? PipeResponse.Done(restore ? $"Taking '{def.Name}' back to the snapshot." : $"Deleting the snapshot of '{def.Name}'.")
            : PipeResponse.Fail(error);
    }

    // ── Templates ──

    private List<TemplateInfo> ReadTemplates()
    {
        var list = new List<TemplateInfo>();
        var root = Path.Combine(settings.StorageRoot, "templates");
        if (!Directory.Exists(root)) return list;
        var users = InstanceStore.LoadAll(settings.StorageRoot);
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var f = Path.Combine(dir, "template.json");
            if (!File.Exists(f)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                string? Str(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                int? Int(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
                var name = (Str("Name") ?? Path.GetFileName(dir)).ToLowerInvariant();
                var vhd = new FileInfo(Path.Combine(dir, "disk.vhdx"));
                list.Add(new TemplateInfo
                {
                    Name = name,
                    Label = Str("Label") ?? name,
                    Source = Str("Source"),
                    CreatedUtc = DateTime.TryParse(Str("CreatedUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var c) ? c.ToUniversalTime() : default,
                    MemoryGB = Int("MemoryGB"),
                    Cpu = Int("Cpu"),
                    DiskGB = Int("DiskGB"),
                    SizeGB = vhd.Exists ? Math.Round(vhd.Length / 1073741824.0, 1) : null,
                    Users = users.Where(u => string.Equals(u.Template, name, StringComparison.OrdinalIgnoreCase)).Select(u => u.Name).ToList(),
                });
            }
            catch (Exception ex) { Log.Warn($"I couldn't read the template {dir}: {ex.Message}"); }
        }
        return list.OrderBy(t => t.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private PipeResponse SaveTemplate(PipeRequest req)
    {
        var (def, fail) = User(req);
        if (def is null) return fail!;
        var label = CleanLabel(req.Label, out var err);
        if (label is null) return PipeResponse.Fail(err!);
        if (label.Length == 0) return PipeResponse.Fail("Give the template a name.");
        var existing = ReadTemplates();
        if (existing.Any(t => t.Label.Equals(label, StringComparison.CurrentCultureIgnoreCase)))
            return PipeResponse.Fail($"There is already a template called “{label}”.");
        // Internal id from the name (only a-z, 0-9 and hyphens), unique.
        var slug = Regex.Replace(label.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD), @"[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0 || !char.IsAsciiLetterLower(slug[0])) slug = "t-" + slug;
        if (slug.Length > 18) slug = slug[..18].TrimEnd('-');
        var id = slug;
        for (int n = 2; existing.Any(t => t.Name == id) || Directory.Exists(Path.Combine(settings.StorageRoot, "templates", id)); n++) id = $"{slug}-{n}";
        if (!Regex.IsMatch(id, "^[a-z][a-z0-9-]{1,20}$")) id = "t-" + DateTime.Now.ToString("yyMMddHHmm");
        var error = _ops.TryStart(def.Name, OperationKinds.Template, ["-Template", id, "-Label", label]);
        return error is null ? PipeResponse.Done($"Saving '{def.Name}' as the template “{label}”.") : PipeResponse.Fail(error);
    }

    // ── Clones, templates and backups when creating ──

    /// <summary>Extra arguments of create when the new user is a copy of something. Null + error if the request is wrong.</summary>
    private (List<string>? Args, Dictionary<string, string>? Env, string? Error, string? From) CreateSource(PipeRequest req)
    {
        var picked = new[] { req.Template, req.CloneFrom, req.BackupPath }.Count(x => !string.IsNullOrWhiteSpace(x));
        if (picked == 0) return ([], null, null, null);
        if (picked > 1) return (null, null, "Choose only one: a template, a user to copy or a backup.", null);
        if (!string.IsNullOrWhiteSpace(req.Template))
        {
            var t = req.Template.Trim().ToLowerInvariant();
            var tpl = ReadTemplates().FirstOrDefault(x => x.Name == t);
            if (tpl is null) return (null, null, "That template doesn't exist.", null);
            return (["-Template", t], null, null, $"the template “{tpl.Label}”");
        }
        if (!string.IsNullOrWhiteSpace(req.CloneFrom))
        {
            var src = req.CloneFrom.Trim().ToLowerInvariant();
            var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == src);
            if (def is null || def.Error is not null) return (null, null, $"The isolated user '{src}' doesn't exist.", null);
            if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return (null, null, "Only light VMs can be copied.", null);
            if (_ops.GetRunning(src) is not null) return (null, null, $"Wait for the action in progress on '{src}' to finish.", null);
            if (HcsProbe.GetState(def.VmId).State != VmStates.Off) return (null, null, $"Shut '{src}' down first: its disk is copied with it off.", null);
            return (["-CloneFrom", src], null, null, $"a copy of '{src}'");
        }
        var (info, error) = ReadBackupInfo(req.BackupPath);
        if (info is null) return (null, null, error, null);
        Dictionary<string, string>? env = null;
        if (info.Portable)
        {
            if (string.IsNullOrEmpty(req.BackupPassword)) return (null, null, "This backup has a password: type it.", null);
            env = new() { ["LB_BACKUP_PASSWORD"] = req.BackupPassword };
        }
        return (["-BackupPath", Path.GetFullPath(req.BackupPath!.Trim())], env, null, $"the backup of '{info.Name}'");
    }

    private (BackupInfo? Info, string? Error) ReadBackupInfo(string? path)
    {
        path = path?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return (null, "Choose the backup folder.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "The backup has to be on a drive of this PC (not a network folder): the service can't see network drives.");
        var f = Path.Combine(path, "backup.json");
        if (!File.Exists(f) || !File.Exists(Path.Combine(path, "disk.vhdx"))) return (null, "That folder isn't a LumenBox backup (backup.json or disk.vhdx is missing).");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? Int(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            return (new BackupInfo
            {
                Name = Str("Name") ?? "",
                CreatedUtc = DateTime.TryParse(Str("CreatedUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var c) ? c.ToUniversalTime() : default,
                Portable = r.TryGetProperty("Portable", out var p) && p.ValueKind == JsonValueKind.True,
                Machine = Str("Machine"),
                MemoryGB = Int("MemoryGB"),
                Cpu = Int("Cpu"),
                SizeGB = Math.Round(new FileInfo(Path.Combine(path, "disk.vhdx")).Length / 1073741824.0, 1),
            }, null);
        }
        catch (Exception ex) { return (null, "I couldn't read the backup: " + ex.Message); }
    }

    private PipeResponse Backup(PipeRequest req)
    {
        var (def, fail) = User(req);
        if (def is null) return fail!;
        var path = req.BackupPath?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return PipeResponse.Fail("Choose the folder to save the backup in.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return PipeResponse.Fail("Choose a folder on a drive of this PC (not a network folder): the service can't see network drives.");
        if (!Directory.Exists(path)) return PipeResponse.Fail("That folder doesn't exist.");
        var args = new List<string> { "-BackupPath", Path.GetFullPath(path) };
        Dictionary<string, string>? env = null;
        if (req.Portable == true)
        {
            if ((req.BackupPassword ?? "").Length < 8) return PipeResponse.Fail("The password has to have at least 8 characters.");
            args.Add("-Portable");
            env = new() { ["LB_BACKUP_PASSWORD"] = req.BackupPassword! };
        }
        var error = _ops.TryStart(def.Name, OperationKinds.Backup, args, out _, env);
        return error is null ? PipeResponse.Done($"Backing up '{def.Name}'.") : PipeResponse.Fail(error);
    }

    // ── Limits ──

    private PipeResponse Limits(PipeRequest req)
    {
        var (def, fail) = User(req);
        if (def is null) return fail!;
        if (req.CpuLimit is not int limit || limit is < 10 or > 100) return PipeResponse.Fail("The CPU limit has to be between 10 and 100 %.");
        var prio = req.CpuPriority ?? "Normal";
        if (prio is not ("Low" or "Normal" or "High")) return PipeResponse.Fail("Unknown priority (Low, Normal or High).");
        if (limit == (def.CpuLimit ?? 100) && prio == (def.CpuPriority ?? "Normal")) return PipeResponse.Fail("It already has those limits.");
        var error = _ops.TryStart(def.Name, OperationKinds.Limits, ["-CpuLimit", limit.ToString(), "-CpuPriority", prio]);
        return error is null ? PipeResponse.Done($"Changing the limits of '{def.Name}'.") : PipeResponse.Fail(error);
    }

    // ── Game library ──

    private LibraryInfo? ReadLibrary(List<InstanceDef>? defs = null)
    {
        var dir = Path.Combine(settings.StorageRoot, "library");
        var f = Path.Combine(dir, "library.json");
        var vhd = new FileInfo(Path.Combine(dir, "library.vhdx"));
        if (!File.Exists(f) || !vhd.Exists) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var r = doc.RootElement;
            defs ??= InstanceStore.LoadAll(settings.StorageRoot);
            return new LibraryInfo
            {
                SizeGB = r.TryGetProperty("SizeGB", out var s) && s.TryGetInt32(out var sz) ? sz : 0,
                Version = r.TryGetProperty("Version", out var v) && v.TryGetInt32(out var ver) ? ver : 0,
                EditingBy = r.TryGetProperty("EditingBy", out var e) && e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } who ? who : null,
                FileGB = Math.Round(vhd.Length / 1073741824.0, 1),
                Users = defs.Where(d => d.Library).Select(d => d.Name).ToList(),
            };
        }
        catch { return null; }
    }

    private PipeResponse LibraryCommand(PipeRequest req)
    {
        var lib = ReadLibrary();
        switch (req.Cmd)
        {
            case Commands.LibraryCreate:
            {
                if (lib is not null) return PipeResponse.Fail("The game library already exists.");
                if (req.SizeGB is not int gb || gb is < 64 or > 8192) return PipeResponse.Fail("The library has to be between 64 and 8192 GB.");
                var error = _ops.TryStart(LibraryKey, OperationKinds.LibraryCreate, ["-SizeGB", gb.ToString()]);
                return error is null ? PipeResponse.Done("Creating the game library.") : PipeResponse.Fail(error);
            }
            case Commands.LibraryDelete:
            {
                if (lib is null) return PipeResponse.Fail("There is no game library.");
                if (lib.EditingBy is not null) return PipeResponse.Fail($"'{lib.EditingBy}' is editing the library: finish the edit first.");
                if (lib.Users.Count > 0) return PipeResponse.Fail($"Take the library away from these users first: {string.Join(", ", lib.Users)}.");
                var error = _ops.TryStart(LibraryKey, OperationKinds.LibraryDelete);
                return error is null ? PipeResponse.Done("Deleting the game library.") : PipeResponse.Fail(error);
            }
        }
        var (def, fail) = User(req);
        if (def is null) return fail!;
        if (lib is null) return PipeResponse.Fail("There is no game library yet: create it first.");
        switch (req.Cmd)
        {
            case Commands.Library:
            {
                if (req.Enabled is not bool on) return PipeResponse.Fail("Missing whether to give it the library or not.");
                if (on == def.Library) return PipeResponse.Fail(on ? $"'{def.Name}' already has the library." : $"'{def.Name}' doesn't have the library.");
                // The guest files put the library on G: since revision 4: older ones would see it with any letter.
                if (on && (def.GuestVersion ?? 1) < LibraryGuestVersion) return PipeResponse.Fail($"Update '{def.Name}' first (“Update” on its card): its LumenBox files are too old for the game library.");
                if (!on && lib.EditingBy == def.Name) return PipeResponse.Fail($"'{def.Name}' is editing the library: finish the edit first.");
                var error = _ops.TryStart(def.Name, OperationKinds.Library, ["-Enabled", on ? "on" : "off"]);
                return error is null ? PipeResponse.Done(on ? $"Giving the library to '{def.Name}'." : $"Taking the library away from '{def.Name}'.") : PipeResponse.Fail(error);
            }
            case Commands.LibraryEdit:
            {
                if (lib.EditingBy is not null) return PipeResponse.Fail($"'{lib.EditingBy}' is already editing the library.");
                if ((def.GuestVersion ?? 1) < LibraryGuestVersion) return PipeResponse.Fail($"Update '{def.Name}' first (“Update” on its card): its LumenBox files are too old for the game library.");
                if (HcsProbe.GetState(def.VmId).State != VmStates.Off) return PipeResponse.Fail($"Shut '{def.Name}' down first.");
                var on = InstanceStore.LoadAll(settings.StorageRoot)
                    .Where(d => d.Name != def.Name && d.Library && d.Error is null && HcsProbe.GetState(d.VmId).State != VmStates.Off).Select(d => d.Name).ToList();
                if (on.Count > 0) return PipeResponse.Fail($"Shut down first the other users that have the library: {string.Join(", ", on)}.");
                var error = _ops.TryStart(def.Name, OperationKinds.LibraryEdit);
                return error is null ? PipeResponse.Done($"Starting '{def.Name}' to edit the library.") : PipeResponse.Fail(error);
            }
            default:   // LibraryDone
            {
                if (lib.EditingBy != def.Name) return PipeResponse.Fail($"'{def.Name}' isn't editing the library.");
                var error = _ops.TryStart(def.Name, OperationKinds.LibraryDone);
                return error is null ? PipeResponse.Done("Finishing the library edit.") : PipeResponse.Fail(error);
            }
        }
    }

    // ── Starting on demand and shutting down when idle ──

    private PipeResponse OnDemand(PipeRequest req)
    {
        var (def, fail) = User(req, allowSession: true);
        if (def is null) return fail!;
        bool isSession = IsSession(def);
        if (isSession && req.Enabled == true)
            return PipeResponse.Fail("Wake-on-LAN is only available for light VMs.");
        var cur = _auto.OnDemand().GetValueOrDefault(def.Name) ?? new OnDemandSetting();
        var next = new OnDemandSetting { Wake = isSession ? false : (req.Enabled ?? cur.Wake), IdleMinutes = req.IdleMinutes ?? cur.IdleMinutes };
        if (next.IdleMinutes is < 0 or > 1440) return PipeResponse.Fail("The idle time has to be between 0 (never) and 1440 minutes.");
        if (next.IdleMinutes is > 0 and < 5) return PipeResponse.Fail("The idle time has to be at least 5 minutes.");
        try { _auto.SetOnDemand(def.Name, next); }
        catch (Exception ex) { return PipeResponse.Fail("I couldn't save the change: " + ex.Message); }
        Log.Info($"'{def.Name}': start on demand {(next.Wake ? "on" : "off")}, shut down when idle {(next.IdleMinutes > 0 ? $"after {next.IdleMinutes} min" : "never")}.");
        return PipeResponse.Done("Saved.");
    }

    // ── Web panel ──

    private PipeResponse ConfigureWebPanel(PipeRequest req)
    {
        if (_web is null) return PipeResponse.Fail("The web panel isn't available.");
        var error = _web.Configure(req.Enabled, req.WebPort, req.WebPassword);
        return error is null ? PipeResponse.Done(req.Enabled == false ? "Web panel turned off." : "Web panel saved.") : PipeResponse.Fail(error);
    }

    /// <summary>For the web panel: the same list the app gets.</summary>
    public Task<ListResult> ListForWebAsync() => BuildListAsync();

    /// <summary>For the web panel: start, shut down, restart or force the shutdown of a user.</summary>
    public async Task<PipeResponse> ActionForWebAsync(string action, string name)
    {
        var cmd = action switch
        {
            "start" => Commands.Start,
            "stop" => Commands.Stop,
            "restart" => Commands.Restart,
            "kill" => Commands.Kill,
            _ => null,
        };
        if (cmd is null) return PipeResponse.Fail("Unknown action.");
        Log.Info($"Web panel: {action} '{name}'.");
        return await DispatchAsync(new PipeRequest(cmd, name));
    }

    /// <summary>Fills what this file adds to each user's state.</summary>
    private void FillFeatures(InstanceStatus s, InstanceDef d, Dictionary<string, OnDemandSetting> onDemand)
    {
        s.CpuLimit = d.CpuLimit ?? 100;
        s.CpuPriority = d.CpuPriority ?? "Normal";
        s.Library = d.Library;
        s.Template = d.Template;
        s.Mac = d.Mac;
        s.SnapshotCount = IsSession(d) ? 0 : ReadSnapshots(d).Count;
        if (onDemand.TryGetValue(d.Name, out var od)) { s.OnDemand = !IsSession(d) && od.Wake; s.IdleMinutes = od.IdleMinutes; }
        if (s.State == VmStates.Running)
        {
            s.Stream = Monitor.Stream(d.Name);
            s.GameMode = Monitor.GameMode(d.Name);
            s.IdleStopUtc = Monitor.IdleStopUtc(d.Name, s.IdleMinutes);
        }
    }

    private void FillListFeatures(ListResult result, List<InstanceDef> defs)
    {
        result.Library = ReadLibrary(defs);
        try { result.TemplateCount = Directory.Exists(Path.Combine(settings.StorageRoot, "templates"))
                ? Directory.EnumerateFiles(Path.Combine(settings.StorageRoot, "templates"), "template.json", SearchOption.AllDirectories).Count() : 0; }
        catch { }
        result.WebPanel = _web?.Info();
        result.LibraryOperation = _ops.GetRunning(LibraryKey);
        result.LibraryLastResult = _ops.GetLast(LibraryKey);
    }
}
