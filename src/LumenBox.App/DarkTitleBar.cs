using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LumenBox.App;

/// <summary>Dark title bar in the same color as the background, with a soft violet border (Windows 11).</summary>
static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_BORDER_COLOR = 34, DWMWA_CAPTION_COLOR = 35;

    public static void Apply(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        int on = 1;
        DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
        // COLORREF = 0x00BBGGRR. On Windows 10 these two don't exist and are ignored.
        int caption = 0x00120907;   // #070912, the app background
        int border = 0x00662A3A;    // #3A2A66, muted violet
        DwmSetWindowAttribute(h, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(h, DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }
}
