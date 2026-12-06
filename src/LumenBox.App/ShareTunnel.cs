using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumenBox.App;

/// <summary>
/// A Cloudflare quick tunnel (trycloudflare.com) opened by the app: no account, no open ports and through CGNAT. Each time a
/// new address comes out. The tunnel stays open even if the app is closed; when the app opens again it is picked up (pid and
/// address in %LOCALAPPDATA%\LumenBox\&lt;id&gt;.json).
/// It doesn't change the Host header: that way MoonlightWeb treats whoever comes through the tunnel as remote and asks for the PIN.
/// </summary>
sealed partial class CloudTunnel(string id)
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumenBox");
    private string StateFile => Path.Combine(Dir, id + ".json");
    private string LogFile => Path.Combine(Dir, id + ".log");
    public static string ExePath => Path.Combine(AppContext.BaseDirectory, "cloudflared.exe");
    public bool Available => File.Exists(ExePath);

    /// <summary>Every tunnel of the app (the others' cloudflared aren't "someone else's").</summary>
    private static readonly List<CloudTunnel> All = [];
    public CloudTunnel Register() { lock (All) All.Add(this); return this; }

    private sealed record State(int Pid, string? Url, DateTime StartedUtc, int Port);

    /// <summary>The public address if the tunnel is open; null if not.</summary>
    public string? CurrentUrl() => Alive(out var s) ? s.Url : null;

    public DateTime? StartedUtc() => Alive(out var s) ? s.StartedUtc : null;

    /// <summary>Local port it points to (null if closed).</summary>
    public int? Port() => Alive(out var s) ? s.Port : null;

    private bool Alive(out State s)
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
        var mine = new HashSet<int>();
        lock (All) foreach (var t in All) if (t.Alive(out var s)) mine.Add(s.Pid);
        var ps = Process.GetProcessesByName("cloudflared");
        try { return ps.Where(p => !mine.Contains(p.Id)).Select(p => p.Id).ToArray(); }
        finally { foreach (var p in ps) p.Dispose(); }
    }

    public static void StopOthers()
    {
        foreach (var pid in OtherInstances())
            try { using var p = Process.GetProcessById(pid); p.Kill(); p.WaitForExit(5000); } catch { }
    }

    /// <summary>Opens the tunnel to http://127.0.0.1:port and waits for Cloudflare to give the address (up to ~40 s).</summary>
    public async Task<string> StartAsync(int port)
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

    public void Stop()
    {
        if (Alive(out var s))
            try { using var p = Process.GetProcessById(s.Pid); p.Kill(); p.WaitForExit(5000); } catch { }
        try { File.Delete(StateFile); } catch { }
    }

    private string? ReadUrl()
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

    private string LastError()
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

/// <summary>The MoonlightWeb public link (the state file keeps its old name, "tunnel").</summary>
static class ShareTunnel
{
    private static readonly CloudTunnel T = new CloudTunnel("tunnel").Register();
    public static bool Available => T.Available;
    public static string? CurrentUrl() => T.CurrentUrl();
    public static DateTime? StartedUtc() => T.StartedUtc();
    public static Task<string> StartAsync(int port) => T.StartAsync(port);
    public static void Stop() => T.Stop();
    public static int[] OtherInstances() { _ = WebPanelTunnel.Available; return CloudTunnel.OtherInstances(); }
    public static void StopOthers() { _ = WebPanelTunnel.Available; CloudTunnel.StopOthers(); }
}

/// <summary>The web panel's public link.</summary>
static class WebPanelTunnel
{
    private static readonly CloudTunnel T = new CloudTunnel("webpanel-tunnel").Register();
    public static bool Available => T.Available;
    public static string? CurrentUrl() => T.CurrentUrl();
    public static int? Port() => T.Port();
    public static Task<string> StartAsync(int port) => T.StartAsync(port);
    public static void Stop() => T.Stop();
}
