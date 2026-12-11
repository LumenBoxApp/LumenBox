using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumenBox.Service;

/// <summary>Data of an isolated user read from its instance.json (without the passwords).</summary>
sealed record InstanceDef(string Name, string Backend, string? VmId, string? Ip, int? Port, int? MemoryGB, string? Error, int? Cpu = null, int? DiskGB = null,
                          int? GuestVersion = null, string[]? GpuDriverDirs = null, string? WarpIp = null, string? WarpDeviceId = null,
                          string? Mac = null, int? CpuLimit = null, string? CpuPriority = null, bool Library = false, string? Template = null, string? DiskParent = null,
                          string? WindowsUser = null, bool ManagedWindowsUser = false, string? LoopbackIp = null,
                          int? SessionWidth = null, int? SessionHeight = null, int? SessionScale = null, string? RenderAdapter = null);

/// <summary>Sunshine web UI account of a user (the password, decrypted).</summary>
sealed record SunshineLogin(string User, string Password);

static partial class InstanceStore
{
    [GeneratedRegex("^[a-z][a-z0-9-]{1,10}$")]
    private static partial Regex NamePattern();

    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    public static List<InstanceDef> LoadAll(string storageRoot)
    {
        var list = new List<InstanceDef>();
        var root = Path.Combine(storageRoot, "instances");
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.Combine(dir, "instance.json");
            if (!File.Exists(file)) continue;
            list.Add(Read(Path.GetFileName(dir), file));
        }
        return list;
    }

    /// <summary>User and password of the Sunshine web UI (SunshineUser and SunshinePassword in "m:" format). Null if they can't be read.</summary>
    public static SunshineLogin? ReadSunshineLogin(string storageRoot, string name)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(storageRoot, "instances", name, "instance.json")));
            var r = d.RootElement;
            var user = r.TryGetProperty("SunshineUser", out var u) ? u.GetString() : null;
            var pass = r.TryGetProperty("SunshinePassword", out var p) ? p.GetString() : null;
            if (string.IsNullOrEmpty(user) || pass is null) return null;
            var plain = Dpapi.Unprotect(pass);
            return plain is null ? null : new SunshineLogin(user, plain);
        }
        catch { return null; }
    }

    /// <summary>Windows account password of a user (UserPassword in "m:" format, decrypted). Null if it can't be read.</summary>
    public static string? ReadUserPassword(string storageRoot, string name)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(storageRoot, "instances", name, "instance.json")));
            var pass = d.RootElement.TryGetProperty("UserPassword", out var p) ? p.GetString() : null;
            return pass is null ? null : Dpapi.Unprotect(pass);
        }
        catch { return null; }
    }

    private static InstanceDef Read(string dirName, string file)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(file));
            var r = d.RootElement;
            string? Str(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? Int(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            var name = (Str("Name") ?? dirName).ToLowerInvariant();
            // Same as Get-LbBackend: without a Backend field it is a classic Hyper-V VM.
            var backend = Str("Backend") is { Length: > 0 } b ? b : "HyperV";
            string[]? dirs = null;
            if (r.TryGetProperty("GpuDriverDirs", out var g))
            {
                // PowerShell 5.1 ConvertTo-Json writes a one-element array as a bare string.
                if (g.ValueKind == JsonValueKind.Array) dirs = g.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray();
                else if (g.ValueKind == JsonValueKind.String) dirs = [g.GetString()!];
            }
            return new InstanceDef(name, backend, Str("VmId"), Str("Ip"), Int("Port"), Int("MemoryGB"), null, Int("Cpu"), Int("DiskGB"), Int("GuestVersion"), dirs, Str("WarpIp"), Str("WarpDeviceId"),
                                   Str("Mac"), Int("CpuLimit"), Str("CpuPriority"), r.TryGetProperty("Library", out var lib) && lib.ValueKind == JsonValueKind.True, Str("Template"), Str("DiskParent"),
                                   Str("WindowsUser"), r.TryGetProperty("ManagedWindowsUser", out var mu) && mu.ValueKind == JsonValueKind.True, Str("LoopbackIp"),
                                   Int("SessionWidth"), Int("SessionHeight"), Int("SessionScale"), Str("RenderAdapter"));
        }
        catch (Exception ex)
        {
            return new InstanceDef(dirName.ToLowerInvariant(), "", null, null, null, null, "Can't read instance.json: " + ex.Message);
        }
    }
}
