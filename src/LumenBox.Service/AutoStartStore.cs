using System.Text;
using System.Text.Json;

namespace LumenBox.Service;

/// <summary>
/// App settings per user, in &lt;StorageRoot&gt;\app-settings.json:
/// { "autoStart": ["test1", ...], "displayNames": { "test1": "Ana's PC" } }.
/// - onDemand: { "test1": { "wake": true, "idleMinutes": 30 } }: starting on demand and shutting down when idle.
/// - autoStart: the ones that start by themselves when the PC turns on (in the order they were marked; that is the start order).
/// - displayNames: the visible name of each user (the internal one doesn't change).
/// </summary>
sealed class AutoStartStore(string storageRoot)
{
    private readonly object _gate = new();
    private string FilePath => Path.Combine(storageRoot, "app-settings.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed class FileModel
    {
        public List<string>? AutoStart { get; set; }
        public Dictionary<string, string>? DisplayNames { get; set; }
        public Dictionary<string, OnDemandSetting>? OnDemand { get; set; }
    }

    public List<string> Load()
    {
        lock (_gate) return Read().AutoStart ?? [];
    }

    public bool Contains(string name) => Load().Contains(name, StringComparer.OrdinalIgnoreCase);

    public void Set(string name, bool enabled)
    {
        lock (_gate)
        {
            var m = Read();
            var list = m.AutoStart ?? [];
            list.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (enabled) list.Add(name);
            m.AutoStart = list;
            Write(m);
        }
    }

    public Dictionary<string, string> DisplayNames()
    {
        lock (_gate) return new(Read().DisplayNames ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Sets (or removes, with null) a user's visible name.</summary>
    public void SetDisplayName(string name, string? displayName)
    {
        lock (_gate)
        {
            var m = Read();
            var d = new Dictionary<string, string>(m.DisplayNames ?? [], StringComparer.OrdinalIgnoreCase);
            if (displayName is null) d.Remove(name); else d[name] = displayName;
            m.DisplayNames = d.Count > 0 ? d : null;
            Write(m);
        }
    }

    /// <summary>Starting on demand and shutting down when idle, per user.</summary>
    public Dictionary<string, OnDemandSetting> OnDemand()
    {
        lock (_gate) return new(Read().OnDemand ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public void SetOnDemand(string name, OnDemandSetting? value)
    {
        lock (_gate)
        {
            var m = Read();
            var d = new Dictionary<string, OnDemandSetting>(m.OnDemand ?? [], StringComparer.OrdinalIgnoreCase);
            if (value is null || (!value.Wake && value.IdleMinutes <= 0)) d.Remove(name); else d[name] = value;
            m.OnDemand = d.Count > 0 ? d : null;
            Write(m);
        }
    }

    private void Write(FileModel m)
    {
        Directory.CreateDirectory(storageRoot);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(m, Json), new UTF8Encoding(false));
        File.Move(tmp, FilePath, overwrite: true);
    }

    private FileModel Read()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception ex) { Log.Warn($"I couldn't read {FilePath}: {ex.Message}"); }
        return new();
    }
}

/// <summary>Wake: Moonlight's Wake-on-LAN starts it. IdleMinutes: it shuts down after that long with nobody playing (0 = never).</summary>
sealed class OnDemandSetting
{
    public bool Wake { get; set; }
    public int IdleMinutes { get; set; }
}
