using System.Runtime.InteropServices;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Headless Sunshine global_prep_cmd helper:
///   LumenBox.exe --session-resize &lt;instanceName&gt; [width height]
/// Reads SUNSHINE_CLIENT_WIDTH / SUNSHINE_CLIENT_HEIGHT (or explicit CLI arguments), asks LumenBox.Service
/// to resize the running session's RDP display live via MS-RDPEDISP (UpdateSessionDisplaySettings),
/// and waits briefly until the session display reports the requested physical resolution.
/// Always exits with code 0 so a transient resize error never blocks Moonlight from connecting.
/// </summary>
static class SessionResizeHelper
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    public static int Run(string[] args)
    {
        try
        {
            TryEnablePerMonitorDpiV2();

            int idx = Array.FindIndex(args, a => a.Equals("--session-resize", StringComparison.OrdinalIgnoreCase));
            if (idx < 0 || idx + 1 >= args.Length) return 0;

            string instanceName = args[idx + 1].Trim();
            if (string.IsNullOrEmpty(instanceName)) return 0;

            int width = 0, height = 0;
            if (idx + 3 < args.Length
                && int.TryParse(args[idx + 2], out int argW)
                && int.TryParse(args[idx + 3], out int argH))
            {
                width = argW;
                height = argH;
            }
            else
            {
                int.TryParse(Environment.GetEnvironmentVariable("SUNSHINE_CLIENT_WIDTH"), out width);
                int.TryParse(Environment.GetEnvironmentVariable("SUNSHINE_CLIENT_HEIGHT"), out height);
            }

            if (width is < 800 or > 7680 || height is < 600 or > 4320)
                return 0;

            width &= ~1;
            height &= ~1;

            bool hadMatchingRes = TryGetSessionDisplaySize(out int curW, out int curH) && curW == width && curH == height;

            // Always notify the service (fast ~2 ms no-op if resolution and DPI scale already match).
            var resp = PipeClient.SendAsync(
                new PipeRequest(Commands.ResizeSession, instanceName) { Width = width, Height = height },
                timeoutMs: 8000).GetAwaiter().GetResult();

            if (!resp.Ok || hadMatchingRes) return 0;

            // Wait for RDPUDD to commit the new desktop mode before Sunshine opens DXGI Desktop Duplication.
            var deadline = Environment.TickCount64 + 3500;
            while (Environment.TickCount64 < deadline)
            {
                if (TryGetSessionDisplaySize(out int nowW, out int nowH) && nowW == width && nowH == height)
                {
                    Thread.Sleep(150);
                    break;
                }
                Thread.Sleep(50);
            }
        }
        catch
        {
            // Never abort a Moonlight launch if resizing encounters a transient error.
        }
        return 0;
    }

    private static void TryEnablePerMonitorDpiV2()
    {
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
        catch { }
    }

    private static bool TryGetSessionDisplaySize(out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
            {
                width = (int)dm.dmPelsWidth;
                height = (int)dm.dmPelsHeight;
                return true;
            }
        }
        catch { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);
}
