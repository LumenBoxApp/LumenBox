using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumenBox.App;

/// <summary>
/// Shares MoonlightWeb over the internet with a Cloudflare quick tunnel (trycloudflare.com): no account, no open ports and
/// through CGNAT. Each time a new address comes out. The tunnel stays open even if the app is closed; when the app opens again
/// it is picked up (pid and address in %LOCALAPPDATA%\LumenBox\tunnel.json).
/// It doesn't change the Host header: that way MoonlightWeb treats whoever comes through the tunnel as remote and asks for the PIN.
/// </summary>
static partial class ShareTunnel
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumenBox");
    private static string StateFile => Path.Combine(Dir, "tunnel.json");
    private static string LogFile => Path.Combine(Dir, "tunnel.log");
    public static string ExePath => Path.Combine(AppContext.BaseDirectory, "cloudflared.exe");
    public static bool Available => File.Exists(ExePath);

    private sealed record State(int Pid, string? Url, DateTime StartedUtc, int Port);

    /// <summary>The public address if the app's tunnel is open; null if not.</summary>
    public static string? CurrentUrl() => Alive(out var s) ? s.Url : null;

    public static DateTime? StartedUtc() => Alive(out var s) ? s.StartedUtc : null;

    private static bool Alive(out State s)
    {
        s = null!;
        try
        {
            if (!File.Exists(StateFile)) return false;
            s = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile))!;
            using var p = Process.GetProcessById(s.Pid);
            return !p.HasExited && p.ProcessName.Equals("cloudflared", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Other running cloudflared that aren't the app's (for example, one launched by hand).</summary>
    public static int[] OtherInstances()
    {
        Alive(out var mine);
        var ps = Process.GetProcessesByName("cloudflared");
        try { return ps.Where(p => mine is null || p.Id != mine.Pid).Select(p => p.Id).ToArray(); }
        finally { foreach (var p in ps) p.Dispose(); }
    }

    public static void StopOthers()
    {
        foreach (var id in OtherInstances())
            try { using var p = Process.GetProcessById(id); p.Kill(); p.WaitForExit(5000); } catch { }
    }

    /// <summary>Opens the tunnel to http://127.0.0.1:port and waits for Cloudflare to give the address (up to ~40 s).</summary>
    public static async Task<string> StartAsync(int port)
    {
        if (CurrentUrl() is { } already) return already;
        if (!Available) throw new InvalidOperationException(L.T("cloudflared.exe is missing next to the app (reinstall LumenBox)."));
        Directory.CreateDirectory(Dir);
        try { File.Delete(LogFile); } catch { }
        var psi = new ProcessStartInfo(ExePath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir,
        };
        foreach (var a in new[] { "tunnel", "--no-autoupdate", "--logfile", LogFile, "--url", $"http://127.0.0.1:{port}" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.T("I couldn’t start cloudflared."));
        var state = new State(p.Id, null, DateTime.UtcNow, port);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state));

        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(500);
            if (p.HasExited) throw new InvalidOperationException(L.T("cloudflared closed (code {0}). {1}", p.ExitCode, LastError()));
            if (ReadUrl() is { } url)
            {
                File.WriteAllText(StateFile, JsonSerializer.Serialize(state with { Url = url }));
                return url;
            }
        }
        try { p.Kill(); } catch { }
        throw new InvalidOperationException(L.T("Cloudflare didn’t give an address within 40 s. ") + LastError());
    }

    public static void Stop()
    {
        if (Alive(out var s))
            try { using var p = Process.GetProcessById(s.Pid); p.Kill(); p.WaitForExit(5000); } catch { }
        try { File.Delete(StateFile); } catch { }
    }

    private static string? ReadUrl()
    {
        try
        {
            using var fs = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            var m = UrlRx().Match(r.ReadToEnd());
            return m.Success ? m.Value : null;
        }
        catch { return null; }
    }

    private static string LastError()
    {
        try
        {
            using var fs = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            var err = r.ReadToEnd().Split('\n').LastOrDefault(l => l.Contains(" ERR ") || l.Contains("\"level\":\"error\""));
            return err is null ? "" : L.T("Last error: ") + err.Trim();
        }
        catch { return ""; }
    }

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com")] private static partial Regex UrlRx();
}
