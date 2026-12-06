using System.Security.Principal;
using System.Text.Json;

namespace LumenBox.Service;

/// <summary>
/// Service configuration.
///   Installed: %ProgramData%\LumenBox\service.json (written by tools\Install-App.ps1; only administrators can change it).
///   Console mode without service.json: looks for LumenBox\LumenBox.psm1 going up from the exe folder.
/// </summary>
sealed class Settings
{
    public required string ModulePath { get; init; }
    public required string StorageRoot { get; init; }
    /// <summary>SIDs of users (besides SYSTEM and Administrators) who can talk to the service.</summary>
    public required List<string> AllowedSids { get; init; }

    public string ScriptsDir => AppContext.BaseDirectory;

    public static string ServiceJsonPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LumenBox", "service.json");

    private sealed class FileModel
    {
        public string? ModulePath { get; set; }
        public string? StorageRoot { get; set; }
        public List<string>? AllowedSids { get; set; }
    }

    public static Settings Load(bool console)
    {
        FileModel file = new();
        if (File.Exists(ServiceJsonPath))
            file = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(ServiceJsonPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

        var module = file.ModulePath;
        if (string.IsNullOrWhiteSpace(module)) module = FindModule();
        if (module is null || !File.Exists(module))
            throw new InvalidOperationException($"Can't find the LumenBox.psm1 module (ModulePath='{module}'). Check {ServiceJsonPath}.");

        var sids = new List<string>(file.AllowedSids ?? []);
        if (console)
        {
            var me = WindowsIdentity.GetCurrent().User?.Value;
            if (me is not null && !sids.Contains(me)) sids.Add(me);
        }

        return new Settings
        {
            ModulePath = Path.GetFullPath(module),
            StorageRoot = string.IsNullOrWhiteSpace(file.StorageRoot) ? ReadModuleStorageRoot(module) : file.StorageRoot!,
            AllowedSids = sids,
        };
    }

    private static string? FindModule()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (; dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "LumenBox", "LumenBox.psm1");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>StorageRoot of the module's config.json, or C:\LumenBox (the module's default).</summary>
    private static string ReadModuleStorageRoot(string modulePath)
    {
        try
        {
            var cfg = Path.Combine(Path.GetDirectoryName(modulePath)!, "config.json");
            if (File.Exists(cfg))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(cfg));
                if (d.RootElement.TryGetProperty("StorageRoot", out var s) && s.GetString() is { Length: > 0 } v) return v;
            }
        }
        catch { }
        return Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "LumenBox");
    }
}
