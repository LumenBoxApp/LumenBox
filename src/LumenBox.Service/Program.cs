using System.Security.Principal;
using LumenBox.Service;

const string ServiceName = "LumenBox";

// Tests without shutting down the PC, against the running service:
//   LumenBox.Service.exe --simulate-preshutdown name1,name2   shuts those users down as when the PC shuts down
//   LumenBox.Service.exe --simulate-boot name1,name2          starts the marked ones among them as when the PC turns on
var simIndex = Array.FindIndex(args, a => a is "--simulate-preshutdown" or "--simulate-boot");
if (simIndex >= 0)
{
    var mode = args[simIndex] == "--simulate-boot" ? "boot" : "preshutdown";
    var names = simIndex + 1 < args.Length ? args[simIndex + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : [];
    if (names.Count == 0) { Console.Error.WriteLine($"Missing the user list: {args[simIndex]} name1,name2"); return 2; }
    try
    {
        var r = await LumenBox.Core.PipeClient.SendAsync(new LumenBox.Core.PipeRequest(LumenBox.Core.Commands.Simulate) { Mode = mode, Names = names });
        Console.WriteLine(r.Ok ? r.Message : "Error: " + r.Error);
        return r.Ok ? 0 : 1;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
}

bool console = args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase));

Settings settings;
try { settings = Settings.Load(console); }
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    // Without configuration the normal log location is unknown: it is left next to service.json.
    try
    {
        var dir = Path.GetDirectoryName(Settings.ServiceJsonPath)!;
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir, "service-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex.Message}{Environment.NewLine}");
    }
    catch { }
    return 1;
}
Log.Init(settings.StorageRoot);

if (console)
{
    Log.ToConsole = true;
    if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
    {
        Log.Error("Console mode needs an administrator window (HCS doesn't respond without permissions).");
        return 1;
    }
    Log.Info("Console mode. Press Ctrl+C to exit.");
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try { await new ServiceCore(settings).RunAsync(cts.Token); }
    catch (Exception ex) { Log.Error(ex.Message); return 1; }
    return 0;
}

var core = new ServiceCore(settings);
int rc = WinService.Run(ServiceName, core.RunAsync, core.PreshutdownAsync);
if (rc == WinService.ERROR_FAILED_SERVICE_CONTROLLER_CONNECT)
{
    Console.Error.WriteLine("LumenBox.Service is a Windows service. To test it by hand: LumenBox.Service.exe --console (as administrator).");
    return 2;
}
return rc;
