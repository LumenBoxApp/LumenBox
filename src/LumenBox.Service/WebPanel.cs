using System.Collections.Concurrent;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Web panel: see the users and start, shut down or restart them from the phone's browser.
///  - At home: http://&lt;PC address&gt;:&lt;port&gt; (the firewall only lets in the local network).
///  - From outside: the app opens a Cloudflare quick tunnel to http://127.0.0.1:&lt;port&gt; (temporary https address).
/// Always with a password (PBKDF2 in &lt;StorageRoot&gt;\webpanel.json); the session is an HttpOnly, SameSite=Strict cookie
/// and the actions also need the X-LB header (another site can't send it). Too many wrong passwords → wait.
/// </summary>
sealed class WebPanel(Settings settings, ServiceCore core)
{
    public const int DefaultPort = 47200;
    private const string FirewallRule = "LumenBox web panel";
    private static readonly TimeSpan SessionLife = TimeSpan.FromDays(7);

    private readonly object _gate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Config _cfg = new();
    private string? _error;
    private readonly ConcurrentDictionary<string, DateTime> _sessions = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _fails = new();
    // One login at a time: the limit check and the recorded failure must not be overtaken by a parallel request.
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private static readonly HttpClient Thumbs = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly ConcurrentDictionary<string, Catalog> Catalogs = new(StringComparer.OrdinalIgnoreCase);

    private static Catalog GetCatalog(string code) => Catalogs.GetOrAdd(L.Normalize(code), c => new Catalog(c));

    private sealed class Config
    {
        public bool Enabled { get; set; }
        public int Port { get; set; } = DefaultPort;
        public string? Salt { get; set; }
        public string? Hash { get; set; }
    }

    private string FilePath => Path.Combine(settings.StorageRoot, "webpanel.json");

