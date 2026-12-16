using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>What the service does: listens on the pipe, gives the real state and launches actions.</summary>
sealed partial class ServiceCore(Settings settings)
{
    private readonly Operations _ops = new(settings);
    private readonly SessionEngine _sessions = new(settings);
    private readonly GamepadIsolator _gamepads = new(settings.StorageRoot);
    private readonly ResourceProbe _probe = new();
    private readonly AutoStartStore _auto = new(settings.StorageRoot);
    private PowerLifecycle? _power;
    private PowerLifecycle Power => _power ??= new PowerLifecycle(settings, _ops, _auto, _sessions);

    private static bool IsSession(InstanceDef d) => d.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase);

    /// <summary>The PC is shutting down: cleanly shuts down every running user.</summary>
    public Task PreshutdownAsync() => Power.ShutdownAsync(null, "PC shutdown");

    public async Task RunAsync(CancellationToken ct)
    {
        Log.Info($"Service running. Module: {settings.ModulePath}. Data: {settings.StorageRoot}. Allowed users: {string.Join(", ", settings.AllowedSids)}.");
        SteamIsolation.SyncSteamSessionsMap(settings.StorageRoot);
        var security = BuildPipeSecurity();
        var poller = Task.Run(() => DiskPollerAsync(ct));
        var pairer = Task.Run(() => new InvitePairer(settings).RunAsync(ct));
        StartFeatures(ct);
        _ = Task.Run(async () =>
        {
            try { await Power.AutoStartAsync(null, ct); }
            catch (Exception ex) { Log.Error("Start with Windows: " + ex); }
        });
        bool first = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream server;
                try
                {
                    // FirstPipeInstance: if another process already created a pipe with this name, it doesn't start (prevents impersonation).
                    var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                    server = NamedPipeServerStreamAcl.Create(Protocol.PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 4096, 4096, security);
                    first = false;
                }
                catch (Exception ex) when (first)
                {
                    throw new InvalidOperationException($"I couldn't create the pipe '{Protocol.PipeName}' (is another LumenBox service running?): {ex.Message}", ex);
                }
                try { await server.WaitForConnectionAsync(ct); }
                catch (OperationCanceledException) { await server.DisposeAsync(); break; }
                _ = Task.Run(() => HandleAsync(server, ct));
            }
            Log.Info("Waiting for the actions in progress (max. 15 s)...");
            await _ops.WaitAllAsync(TimeSpan.FromSeconds(15));
            Log.Info("Service stopped.");
        }
        finally
        {
            _gamepads.ClearAutoPins();
            _web?.StopForShutdown();
            _probe.Dispose();
            _monitor?.Dispose();
        }
    }

    private PipeSecurity BuildPipeSecurity()
    {
        var ps = new PipeSecurity();
        ps.SetAccessRuleProtection(true, false);
        // Nobody from the network.
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in settings.AllowedSids)
        {
            try { ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow)); }
            catch (Exception ex) { Log.Warn($"Invalid SID in the configuration ({sid}): {ex.Message}"); }
        }
        return ps;
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            // 10 s to read the request and another 10 to write the reply; however long the command takes (pairing, ~1 min) is separate.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(cts.Token);
            PipeResponse response;
            if (line is null || line.Length > 16384) response = PipeResponse.Fail("Empty or too large request.");
            else
            {
                PipeRequest? req = null;
                try { req = JsonSerializer.Deserialize<PipeRequest>(line, Protocol.Json); } catch (JsonException) { }
                response = req is null ? PipeResponse.Fail("Invalid request.") : await DispatchAsync(req);
            }
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, Protocol.Json) + "\n");
            using var wcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wcts.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WriteAsync(bytes, wcts.Token);
            await pipe.FlushAsync(wcts.Token);
            pipe.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client left or took too long.
        }
        catch (Exception ex) { Log.Error("Error serving the pipe: " + ex); }
    }

    private async Task<PipeResponse> DispatchAsync(PipeRequest req)
    {
        switch (req.Cmd)
        {
            case Commands.Ping:
                return PipeResponse.Done("pong");
            case Commands.List:
                return new PipeResponse { Ok = true, List = await BuildListAsync() };
            case Commands.Start:
            case Commands.Stop:
            case Commands.Restart:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                var kind = req.Cmd switch { Commands.Start => OperationKinds.Start, Commands.Stop => OperationKinds.Stop, _ => OperationKinds.Restart };
                string? error;
                if (IsSession(def))
                {
                    error = kind switch
                    {
                        OperationKinds.Start => _ops.TryStartNative(name!, kind, (log, ct) => _sessions.StartAsync(def, log, ct)),
                        OperationKinds.Stop => _ops.TryStartNative(name!, kind, (log, ct) => _sessions.StopAsync(def, false, log, ct)),
                        _ => _ops.TryStartNative(name!, kind, (log, ct) => _sessions.RestartAsync(def, log, ct)),
                    };
                }
                else
                {
                    error = _ops.TryStart(name!, kind);
                }
                return error is null ? PipeResponse.Done($"Action '{Operations.Describe(kind)}' running.") : PipeResponse.Fail(error);
            }
            case Commands.Pair:
                return await PairAsync(req);
            case Commands.Create:
                return Create(req);
            case Commands.TestCredentials:
            {
                var (ok, msg) = _sessions.TestCredentials(req.WindowsUser, req.WindowsPassword);
                return ok ? PipeResponse.Done(msg) : PipeResponse.Fail(msg);
            }
            case Commands.Gamepads:
            {
                var list = await Task.Run(() => _gamepads.ListGamepads());
                return PipeResponse.Done(JsonSerializer.Serialize(list, Protocol.Json));
            }
            case Commands.AssignGamepad:
            {
                var active = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in InstanceStore.LoadAll(settings.StorageRoot))
                {
                    if (d.Error is null && IsSession(d))
                    {
                        var st = SessionProbe.GetState(d.WindowsUser);
                        if (st.State == VmStates.Running && st.SessionId is int sid && sid > 0) active[d.Name] = sid;
                    }
                }
                var (ok, msg) = await Task.Run(() => _gamepads.Assign(req.GamepadId, req.GamepadTarget, active));
                return ok ? PipeResponse.Done(msg) : PipeResponse.Fail(msg);
            }
            case Commands.SetDisplay:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (!IsSession(def)) return PipeResponse.Fail("Display settings are only available for Windows user sessions.");
                int? w = req.Width is > 0 ? req.Width : null;
                int? h = req.Height is > 0 ? req.Height : null;
                if ((w is null) != (h is null)) return PipeResponse.Fail("Invalid resolution.");
                if (w is int wi && h is int hi && (wi is < 800 or > 7680 || hi is < 600 or > 4320))
                    return PipeResponse.Fail("Invalid resolution.");
                int? scale = req.Scale is > 0 ? req.Scale : null;
                if (scale is int sc && (sc is < 100 or > 250 || sc % 25 != 0))
                    return PipeResponse.Fail("Invalid display scale.");
                string? adapter = req.RenderAdapter is null
                    ? def.RenderAdapter
                    : (string.IsNullOrWhiteSpace(req.RenderAdapter) ? null : req.RenderAdapter.Trim());
                if (adapter is { Length: > 160 } || (adapter is not null && adapter.Any(char.IsControl)))
                    return PipeResponse.Fail("Invalid render adapter.");
                bool resSame = def.SessionWidth == w && def.SessionHeight == h;
                bool scaleSame = def.SessionScale == scale;
                bool gpuSame = string.Equals(def.RenderAdapter, adapter, StringComparison.OrdinalIgnoreCase);
                if (resSame && scaleSame && gpuSame)
                    return PipeResponse.Fail($"'{name}' already uses those display settings.");
                var err = _ops.TryStartNative(name!, OperationKinds.Display, (log, ct) => _sessions.SetDisplayAsync(def, w, h, scale, adapter, log, ct));
                return err is null ? PipeResponse.Done($"Updating display settings for '{name}'.") : PipeResponse.Fail(err);
            }
            case Commands.ResizeSession:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                int w = req.Width ?? 0, h = req.Height ?? 0;
                if (w is < 800 or > 7680 || h is < 600 or > 4320) return PipeResponse.Fail("Invalid resolution.");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var (ok, msg) = await _sessions.ResizeLiveAsync(name!, w, h, cts.Token);
                return ok ? PipeResponse.Done(msg) : PipeResponse.Fail(msg);
            }
            case Commands.Clients:
            case Commands.UnpairClient:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                var ip = IsSession(def) ? "127.0.0.1" : def.Ip;
                if (string.IsNullOrEmpty(ip) || def.Port is not int port) return PipeResponse.Fail("No Sunshine address available.");
                var login = InstanceStore.ReadSunshineLogin(settings.StorageRoot, name!);
                if (login is null) return PipeResponse.Fail("Could not read Sunshine credentials.");
                if (!await NetProbe.TcpOpenAsync(ip, port, 800)) return PipeResponse.Fail($"'{name}' is off or Sunshine is not responding.");
                using var api = new SunshineApi(ip, port, login);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                if (req.Cmd == Commands.Clients)
                {
                    var clients = await api.ListClientsAsync(cts.Token);
                    return PipeResponse.Done(JsonSerializer.Serialize(clients, Protocol.Json));
                }
                if (string.IsNullOrWhiteSpace(req.ClientUuid)) return PipeResponse.Fail("Missing device UUID.");
                bool ok = await api.UnpairByUuidAsync(req.ClientUuid.Trim(), cts.Token);
                return ok ? PipeResponse.Done("Device unpaired from Sunshine.") : PipeResponse.Fail("Could not unpair that device.");
            }
            case Commands.SunshineWeb:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                var login = InstanceStore.ReadSunshineLogin(settings.StorageRoot, name!);
                if (login is null) return PipeResponse.Fail("Could not read Sunshine credentials.");
                // The web UI listens on the base port + 1 (Sunshine's default layout), on the VM's IP or on this PC for Windows users.
                var host = IsSession(def) ? "localhost" : def.Ip;
                string? url = !string.IsNullOrEmpty(host) && def.Port is int webBase ? $"https://{host}:{webBase + 1}/" : null;
                Log.Info($"'{name}': Sunshine web UI account shown in the app.");
                return PipeResponse.Done(JsonSerializer.Serialize(new SunshineWebInfo { Url = url, User = login.User, Password = login.Password }, Protocol.Json));
            }
            case Commands.Move:
                return Move(req);
            case Commands.Resize:
                return Resize(req);
            case Commands.SetPort:
                return SetPort(req);
            case Commands.Optimize:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Freeing RAM is only available for light VMs.");
                if (HcsProbe.GetState(def.VmId).State != VmStates.Running) return PipeResponse.Fail($"'{name}' is off: it uses no RAM.");
                var error = _ops.TryStart(name!, OperationKinds.Optimize);
                return error is null ? PipeResponse.Done($"Freeing the RAM of '{name}'.") : PipeResponse.Fail(error);
            }
            case Commands.Kill:
                return await ForceStopAsync(req);
            case Commands.SetResources:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Changing RAM and CPUs is only available for light VMs.");
                int mem = req.MemoryGB ?? 0, cpu = req.Cpu ?? 0;
                if (mem is < MinMemoryGB or > MaxMemoryGB) return PipeResponse.Fail($"RAM has to be between {MinMemoryGB} and {MaxMemoryGB} GB.");
                var maxCpu = Math.Min(MaxCpu, Environment.ProcessorCount);
                if (cpu < MinCpu || cpu > maxCpu) return PipeResponse.Fail($"CPUs have to be between {MinCpu} and {maxCpu}.");
                if (mem == def.MemoryGB && cpu == def.Cpu) return PipeResponse.Fail($"'{name}' already has {mem} GB and {cpu} CPUs.");
                var error = _ops.TryStart(name!, OperationKinds.Resources, ["-MemoryGB", mem.ToString(), "-Cpu", cpu.ToString()]);
                return error is null ? PipeResponse.Done($"Changing the RAM and CPUs of '{name}'.") : PipeResponse.Fail(error);
            }
            case Commands.Delete:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                var error = IsSession(def)
                    ? _ops.TryStartNative(name!, OperationKinds.Delete, (log, ct) => _sessions.DeleteAsync(def, log, ct))
                    : _ops.TryStart(name!, OperationKinds.Delete);
                if (error is null)
                {
                    TrySetAutoStart(name!, false);
                    try { _auto.SetDisplayName(name!, null); } catch (Exception ex) { Log.Warn($"I couldn't remove the name of '{name}': {ex.Message}"); }
                    try { _auto.SetOnDemand(name!, null); } catch { }
                }
                return error is null ? PipeResponse.Done($"Deleting '{name}'.") : PipeResponse.Fail(error);
            }
            case Commands.SetAutoStart:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (req.Enabled is not bool on) return PipeResponse.Fail("Missing whether to turn it on or not.");
                if (on && !def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase) && !IsSession(def)) return PipeResponse.Fail("Start with Windows is only available for light VMs and user sessions.");
                try { _auto.Set(name!, on); }
                catch (Exception ex) { return PipeResponse.Fail("I couldn't save the change: " + ex.Message); }
                Log.Info($"'{name}' {(on ? "will start" : "will no longer start")} with Windows.");
                return PipeResponse.Done(on ? $"'{name}' will start by itself when the PC starts." : $"'{name}' will no longer start by itself.");
            }
            case Commands.Rename:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                if (!InstanceStore.LoadAll(settings.StorageRoot).Any(d => d.Name == name)) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                var shown = string.Join(' ', (req.DisplayName ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (shown.Length > 40) return PipeResponse.Fail("The name can be at most 40 characters.");
                if (shown.Any(char.IsControl)) return PipeResponse.Fail("The name has invalid characters.");
                // Empty or same as the internal one: back to the internal name.
                string? value = shown.Length == 0 || shown.Equals(name, StringComparison.Ordinal) ? null : shown;
                if (value is not null)
                {
                    var names = _auto.DisplayNames();
                    var taken = InstanceStore.LoadAll(settings.StorageRoot).Where(d => d.Name != name)
                        .Any(d => d.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
                               || (names.GetValueOrDefault(d.Name)?.Equals(value, StringComparison.OrdinalIgnoreCase) ?? false));
                    if (taken) return PipeResponse.Fail($"There is already another user called “{value}”.");
                }
                try { _auto.SetDisplayName(name!, value); }
                catch (Exception ex) { return PipeResponse.Fail("I couldn't save the name: " + ex.Message); }
                var renamedDef = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (renamedDef is not null && IsSession(renamedDef)) _sessions.SyncSunshineName(name!, value);
                Log.Info(value is null ? $"'{name}' is shown with its internal name again." : $"'{name}' is now called “{value}”.");
                return PipeResponse.Done(value is null ? $"It is called “{name}” again." : $"It is now called “{value}”.");
            }
            case Commands.Simulate:
                return Simulate(req);
            case Commands.Rescue:
                return await RescueAsync(req);
            case Commands.RescueKey:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Rescue mode is only available for light VMs.");
                try { return PipeResponse.Done(RescueKeyFor(name!)); }
                catch (Exception ex) { return PipeResponse.Fail("I couldn't read or create the rescue mode key: " + ex.Message); }
            }
            case Commands.Prepare:
                return Prepare(req);
            case Commands.Update:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Update is only available for light VMs.");
                var error = _ops.TryStart(name!, OperationKinds.Update);
                return error is null ? PipeResponse.Done($"Updating '{name}'.") : PipeResponse.Fail(error);
            }
            case Commands.Remote:
            case Commands.RemoteOff:
            {
                var name = req.Name?.Trim().ToLowerInvariant();
                if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
                var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
                if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
                if (def.Error is not null) return PipeResponse.Fail(def.Error);
                if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Playing from outside is only available for light VMs.");
                bool on = req.Cmd == Commands.Remote;
                if (HcsProbe.GetState(def.VmId).State != VmStates.Running) return PipeResponse.Fail($"'{name}' is off: start it first.");
                if (on)
                {
                    // Without its own configuration, it asks the LumenBox broker for a group (no Cloudflare account).
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    var (cfg, cfgError) = await Broker.EnsureConfigAsync(settings.StorageRoot, cts.Token);
                    if (cfg is null) return PipeResponse.Fail(cfgError!);
                }
                else
                {
                    // Out of the group: the user and the friends who paired with it.
                    var invites = InviteStore.Load(settings.StorageRoot, name!);
                    await Broker.LeaveQuietAsync(settings.StorageRoot, invites.Select(i => i.FriendIp).Append(def.WarpIp), $"remove playing from outside on '{name}'");
                    foreach (var i in invites)   // its invitations no longer work to join again
                        await Broker.LeaveTagQuietAsync(settings.StorageRoot, Broker.InviteTag(i.Id), $"remove playing from outside on '{name}'", ban: true);
                }
                var error = _ops.TryStart(name!, on ? OperationKinds.Remote : OperationKinds.RemoteOff);
                return error is null ? PipeResponse.Done(on ? $"Installing Cloudflare WARP inside '{name}'." : $"Removing Cloudflare WARP from '{name}'.") : PipeResponse.Fail(error);
            }
            case Commands.Invite:
                return CreateInvite(req);
            case Commands.InviteRevoke:
                return await RevokeInviteAsync(req);
            case Commands.WarpConfig:
            {
                var org = req.WarpOrganization?.Trim().ToLowerInvariant() ?? "";
                var id = req.WarpClientId?.Trim() ?? "";
                var secret = req.WarpClientSecret?.Trim() ?? "";
                if (!System.Text.RegularExpressions.Regex.IsMatch(org, "^[a-z0-9-]{3,63}$"))
                    return PipeResponse.Fail("The organization is your Zero Trust team name (what comes before .cloudflareaccess.com), lowercase letters, numbers and hyphens only.");
                if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{32}\\.access$"))
                    return PipeResponse.Fail("The service token's Client ID ends in “.access” (32 hexadecimal characters and .access).");
                if (secret.Length < 32 || secret.Any(char.IsWhiteSpace)) return PipeResponse.Fail("The Client Secret doesn't look valid.");
                try { WarpConfig.Save(settings.StorageRoot, org, id, secret); }
                catch (Exception ex) { return PipeResponse.Fail("I couldn't save the configuration: " + ex.Message); }
                Log.Info($"Cloudflare WARP configured (organization {org}).");
                return PipeResponse.Done($"Cloudflare WARP configured (organization {org}).");
            }
            default:
                return await DispatchFeaturesAsync(req) ?? await HandleV12Async(req)
                    ?? PipeResponse.Fail($"Unknown command: '{req.Cmd}'.");
        }
    }

    public const int InviteDays = 7;

    /// <summary>
    /// New invitation for a friend. It replaces the one still unused on that user: that way the service knows which PIN to enter
    /// when a pairing request arrives through WARP.
    /// </summary>
    private PipeResponse CreateInvite(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        var friend = req.Friend?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(friend, @"^[\p{L}\p{N} ._-]{1,24}$"))
            return PipeResponse.Fail("The friend's name can only have letters, numbers, spaces, dots and hyphens (max. 24).");
        if (def.WarpIp is null || def.Port is not int port) return PipeResponse.Fail($"First turn on “Play from outside” on '{name}'.");
        var warp = WarpConfig.Load(settings.StorageRoot);
        if (warp is null) return PipeResponse.Fail("Cloudflare WARP is not set up on this PC yet.");

        var pin = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
        var rec = new InviteRecord
        {
            Id = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)),
            Friend = friend,
            Pin = Dpapi.Protect(pin),
            CreatedUtc = DateTime.UtcNow,
            ExpiresUtc = DateTime.UtcNow.AddDays(InviteDays),
            ClientName = "Friend " + friend,
        };
        List<InviteRecord> replaced;
        try
        {
            replaced = InviteStore.Update(settings.StorageRoot, name!, list =>
            {
                var old = list.Where(x => x.PairedUtc is null && !x.Revoking).ToList();   // the previous unused one stops being valid
                list.RemoveAll(old.Contains);
                list.Add(rec);
                return old;
            });
        }
        catch (Exception ex) { return PipeResponse.Fail("I couldn't save the invitation: " + ex.Message); }
        foreach (var o in replaced)   // if someone did open it, they leave the group and can't join again with it
            _ = Broker.LeaveTagQuietAsync(settings.StorageRoot, Broker.InviteTag(o.Id), $"{o.Friend}'s invitation replaced", ban: true);
        Log.Info($"'{name}': new invitation for {friend} (expires {rec.ExpiresUtc.ToLocalTime():d}).");
        var payload = new InvitePayload
        {
            Organization = warp.Organization, ClientId = warp.ClientId, ClientSecret = warp.ClientSecret,
            Host = def.WarpIp, Port = port, Machine = _auto.DisplayNames().GetValueOrDefault(name!) ?? name!, Friend = friend, Pin = pin, ExpiresUtc = rec.ExpiresUtc,
            Broker = warp.UsesBroker ? warp.Broker : null, GroupId = warp.UsesBroker ? warp.GroupId : null, GroupSecret = warp.UsesBroker ? warp.GroupSecret : null,
            Tag = warp.UsesBroker ? Broker.InviteTag(rec.Id) : null,
        };
        return PipeResponse.Done(JsonSerializer.Serialize(payload, Protocol.Json));
    }

    /// <summary>Removes a friend's access: deletes their invitation and unpairs their Moonlight (if the user is off, when it starts).</summary>
    private async Task<PipeResponse> RevokeInviteAsync(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        var rec = InviteStore.Load(settings.StorageRoot, name!).FirstOrDefault(x => x.Id == req.InviteId);
        if (rec is null) return PipeResponse.Fail("That invitation no longer exists.");
        bool broker = WarpConfig.Load(settings.StorageRoot) is { UsesBroker: true };
        if (rec.PairedUtc is null)
        {
            InviteStore.Update(settings.StorageRoot, name!, list => list.RemoveAll(x => x.Id == rec.Id));
            Log.Info($"'{name}': {rec.Friend}'s invitation deleted (it was never used).");
            // If someone did open it and joined the group, they leave right away.
            await Broker.LeaveTagQuietAsync(settings.StorageRoot, Broker.InviteTag(rec.Id), $"{rec.Friend}'s invitation deleted", ban: true);
            return PipeResponse.Done($"{rec.Friend}'s invitation deleted: that file no longer works for pairing.");
        }
        // The network is cut right away, even if the user is off: its Sunshine isn't needed.
        await Broker.LeaveQuietAsync(settings.StorageRoot, [rec.FriendIp], $"{rec.Friend}'s access removed");
        await Broker.LeaveTagQuietAsync(settings.StorageRoot, Broker.InviteTag(rec.Id), $"{rec.Friend}'s access removed", ban: true);
        var cut = broker ? " and their PC leaves your WARP network" : "";
        var login = InstanceStore.ReadSunshineLogin(settings.StorageRoot, name!);
        if (def.Ip is not null && def.Port is int port && login is not null && HcsProbe.GetState(def.VmId).State == VmStates.Running
            && await NetProbe.TcpOpenAsync(def.Ip, port, 800))
        {
            try
            {
                using var api = new SunshineApi(def.Ip, port, login);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var n = await api.UnpairByNameAsync(rec.ClientName, cts.Token);
                InviteStore.Update(settings.StorageRoot, name!, list => list.RemoveAll(x => x.Id == rec.Id));
                Log.Info($"'{name}': {rec.Friend}'s access removed ({n} device(s) unpaired).");
                return PipeResponse.Done($"{rec.Friend}'s access removed: their Moonlight can no longer get into '{name}'{cut}.");
            }
            catch (Exception ex) { Log.Warn($"'{name}': couldn't unpair {rec.Friend} now: {ex.Message}"); }
        }
        InviteStore.Update(settings.StorageRoot, name!, list =>
        {
            if (list.FirstOrDefault(x => x.Id == rec.Id) is { } x) x.Revoking = true;
            return 0;
        });
        return PipeResponse.Done(broker
            ? $"{rec.Friend} can no longer reach your PC: their PC has left your WARP network. Their Moonlight will be unpaired when you turn on '{name}'."
            : $"{rec.Friend}'s access will be removed as soon as '{name}' is on (it has to be unpaired in its Sunshine).");
    }

    /// <summary>Key of the PC preparation in Operations (it isn't a user: names don't start with @).</summary>
    public const string SetupKey = "@setup";

    private PipeResponse Prepare(PipeRequest req)
    {
        if (File.Exists(Path.Combine(settings.StorageRoot, "zygote", "zygote.json"))) return PipeResponse.Fail("The PC is already set up.");
        var iso = req.IsoPath?.Trim();
        if (string.IsNullOrEmpty(iso) || !iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) || !File.Exists(iso))
            return PipeResponse.Fail("Choose a Windows 11 ISO (.iso file).");
        var kb = req.InputLocale?.Trim() ?? "";
        if (kb.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(kb, "^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8}$")) kb = "";
        if (_ops.AllRunning.Keys.Any(k => !k.StartsWith('@'))) return PipeResponse.Fail("Wait for the actions in progress to finish.");
        var args = new List<string> { "-IsoPath", iso };
        if (kb.Length > 0) { args.Add("-InputLocale"); args.Add(kb); }
        var error = _ops.TryStart(SetupKey, OperationKinds.Prepare, args);
        return error is null ? PipeResponse.Done("Setting up the PC.") : PipeResponse.Fail(error);
    }

    /// <summary>Same as Get-LbRescueKey in the module: instances\&lt;n&gt;\rescue.key, 64 hex; created if missing.</summary>
    private string RescueKeyFor(string name)
    {
        var f = Path.Combine(settings.StorageRoot, "instances", name, "rescue.key");
        if (File.Exists(f))
        {
            var k = File.ReadAllText(f).Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(k, "^[0-9a-f]{64}$")) return k;
        }
        var key = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(f, key, Encoding.ASCII);
        return key;
    }

    /// <summary>Rescue mode through WinRM (light VMs), or native Sunshine restart (Kick) for Session users.</summary>
    private async Task<PipeResponse> RescueAsync(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        var action = RescueActions.All.FirstOrDefault(a => a.Equals(req.Action, StringComparison.OrdinalIgnoreCase));
        if (action is null) return PipeResponse.Fail("Unknown rescue action.");

        if (IsSession(def))
        {
            if (action != RescueActions.Sunshine)
                return PipeResponse.Fail("Rescue mode is only available for light VMs.");
            if (SessionProbe.GetState(def.WindowsUser).State != VmStates.Running)
                return PipeResponse.Fail($"'{name}' is off.");
            var sErr = _ops.TryStartNative(name!, OperationKinds.Rescue, (log, ct) => _sessions.RestartSunshineAsync(def, log, ct), out var sTask);
            if (sErr is not null) return PipeResponse.Fail(sErr);
            var sDone = await Task.WhenAny(sTask!, Task.Delay(TimeSpan.FromSeconds(30)));
            if (sDone != sTask) return PipeResponse.Fail("Sunshine did not restart within 30 s.");
            var sr = await sTask!;
            return sr.Ok ? PipeResponse.Done(sr.Message) : PipeResponse.Fail(sr.Message);
        }

        if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Rescue mode is only available for light VMs.");
        if (action == RescueActions.Kill && req.ProcessId is not (> 4)) return PipeResponse.Fail("Missing the process to close.");
        if (HcsProbe.GetState(def.VmId).State != VmStates.Running) return PipeResponse.Fail($"'{name}' is off.");
        if (action == RescueActions.SyncKey) RescueKeyFor(name!);   // it must exist before copying it
        var args = new List<string> { "-Action", action };
        if (action == RescueActions.Kill) { args.Add("-ProcessId"); args.Add(req.ProcessId!.Value.ToString()); }
        var error = _ops.TryStart(name!, OperationKinds.Rescue, args, out var task);
        if (error is not null) return PipeResponse.Fail(error);
        var done = await Task.WhenAny(task!, Task.Delay(TimeSpan.FromSeconds(80)));
        if (done != task) return PipeResponse.Fail("Its Windows doesn't respond through WinRM (more than 80 s). If it stays like this, use “Force shutdown”.");
        var r = await task!;
        return r.Ok ? PipeResponse.Done(r.Message) : PipeResponse.Fail(r.Message);
    }

    private void TrySetAutoStart(string name, bool on)
    {
        try { _auto.Set(name, on); } catch (Exception ex) { Log.Warn($"I couldn't change start with Windows for '{name}': {ex.Message}"); }
    }

    /// <summary>Test of the PC shutdown or start, only with the given users. Answers right away.</summary>
    private PipeResponse Simulate(PipeRequest req)
    {
        var all = InstanceStore.LoadAll(settings.StorageRoot).Select(d => d.Name).ToHashSet();
        var names = (req.Names ?? []).Select(n => n.Trim().ToLowerInvariant()).Distinct().ToList();
        if (names.Count == 0) return PipeResponse.Fail("Say which users the test affects.");
        if (names.FirstOrDefault(n => !all.Contains(n)) is { } missing) return PipeResponse.Fail($"The isolated user '{missing}' doesn't exist.");
        switch (req.Mode)
        {
            case "preshutdown":
                Log.Info($"PC shutdown test with {string.Join(", ", names)}.");
                _ = Task.Run(() => Power.ShutdownAsync(names, "test"));
                return PipeResponse.Done($"Shutdown test running with {string.Join(", ", names)}. The result appears in the service log.");
            case "boot":
                Log.Info($"PC power-on test with {string.Join(", ", names)}.");
                _ = Task.Run(async () =>
                {
                    try { await Power.AutoStartAsync(names, CancellationToken.None); }
                    catch (Exception ex) { Log.Error("Start test: " + ex); }
                });
                return PipeResponse.Done($"Power-on test running with {string.Join(", ", names)} (marked users start, beginning in 30 s).");
            default:
                return PipeResponse.Fail("Unknown test mode (preshutdown or boot).");
        }
    }

    public const int MinMemoryGB = 2, MaxMemoryGB = 24, MinCpu = 1, MaxCpu = 16, MinDiskGB = 64, MaxDiskGB = 2048;
    private const double ZygoteUsedEstimateGB = 30;

    private double? DriveFreeGB()
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(settings.StorageRoot))!).AvailableFreeSpace / 1073741824.0; }
        catch { return null; }
    }

    private PipeResponse Resize(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Enlarging the disk is only available for light VMs.");
        if (req.DiskGB is not int gb || gb is < MinDiskGB or > MaxDiskGB) return PipeResponse.Fail($"The disk has to be between {MinDiskGB} and {MaxDiskGB} GB.");
        var current = ReadDiskCache(name!)?.SizeGB ?? def.DiskGB;
        if (current is double cur && gb <= Math.Round(cur)) return PipeResponse.Fail($"It can only be enlarged: it has {cur:0} GB now.");
        var error = _ops.TryStart(name!, OperationKinds.Resize, ["-DiskGB", gb.ToString(), "-CacheDir", _ops.LogDir(name!)]);
        return error is null ? PipeResponse.Done($"Enlarging the disk of '{name}' to {gb} GB.") : PipeResponse.Fail(error);
    }

    public const int MinPort = 1030, MaxPort = 49100;

    private PipeResponse SetPort(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var all = InstanceStore.LoadAll(settings.StorageRoot);
        var def = all.FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase) && !IsSession(def)) return PipeResponse.Fail("Changing the port is only available for light VMs and user sessions.");
        // It uses from base port -5 to +21, and base + 21 must stay below the range Hyper-V reserves (49152).
        if (req.Port is not int port || port is < MinPort or > MaxPort) return PipeResponse.Fail($"The port has to be between {MinPort} and {MaxPort}.");
        if (port == def.Port) return PipeResponse.Fail($"'{name}' already uses port {port}.");
        if (all.FirstOrDefault(d => d.Name != name && d.Port is int p && Math.Abs(p - port) < 30) is { } other)
            return PipeResponse.Fail($"Clashes with the ports of '{other.Name}' ({other.Port}): leave a gap of at least 30.");
        if (Math.Abs(port - 47989) < 30) return PipeResponse.Fail("Clashes with the PC's own Sunshine (47989): leave a gap of at least 30.");
        if (_web?.Info() is { Enabled: true } wp && Math.Abs(port - wp.Port) < 30)
            return PipeResponse.Fail($"Clashes with the web panel port ({wp.Port}): leave a gap of at least 30.");
        var error = IsSession(def)
            ? _ops.TryStartNative(name!, OperationKinds.Port, (log, ct) => _sessions.SetPortAsync(def, port, log, ct))
            : _ops.TryStart(name!, OperationKinds.Port, ["-Port", port.ToString()]);
        return error is null ? PipeResponse.Done($"Changing the port of '{name}' to {port}.") : PipeResponse.Fail(error);
    }

    private PipeResponse Create(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name))
            return PipeResponse.Fail("The name has to start with a letter and contain only lowercase letters, numbers or hyphens (2 to 11 characters).");
        if (InstanceStore.LoadAll(settings.StorageRoot).Any(d => d.Name == name) || Directory.Exists(Path.Combine(settings.StorageRoot, "instances", name!)))
            return PipeResponse.Fail($"A user called '{name}' already exists.");

        // Concurrent Windows user session (DuoStream-style): does not require Hyper-V or the Zygote base image.
        if (string.Equals(req.Backend, Backends.Session, StringComparison.OrdinalIgnoreCase))
        {
            var winUser = req.WindowsUser;
            var winPass = req.WindowsPassword;
            var targetWinUser = string.IsNullOrWhiteSpace(winUser) ? name! : winUser.Trim();
            if (InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => IsSession(d)
                && string.Equals(d.WindowsUser, targetWinUser, StringComparison.OrdinalIgnoreCase)) is { } dup)
                return PipeResponse.Fail($"Windows user '{targetWinUser}' is already linked to session user '{dup.Name}'.");
            var adapter = string.IsNullOrWhiteSpace(req.RenderAdapter) ? null : req.RenderAdapter.Trim();
            if (adapter is { Length: > 160 } || (adapter is not null && adapter.Any(char.IsControl)))
                return PipeResponse.Fail("Invalid render adapter.");
            int? webPort = _web?.Info() is { Enabled: true } wp ? wp.Port : null;
            var err = _ops.TryStartNative(name!, OperationKinds.Create, (log, ct) => _sessions.CreateAsync(name!, winUser, winPass, log, ct, webPort, adapter));
            if (err is null && _auto.Contains(name!)) TrySetAutoStart(name!, false);
            if (err is null) try { _auto.SetOnDemand(name!, null); } catch { }
            return err is null ? PipeResponse.Done($"Creating session user '{name}'.") : PipeResponse.Fail(err);
        }

        if (_ops.GetRunning(SetupKey) is not null) return PipeResponse.Fail("Wait for the PC setup to finish.");
        if (!File.Exists(Path.Combine(settings.StorageRoot, "zygote", "zygote.json")))
            return PipeResponse.Fail("The PC has to be set up first (create the Windows base image from the ISO).");
        int mem = req.MemoryGB ?? 8, cpu = req.Cpu ?? 4;
        if (mem is < MinMemoryGB or > MaxMemoryGB) return PipeResponse.Fail($"RAM has to be between {MinMemoryGB} and {MaxMemoryGB} GB.");
        if (cpu is < MinCpu or > MaxCpu) return PipeResponse.Fail($"CPUs have to be between {MinCpu} and {MaxCpu}.");
        // A copy (of a template, another user or a backup) keeps the RAM, CPUs and disk of what it comes from.
        var (fromArgs, fromEnv, fromError, from) = CreateSource(req);
        if (fromError is not null) return PipeResponse.Fail(fromError);
        // Another drive for its folder (disk and snapshots); empty or the data folder's = in the data folder.
        List<string> driveArgs = [];
        StorageDriveInfo? driveInfo = null;
        if (!string.IsNullOrWhiteSpace(req.Drive))
        {
            var letter = ValidUserDrive(req.Drive, out driveInfo);
            if (letter is null) return PipeResponse.Fail("Choose a fixed drive with NTFS or ReFS.");
            if (letter != DataDriveLetter) driveArgs = ["-Drive", letter];
        }
        if (from is not null)
        {
            var e = _ops.TryStart(name!, OperationKinds.Create, [.. fromArgs!, .. driveArgs, "-CacheDir", _ops.LogDir(name!)], out _, fromEnv);
            if (e is null && _auto.Contains(name!)) TrySetAutoStart(name!, false);
            if (e is null) try { _auto.SetOnDemand(name!, null); } catch { }
            return e is null ? PipeResponse.Done($"Creating '{name}' from {from}. It takes a few minutes.") : PipeResponse.Fail(e);
        }
        int disk = req.DiskGB ?? 0;
        if (disk != 0 && disk is < MinDiskGB or > MaxDiskGB) return PipeResponse.Fail($"The disk has to be between {MinDiskGB} and {MaxDiskGB} GB.");
        if (disk != 0 && (driveInfo?.FreeGB ?? DriveFreeGB()) is double free && disk - ZygoteUsedEstimateGB > free)
            Log.Warn($"'{name}' asks for {disk} GB and its drive has {free:0} GB free (the disk grows on demand).");
        var error = _ops.TryStart(name!, OperationKinds.Create,
            ["-MemoryGB", mem.ToString(), "-Cpu", cpu.ToString(), "-DiskGB", disk.ToString(), .. driveArgs, "-CacheDir", _ops.LogDir(name!)]);
        // A new user with the name of a deleted one doesn't inherit its "Start with Windows".
        if (error is null && _auto.Contains(name!)) TrySetAutoStart(name!, false);
        if (error is null) try { _auto.SetOnDemand(name!, null); } catch { }
        return error is null ? PipeResponse.Done($"Creating '{name}'. The first start takes about 4-5 minutes.") : PipeResponse.Fail(error);
    }

    /// <summary>
    /// Force shutdown: cuts the action in progress (start, shut down, restart, free RAM or pair) and turns the VM off at once.
    /// It doesn't cut create, delete, grow disk or change port: halfway through they would leave the user broken.
    /// </summary>
    private async Task<PipeResponse> ForceStopAsync(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        if (_ops.GetRunning(name!) is { } running)
        {
            if (!Operations.Interruptible.Contains(running.Kind))
                return PipeResponse.Fail($"The shutdown can't be forced while “{Operations.Describe(running.Kind)}” is running: stopping halfway would leave the user broken.");
            await _ops.CancelAsync(name!, TimeSpan.FromSeconds(15));
        }
        await _ops.CancelAsync(name! + "|" + OperationKinds.Pair, TimeSpan.FromSeconds(5));
        await _ops.CancelAsync(name! + "|" + OperationKinds.Rescue, TimeSpan.FromSeconds(5));
        var error = IsSession(def)
            ? _ops.TryStartNative(name!, OperationKinds.Kill, (log, ct) => _sessions.StopAsync(def, true, log, ct))
            : _ops.TryStart(name!, OperationKinds.Kill);
        return error is null ? PipeResponse.Done($"Forcing the shutdown of '{name}'.") : PipeResponse.Fail(error);
    }

    /// <summary>Pairs a Moonlight: launches the action and waits for its result to return it in the same reply.</summary>
    private async Task<PipeResponse> PairAsync(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var pin = req.Pin?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(pin, @"^\d{4}$")) return PipeResponse.Fail("The PIN has to be 4 digits.");
        var client = string.IsNullOrWhiteSpace(req.ClientName) ? "Moonlight" : req.ClientName.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(client, @"^[\p{L}\p{N} ._-]{1,32}$"))
            return PipeResponse.Fail("The device name can only have letters, numbers, spaces, dots, hyphens and underscores (max. 32).");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);

        Task<OperationResult>? task;
        var error = IsSession(def)
            ? _ops.TryStartNative(name!, OperationKinds.Pair, (_, ct) => _sessions.PairAsync(def, pin, client, ct), out task)
            : _ops.TryStart(name!, OperationKinds.Pair, ["-Pin", pin, "-ClientName", client], out task);
        if (error is not null) return PipeResponse.Fail(error);
        var done = await Task.WhenAny(task!, Task.Delay(TimeSpan.FromSeconds(75)));
        if (done != task) return PipeResponse.Fail("Sunshine is slow to respond; the result will show on the card.");
        var r = await task!;
        return r.Ok ? PipeResponse.Done(r.Message) : PipeResponse.Fail(r.Message);
    }

    private async Task<ListResult> BuildListAsync()
    {
        var defs = InstanceStore.LoadAll(settings.StorageRoot);
        var displayNames = _auto.DisplayNames();
        var tasks = defs.Select(d => BuildStatusAsync(d, displayNames)).ToArray();
        var list = (await Task.WhenAll(tasks)).ToList();
        var auto = _auto.Load().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var onDemand = _auto.OnDemand();
        foreach (var s in list) if (defs.FirstOrDefault(d => d.Name == s.Name) is { Error: null } d) FillFeatures(s, d, onDemand);
        foreach (var s in list) s.AutoStart = auto.Contains(s.Name);

        // CPU and GPU of the running ones (both HCS VMs and Session users) in a single PDH collection pass.
        var running = defs.Where(d => d.Error is null && d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)
                                      && list.First(s => s.Name == d.Name).State == VmStates.Running)
                          .ToDictionary(d => d.Name, d => d.VmId, StringComparer.OrdinalIgnoreCase);
        var runningSessions = list.Where(s => s.Error is null && s.Backend.Equals(Backends.Session, StringComparison.OrdinalIgnoreCase)
                                              && s.State == VmStates.Running && s.SessionId is int sid && sid > 0)
                                  .ToDictionary(s => s.Name, s => s.SessionId!.Value, StringComparer.OrdinalIgnoreCase);
        var samples = await Task.Run(() => _probe.MeasureAll(running, runningSessions));
        foreach (var s in list)
            if (samples.TryGetValue(s.Name, out var x)) { s.CpuPercent = x.CpuPercent; s.GpuPercent = x.GpuPercent; s.GpuMemMB = x.GpuMemMB; }
            else if (s.State == VmStates.Off) { s.CpuPercent = 0; s.GpuPercent = 0; s.GpuMemMB = 0; }

        var known = list.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The ones being created (no instance.json yet) or deleted (already without it) also show, with their action in progress.
        foreach (var (name, op) in _ops.AllRunning)
            if (!name.Contains('|') && !name.StartsWith('@') && known.Add(name))   // "name|pair" and "name|rescue" are separate from their user
                list.Add(new InstanceStatus { Name = name, Backend = _ops.GetBackend(name), State = VmStates.Off, Sunshine = SunshineStates.NotApplicable, Operation = op, Placeholder = true });
        // And the ones that failed to be created, for a while, so the error shows.
        foreach (var (name, r) in _ops.RecentFailedCreates(TimeSpan.FromMinutes(30)))
            if (known.Add(name))
                list.Add(new InstanceStatus { Name = name, Backend = _ops.GetBackend(name), State = VmStates.Unknown, Sunshine = SunshineStates.NotApplicable, LastResult = r, Placeholder = true,
                                              Error = "It couldn't be created (what was created was undone)." });
        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var result = new ListResult { TimeUtc = DateTime.UtcNow, HostAddresses = NetProbe.HostLanAddresses(), Instances = list, HostCpuCount = Environment.ProcessorCount,
                                  BaseImageReady = File.Exists(Path.Combine(settings.StorageRoot, "zygote", "zygote.json")),
                                  Setup = _ops.GetRunning(SetupKey), SetupLastResult = _ops.GetLast(SetupKey), StorageRoot = settings.StorageRoot,
                                  WarpConfigured = File.Exists(WarpConfig.FilePath(settings.StorageRoot)) || Broker.Url(settings.StorageRoot) is not null,
                                  WarpBroker = WarpConfig.UsesBrokerQuick(settings.StorageRoot),
                                  LocalUsers = SessionProbe.ListLocalUsers(),
                                  SessionCapabilities = _sessions.GetCapabilities(),
                                  RenderAdapters = _sessions.ListRenderAdapters() };
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(settings.StorageRoot))!;
            var drive = new DriveInfo(root);
            result.StorageDrive = root.TrimEnd('\\');
            result.StorageFreeGB = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 1);
            result.StorageTotalGB = Math.Round(drive.TotalSize / 1073741824.0, 1);
            result.Drives = UserDrives();
        }
        catch { }
        try
        {
            var z = Path.Combine(settings.StorageRoot, "zygote");
            if (Directory.Exists(z))
                result.ZygoteFileGB = Math.Round(Directory.EnumerateFiles(z, "*.vhdx").Sum(f => new FileInfo(f).Length) / 1073741824.0, 1);
        }
        catch { }
        FillListFeatures(result, defs);
        return result;
    }

    private sealed record DiskCache(double? SizeGB, double? FreeGB, DateTime? TimeUtc);

    private DiskCache? ReadDiskCache(string name)
    {
        try
        {
            var f = Path.Combine(_ops.LogDir(name), "disk.json");
            return File.Exists(f) ? JsonSerializer.Deserialize<DiskCache>(File.ReadAllText(f), Protocol.Json) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Every few minutes it asks the running users (with no action in progress) how much free disk they have (stats.ps1, through WinRM).
    /// It leaves it in logs\&lt;user&gt;\disk.json, which is what the list shows.
    /// </summary>
    private async Task DiskPollerAsync(CancellationToken ct)
    {
        var first = TimeSpan.FromSeconds(20);
        var every = TimeSpan.FromMinutes(3);
        try { await Task.Delay(first, ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var names = new List<string>();
                foreach (var d in InstanceStore.LoadAll(settings.StorageRoot))
                {
                    if (d.Error is not null || !d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase) || _ops.GetRunning(d.Name) is not null) continue;
                    if (HcsProbe.GetState(d.VmId).State != VmStates.Running) continue;
                    if (d.Ip is null || d.Port is not int port || !await NetProbe.TcpOpenAsync(d.Ip, port, 600)) continue;   // still starting
                    names.Add(d.Name);
                }
                if (names.Count > 0) await RunStatsAsync(names, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn("I couldn't read the users' disk: " + ex.Message); }
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunStatsAsync(List<string> names, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            WorkingDirectory = settings.ScriptsDir,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(settings.ScriptsDir, "stats.ps1"),
                                  "-Module", settings.ModulePath, "-LogsRoot", Path.Combine(settings.StorageRoot, "logs"), "-Names" })
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(string.Join(",", names));
        using var p = System.Diagnostics.Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60 + 30 * names.Count));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            Log.Warn("Reading the users' disk took too long and was stopped.");
            return;
        }
        var output = await outTask;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Contains(" error ", StringComparison.Ordinal)) Log.Warn("Disk: " + line);
        var err = (await errTask).Trim();
        if (err.Length > 0) Log.Warn("Disk (stderr): " + (err.Length > 500 ? err[..500] : err));
    }

    // ── Is it up to date? ──

    private (DateTime At, string? Dir) _hostGpu;

    /// <summary>DriverStore folder of the PC's NVIDIA driver (the one copied to the users). Null if unknown.</summary>
    private string? HostGpuDriverDir()
    {
        if (DateTime.UtcNow - _hostGpu.At < TimeSpan.FromMinutes(1)) return _hostGpu.Dir;
        string? dir = null;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\nvlddmkm");
            var image = k?.GetValue("ImagePath") as string;   // \SystemRoot\System32\DriverStore\FileRepository\<folder>\nvlddmkm.sys
            var m = image is null ? null : System.Text.RegularExpressions.Regex.Match(image, @"FileRepository\\([^\\]+)\\", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m is { Success: true }) dir = m.Groups[1].Value;
        }
        catch { }
        _hostGpu = (DateTime.UtcNow, dir);
        return dir;
    }

    /// <summary>Current revision of the guest files (guest\VERSION next to the module).</summary>
    private int GuestRevision()
    {
        try { return int.Parse(File.ReadLines(Path.Combine(Path.GetDirectoryName(settings.ModulePath)!, "guest", "VERSION")).First().Trim()); }
        catch { return 0; }
    }

    /// <summary>Driver the Zygote carries: it is the one of users created before it was saved in their instance.json.</summary>
    private string[]? ZygoteGpuDriverDirs()
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(settings.StorageRoot, "zygote", "zygote.json")));
            if (!d.RootElement.TryGetProperty("GpuDriverDirs", out var g)) return null;
            return g.ValueKind == JsonValueKind.Array ? g.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
                 : g.ValueKind == JsonValueKind.String ? [g.GetString()!] : null;
        }
        catch { return null; }
    }

    private string[] Outdated(InstanceDef d)
    {
        if (d.Error is not null || !d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return [];
        var parts = new List<string>();
        var rev = GuestRevision();
        // Without GuestVersion: created before it was saved (revision 1).
        if (rev > 0 && (d.GuestVersion ?? 1) < rev) parts.Add(OutdatedParts.Guest);
        var host = HostGpuDriverDir();
        var mine = d.GpuDriverDirs ?? ZygoteGpuDriverDirs();
        if (host is not null && mine is not null && !mine.Contains(host, StringComparer.OrdinalIgnoreCase)) parts.Add(OutdatedParts.Gpu);
        return parts.ToArray();
    }

    private async Task<InstanceStatus> BuildStatusAsync(InstanceDef d, Dictionary<string, string> displayNames)
    {
        var s = new InstanceStatus
        {
            Name = d.Name,
            DisplayName = displayNames.GetValueOrDefault(d.Name),
            Backend = d.Backend,
            Ip = d.Ip ?? (IsSession(d) ? "127.0.0.1" : null),
            Port = d.Port,
            MemoryGB = d.MemoryGB,
            Error = d.Error,
            Operation = _ops.GetRunning(d.Name),
            LastResult = _ops.GetLast(d.Name),
        };
        if (d.Port is int port) { s.TcpPorts = SunshinePorts.Tcp(port); s.UdpPorts = SunshinePorts.Udp(port); }
        if (d.Error is not null) return s;

        s.Cpu = d.Cpu;
        s.Outdated = Outdated(d);
        s.WarpIp = d.WarpIp;
        if (!IsSession(d))
        {
            s.Invites = InviteStore.Load(settings.StorageRoot, d.Name).Select(i => i.ToInfo()).ToList();
            var cache = ReadDiskCache(d.Name);
            s.DiskSizeGB = cache?.SizeGB ?? d.DiskGB;
            s.DiskFreeGB = cache?.FreeGB;
            s.DiskReadUtc = cache?.TimeUtc;
            s.Drive = InstanceDrive(d.Name);
            try
            {
                var vhd = new FileInfo(Path.Combine(settings.StorageRoot, "instances", d.Name, "disk.vhdx"));
                if (vhd.Exists) s.DiskFileGB = Math.Round(vhd.Length / 1073741824.0, 1);
            }
            catch { }
        }

        if (d.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase))
        {
            var st = await Task.Run(() => HcsProbe.GetState(d.VmId));
            s.State = st.State;
            s.StateDetail = st.Detail;
            var ram = RamProbe.GetVmmemMB(d.Name);
            // Off and without a process: it takes nothing. Running without a visible process: unknown.
            s.RamUsedMB = ram ?? (st.State == VmStates.Off ? 0 : null);
        }
        else if (IsSession(d))
        {
            s.WindowsUser = d.WindowsUser;
            s.SessionWidth = d.SessionWidth;
            s.SessionHeight = d.SessionHeight;
            s.SessionScale = d.SessionScale;
            s.RenderAdapter = d.RenderAdapter;
            var st = await Task.Run(() => SessionProbe.GetState(d.WindowsUser));
            s.State = st.State;
            s.StateDetail = st.Detail;
            s.SessionId = st.SessionId;
            s.RamUsedMB = st.SessionId is int sid && sid > 0 ? await Task.Run(() => SessionProbe.GetSessionRamMB(sid)) : (st.State == VmStates.Off ? 0 : null);
        }
        else
        {
            s.State = VmStates.Unknown;
            s.StateDetail = "Classic Hyper-V VMs are not shown in this version.";
        }

        if (s.State == VmStates.Off) s.Sunshine = SunshineStates.NotApplicable;
        else if (s.Ip is not null && d.Port is int p2)
            s.Sunshine = await NetProbe.TcpOpenAsync(s.Ip, p2, 600) ? SunshineStates.Listening : SunshineStates.NotResponding;
        else s.Sunshine = SunshineStates.Unknown;
        return s;
    }
}
