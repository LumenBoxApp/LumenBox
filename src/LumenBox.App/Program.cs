namespace LumenBox.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Headless RDP loopback helper mode: runs directly under a user token without initializing WPF,
        // loading translations, or touching the Local\LumenBox.App single-instance mutex.
        var rdpIndex = Array.FindIndex(args, a => a.Equals("--rdp-loopback", StringComparison.OrdinalIgnoreCase));
        if (rdpIndex >= 0)
        {
            var name = rdpIndex + 1 < args.Length ? args[rdpIndex + 1] : "";
            var pipeName = rdpIndex + 2 < args.Length ? args[rdpIndex + 2] : "";
            return RdpLoopbackHost.Run(name, pipeName);
        }

        // Transparent IFEO proxy for steam.exe: isolates Steam automatically per Session user.
        if (args.Length >= 2 && args[0].Equals("--steam-proxy", StringComparison.OrdinalIgnoreCase))
            return SteamProxy.Run(args);

        // Sunshine global_prep_cmd helper: dynamically resizes the Session RDP display to match Moonlight.
        if (Array.Exists(args, a => a.Equals("--session-resize", StringComparison.OrdinalIgnoreCase)))
            return SessionResizeHelper.Run(args);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