    public void Start()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                RestrictToAdmins(FilePath);
                _cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Protocol.Json) ?? new();
            }
        }
        catch (Exception ex) { Log.Warn("I couldn't read the web panel settings: " + ex.Message); }
        if (_cfg.Enabled && _cfg.Hash is not null) Listen();
    }

    public WebPanelInfo Info()
    {
        var info = new WebPanelInfo { Enabled = _cfg.Enabled, Port = _cfg.Port, HasPassword = _cfg.Hash is not null, Error = _error };
        if (_cfg.Enabled && _listener is not null)
            info.Urls = NetProbe.HostLanAddresses().Select(a => $"http://{a}:{_cfg.Port}").ToList();
        return info;
    }

    /// <summary>Turns it on or off, changes the port or the password. Null if it went well, or the reason.</summary>
    public string? Configure(bool? enabled, int? port, string? password)
    {
        lock (_gate)
        {
            var next = new Config { Enabled = enabled ?? _cfg.Enabled, Port = port ?? _cfg.Port, Salt = _cfg.Salt, Hash = _cfg.Hash };
            if (next.Port is < 1030 or > 49100) return "The port has to be between 1030 and 49100.";
            if (InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Port is int p && Math.Abs(p - next.Port) < 30) is { } other)
                return $"Clashes with the ports of '{other.Name}' ({other.Port}): leave a gap of at least 30.";
            if (Math.Abs(next.Port - 47989) < 30) return "Clashes with the PC's own Sunshine (47989): leave a gap of at least 30.";
            if (!string.IsNullOrEmpty(password))
            {
                if (password.Length < 8) return "The password has to have at least 8 characters.";
                var salt = RandomNumberGenerator.GetBytes(16);
                next.Salt = Convert.ToBase64String(salt);
                next.Hash = Convert.ToBase64String(Hash(password, salt));
                _sessions.Clear();   // a new password closes the open sessions
            }
            if (next.Enabled && next.Hash is null) return "Choose a password for the web panel.";
            try
            {
                Directory.CreateDirectory(settings.StorageRoot);
                var tmp = FilePath + ".tmp";
                WriteAdminOnlyFile(tmp, JsonSerializer.Serialize(next, Protocol.Json));
                File.Move(tmp, FilePath, overwrite: true);
                RestrictToAdmins(FilePath);
            }
            catch (Exception ex) { return "I couldn't save the settings: " + ex.Message; }
            bool restart = next.Port != _cfg.Port || next.Enabled != _cfg.Enabled;
            _cfg = next;
            if (restart || (_cfg.Enabled && _listener is null))
            {
                StopListening();
                if (_cfg.Enabled) Listen();
            }
            Log.Info(_cfg.Enabled ? $"Web panel on, port {_cfg.Port}." : "Web panel off.");
            return _cfg.Enabled && _error is not null ? _error : null;
        }
    }

    private static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 200_000, HashAlgorithmName.SHA256, 32);

    private void Listen()
    {
        _error = null;
        HttpListener? l = null;
        try
        {
            l = new HttpListener();
            l.Prefixes.Add($"http://+:{_cfg.Port}/");
            l.Start();
            _listener = l;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => LoopAsync(l, ct));
            SetFirewall(_cfg.Port);
        }
        catch (Exception ex)
        {
            try { l?.Close(); } catch { }
            _listener = null;
            _error = $"I couldn't open the web panel on port {_cfg.Port}: {ex.Message}";
            Log.Warn(_error);
        }
    }

    private void StopListening(bool removeFirewall = true)
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        try { _listener?.Close(); } catch { }
        _listener = null;
        if (removeFirewall) RemoveFirewall();
    }

    /// <summary>Stops the HTTP listener cleanly when the service shuts down (keeps the saved firewall rule intact).</summary>
    public void StopForShutdown()
    {
        lock (_gate) StopListening(removeFirewall: false);
    }

    private static FileSecurity BuildAdminOnlyFileSecurity()
    {
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    private static void WriteAdminOnlyFile(string path, string content)
    {
        using var fs = FileSystemAclExtensions.Create(new FileInfo(path), FileMode.Create, FileSystemRights.Write | FileSystemRights.Read,
            FileShare.None, 4096, FileOptions.None, BuildAdminOnlyFileSecurity());
        fs.Write(new UTF8Encoding(false).GetBytes(content));
    }

    private static void RestrictToAdmins(string path) =>
        new FileInfo(path).SetAccessControl(BuildAdminOnlyFileSecurity());

    private static void SetFirewall(int port)
    {
        RemoveFirewall();
        var code = UsageMonitor.RunNetsh($"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP localport={port} remoteip=localsubnet profile=any");
        if (code != 0) Log.Warn($"I couldn't create the firewall rule for the web panel (netsh {code}).");
    }

    private static void RemoveFirewall() => UsageMonitor.RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");

    private async Task LoopAsync(HttpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await l.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx); }
                catch (Exception ex)
                {
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                    Log.Warn("Web panel: " + ex.Message);
                }
            });
        }
    }

    // ── Requests ──

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["X-Frame-Options"] = "DENY";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers["Cache-Control"] = "no-store";
        var path = req.Url?.AbsolutePath ?? "/";
        var cat = GetCatalog(PickLanguage(req));

        switch (path)
        {
            case "/":
                res.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' blob:; style-src 'self'; script-src 'self'; frame-ancestors 'none'";
                await SendAsync(res, 200, "text/html; charset=utf-8", WebPanelAssets.Page(cat));
                return;
            case "/app.js":
                await SendAsync(res, 200, "text/javascript; charset=utf-8", WebPanelAssets.Script);
                return;
            case "/app.css":
                await SendAsync(res, 200, "text/css; charset=utf-8", WebPanelAssets.Style);
                return;
            case "/api/login":
                await LoginAsync(ctx, cat);
                return;
        }

        if (!Authenticated(req)) { await JsonAsync(res, 401, new { error = cat.T("Sign in again.") }); return; }
        switch (path)
        {
            case "/api/logout":
                if (req.HttpMethod != "POST" || req.Headers["X-LB"] != "1") { await JsonAsync(res, 400, new { error = "bad request" }); return; }
                if (req.Cookies["lb"]?.Value is { } tok) _sessions.TryRemove(tok, out _);
                res.Headers.Add("Set-Cookie", "lb=; Path=/; Max-Age=0; HttpOnly; SameSite=Strict");
                await JsonAsync(res, 200, new { ok = true });
                return;
            case "/api/state":
                await JsonAsync(res, 200, await StateAsync(cat));
                return;
            case "/api/action":
                await ActionAsync(ctx, cat);
                return;
            case "/api/thumb":
                await ThumbAsync(ctx);
                return;
        }
        await SendAsync(res, 404, "text/plain; charset=utf-8", "not found");
    }

    private static string PickLanguage(HttpListenerRequest req)
    {
        var q = req.QueryString["lang"];
        if (!string.IsNullOrEmpty(q)) return L.Normalize(q);
        if (req.Cookies["lang"]?.Value is { Length: > 0 } c) return L.Normalize(c);
        foreach (var part in (req.Headers["Accept-Language"] ?? "").Split(','))
        {
            var code = part.Split(';')[0].Trim();
            if (code.Length >= 2 && L.Languages.Any(l => l.Code == code[..2].ToLowerInvariant())) return code[..2].ToLowerInvariant();
        }
        return "en";
    }

    /// <summary>Who is asking: through the tunnel it arrives from 127.0.0.1 with Cloudflare's header of the real address.</summary>
    private static string ClientKey(HttpListenerRequest req)
    {
        var ip = req.RemoteEndPoint?.Address;
        if (ip is not null && IPAddress.IsLoopback(ip) && req.Headers["CF-Connecting-IP"] is { Length: > 0 } cf) return "cf:" + cf;
        return ip?.ToString() ?? "?";
    }

    private static bool ViaHttps(HttpListenerRequest req) =>
        (req.Headers["X-Forwarded-Proto"] ?? "").Equals("https", StringComparison.OrdinalIgnoreCase)
        || (req.Headers["Cf-Visitor"] ?? "").Contains("https", StringComparison.OrdinalIgnoreCase);

    private bool Authenticated(HttpListenerRequest req)
    {
        var tok = req.Cookies["lb"]?.Value;
        if (tok is null || !_sessions.TryGetValue(tok, out var exp)) return false;
        if (exp < DateTime.UtcNow) { _sessions.TryRemove(tok, out _); return false; }
        return true;
    }

    /// <summary>The API's bodies are tiny JSON objects: never more than 2 KB is read (null if it is bigger).</summary>
    private static async Task<JsonDocument?> ReadSmallJsonAsync(HttpListenerRequest req)
    {
        const int MaxBody = 2048;
        if (req.ContentLength64 >= MaxBody) return null;   // -1: chunked (no length); still read at most MaxBody
        var buf = new byte[MaxBody];
        int len = 0, n;
        while (len < MaxBody && (n = await req.InputStream.ReadAsync(buf.AsMemory(len, MaxBody - len))) > 0) len += n;
        return len < MaxBody ? JsonDocument.Parse(buf.AsMemory(0, len)) : null;
    }

    private async Task LoginAsync(HttpListenerContext ctx, Catalog cat)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        if (req.HttpMethod != "POST" || req.Headers["X-LB"] != "1") { await JsonAsync(res, 400, new { error = "bad request" }); return; }
        var who = ClientKey(req);
        string? password = null;
        try
        {
            if (await ReadSmallJsonAsync(req) is { } doc)
                using (doc) password = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() : null;
        }
        catch { }
        bool ok = false, limited = false;
        await _loginGate.WaitAsync();
        try
        {
            var now = DateTime.UtcNow;
            // At most 5 wrong passwords in 5 minutes per address, and 20 in all from the internet (the public link).
            // Home addresses don't count in that total: someone with the link can't lock the owner out at home.
            int Recent(string key)
            {
                var q = _fails.GetOrAdd(key, _ => new Queue<DateTime>());
                lock (q) { while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(5)) q.Dequeue(); return q.Count; }
            }
            void Fail(string key) { var q = _fails.GetOrAdd(key, _ => new Queue<DateTime>()); lock (q) q.Enqueue(now); }
            // Prune expired failure buckets so remote probes cannot grow _fails unboundedly.
            if (_fails.Count > 100)
            {
                foreach (var (k, q) in _fails)
                {
                    bool empty;
                    lock (q) { while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(5)) q.Dequeue(); empty = q.Count == 0; }
                    if (empty) _fails.TryRemove(k, out _);
                }
            }
            bool remote = who.StartsWith("cf:", StringComparison.Ordinal);
            limited = Recent(who) >= 5 || (remote && Recent("*") >= 20);
            var cfg = _cfg;
            if (!limited && password is not null && cfg.Hash is not null && cfg.Salt is not null)
                ok = CryptographicOperations.FixedTimeEquals(Hash(password, Convert.FromBase64String(cfg.Salt)), Convert.FromBase64String(cfg.Hash));
            if (!limited && !ok) { Fail(who); if (remote) Fail("*"); }
        }
        finally { _loginGate.Release(); }
        if (limited)
        {
            await JsonAsync(res, 429, new { error = cat.T("Too many wrong passwords. Try again in a few minutes.") });
            return;
        }
        if (!ok)
        {
            Log.Warn($"Web panel: wrong password from {who}.");
            await JsonAsync(res, 403, new { error = cat.T("Wrong password.") });
            return;
        }
        var signedIn = DateTime.UtcNow;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        foreach (var (k, exp) in _sessions) if (exp < signedIn) _sessions.TryRemove(k, out _);
        _sessions[token] = signedIn + SessionLife;
        res.Headers.Add("Set-Cookie", $"lb={token}; Path=/; Max-Age={(int)SessionLife.TotalSeconds}; HttpOnly; SameSite=Strict{(ViaHttps(req) ? "; Secure" : "")}");
        Log.Info($"Web panel: signed in from {who}.");
        await JsonAsync(res, 200, new { ok = true });
    }

    private async Task<object> StateAsync(Catalog cat)
    {
        var list = await core.ListForWebAsync();
        string? Tr(string? s) => s is null ? null : cat.Translate(s);
        return new
        {
            users = list.Instances.Where(i => !i.Placeholder || i.Operation is not null).Select(i => new
            {
                name = i.Name,
                display = i.DisplayName ?? i.Name,
                backend = i.Backend,
                state = i.State,
                ready = i.Sunshine == SunshineStates.Listening,
                op = i.Operation is null ? null : cat.T(OperationLabel(i.Operation.Kind)),
                last = i.LastResult is null ? null : new { ok = i.LastResult.Ok, message = Tr(i.LastResult.Message), at = i.LastResult.FinishedUtc },
                error = Tr(i.Error),
                cpu = i.CpuPercent,
                gpu = i.GpuPercent,
                ramMB = i.RamUsedMB,
                memoryGB = i.MemoryGB,
                port = i.Port,
                stream = i.Stream,
                idleStop = i.IdleStopUtc,
            }),
            hosts = list.HostAddresses,
            time = list.TimeUtc,
        };
    }

    private static string OperationLabel(string kind) => kind switch
    {
        OperationKinds.Start => "Starting…",
        OperationKinds.Stop => "Shutting down…",
        OperationKinds.Restart => "Restarting…",
        OperationKinds.Create => "Creating…",
        OperationKinds.Delete => "Deleting…",
        OperationKinds.Update => "Updating…",
        OperationKinds.Snapshot => "Taking a snapshot…",
        OperationKinds.SnapshotRestore => "Going back to a snapshot…",
        OperationKinds.Backup => "Backing up…",
        OperationKinds.Template => "Saving the template…",
        _ => "Working…",
    };

    private async Task ActionAsync(HttpListenerContext ctx, Catalog cat)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        if (req.HttpMethod != "POST" || req.Headers["X-LB"] != "1") { await JsonAsync(res, 400, new { error = "bad request" }); return; }
        string? name = null, action = null;
        try
        {
            using var doc = await ReadSmallJsonAsync(req);
            if (doc is not null)
            {
                name = doc.RootElement.GetProperty("name").GetString();
                action = doc.RootElement.GetProperty("action").GetString();
            }
        }
        catch { }
        if (name is null || action is null) { await JsonAsync(res, 400, new { error = "bad request" }); return; }
        var resp = await core.ActionForWebAsync(action, name);
        await JsonAsync(res, resp.Ok ? 200 : 409, resp.Ok ? new { ok = true, message = cat.Translate(resp.Message) } : new { ok = false, message = cat.Translate(resp.Error) });
    }

    /// <summary>The user's screen (its LumenShot), small.</summary>
    private async Task ThumbAsync(HttpListenerContext ctx)
    {
        var name = ctx.Request.QueryString["name"]?.ToLowerInvariant();
        var def = InstanceStore.IsValidName(name) ? InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name) : null;
        if (def?.Ip is null || !def.Backend.Equals(Backends.Hcs, StringComparison.OrdinalIgnoreCase)
            || HcsProbe.GetState(def.VmId).State != VmStates.Running)
        {
            ctx.Response.StatusCode = 404; ctx.Response.Close(); return;
        }
        try
        {
            var jpg = await Thumbs.GetByteArrayAsync($"http://{def.Ip}:47100/shot?w=480");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "image/jpeg";
            ctx.Response.ContentLength64 = jpg.Length;
            await ctx.Response.OutputStream.WriteAsync(jpg);
            ctx.Response.Close();
        }
        catch { ctx.Response.StatusCode = 503; ctx.Response.Close(); }
    }

    private static Task JsonAsync(HttpListenerResponse res, int status, object body) =>
        SendAsync(res, status, "application/json; charset=utf-8", JsonSerializer.Serialize(body, Protocol.Json));

    private static async Task SendAsync(HttpListenerResponse res, int status, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        res.StatusCode = status;
        res.ContentType = type;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}
