using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumenBox.App;

/// <summary>
/// MoonlightWeb (github.com/linckosz/moonlight-web): play on the users from the browser. The user installs it with its
/// installer and it runs in their Windows session (it isn't the service's). Here its state is only read and its commands used.
/// </summary>
static partial class MoonlightWebLocal
{
    public static string ExePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MoonlightWeb", "MoonlightWeb.exe");
    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MoonlightWeb", "MoonlightWeb", "settings.json");

    public static bool Installed => File.Exists(ExePath);

    public static bool Running
    {
        get
        {
            var ps = Process.GetProcessesByName("MoonlightWeb");
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }
    }

    /// <summary>Ports of its configuration (80 and 443 if it can't be read).</summary>
    public static (int Http, int Https) Ports()
    {
        int http = 80, https = 443;
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            if (d.RootElement.TryGetProperty("http_port", out var h) && h.TryGetInt32(out var hv)) http = hv;
            if (d.RootElement.TryGetProperty("https_port", out var s) && s.TryGetInt32(out var sv)) https = sv;
        }
        catch { }
        return (http, https);
    }

    /// <summary>Its page on this PC (from here it signs in as administrator, without a PIN).</summary>
    public static string LocalUrl { get { var p = Ports().Https; return p == 443 ? "https://localhost/" : $"https://localhost:{p}/"; } }

    public static void Start()
    {
        if (!Installed || Running) return;
        Process.Start(new ProcessStartInfo(ExePath, "--autostart") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ExePath)! })?.Dispose();
    }

    /// <summary>
    /// Asks for a new access PIN (each PIN is for one device: the first one to use it becomes trusted).
    /// Returns the PIN, or null and whatever text it gave.
    /// </summary>
    public static async Task<(string? Pin, string Output)> NewPinAsync()
    {
        var psi = new ProcessStartInfo(ExePath, "--new-pin")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ExePath)!,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.T("I couldn’t run MoonlightWeb."));
        var outTask = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(); } catch { } return (null, L.T("MoonlightWeb didn’t respond in time.")); }
        var text = (await outTask).Trim();
        // The PIN line has the word PIN and the number; otherwise, the first group of 4-8 digits alone on its line.
        foreach (var line in text.Split('\n'))
            if (line.Contains("PIN", StringComparison.OrdinalIgnoreCase) && PinRx().Match(line) is { Success: true } m) return (m.Value, text);
        foreach (var line in text.Split('\n'))
            if (LonePinRx().Match(line.Trim()) is { Success: true } m2) return (m2.Value, text);
        return (null, p.ExitCode == 0 ? text : L.T("MoonlightWeb exited with code {0}. {1}", p.ExitCode, text));
    }

    [GeneratedRegex(@"(?<![\d.:])\d{4,8}(?![\d.:])")] private static partial Regex PinRx();
    [GeneratedRegex(@"^\d{4,8}$")] private static partial Regex LonePinRx();
}
