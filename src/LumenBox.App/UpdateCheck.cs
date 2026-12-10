using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LumenBox.App;

/// <summary>
/// Asks GitHub for the latest release of LumenBox and says whether it is newer than this one.
/// Nothing is downloaded or installed: the app only shows where to get it.
/// Settings in %APPDATA%\LumenBox\updates.json (turned off, last version reported).
/// </summary>
public static class UpdateCheck
{
    public const string ReleasesPage = "https://github.com/LumenBoxApp/LumenBox/releases/latest";
    private const string Api = "https://api.github.com/repos/LumenBoxApp/LumenBox/releases/latest";

    public sealed record Release(Version Version, string Tag, string Url);

    private sealed class Settings
    {
        public bool Disabled { get; set; }
        public string? Notified { get; set; }
    }

    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LumenBox", "updates.json");

    /// <summary>This app's version (Major.Minor.Build). Before Http: static fields start in the order they are written.</summary>
    public static Version Current { get; } = Normalize(typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"LumenBox/{Format(Current)}");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public static string Format(Version v) => v.ToString(3);

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new();
    }

    private static void Save(Settings s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s));
        }
        catch { }
    }

    public static bool Enabled
    {
        get => !Load().Disabled;
        set { var s = Load(); s.Disabled = !value; Save(s); }
    }

    /// <summary>True the first time a version is reported (to show the tray notice only once).</summary>
    public static bool MarkNotified(Release r)
    {
        var s = Load();
        if (s.Notified == r.Tag) return false;
        s.Notified = r.Tag;
        Save(s);
        return true;
    }

    /// <summary>The latest release if it is newer than this app; null if not, if turned off, or on any error.</summary>
    public static async Task<Release?> CheckAsync()
    {
        if (!Enabled) return null;
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(Api));
            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
            if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!TryParse(tag, out var v) || v <= Current) return null;
            var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            // Only a page of this repository is opened.
            if (url is null || !url.StartsWith("https://github.com/LumenBoxApp/LumenBox/", StringComparison.OrdinalIgnoreCase)) url = ReleasesPage;
            return new Release(v, tag, url);
        }
        catch { return null; }
    }

    /// <summary>"v1.0.1" or "1.0.1" (anything after a '-' or '+' makes it not a final version).</summary>
    public static bool TryParse(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        var t = tag.Trim().TrimStart('v', 'V');
        if (t.IndexOfAny(['-', '+']) >= 0) return false;
        if (!Version.TryParse(t.Contains('.') ? t : t + ".0", out var v)) return false;
        version = Normalize(v);
        return true;
    }
}
