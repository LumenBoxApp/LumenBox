using System.Runtime.InteropServices;
using System.Text;

namespace LumenBox.App;

/// <summary>Keyboard of the app's user, in the InputLocale format of unattend.xml (e.g. "0409:00000409").</summary>
static class KeyboardLayout
{
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetKeyboardLayoutName(StringBuilder name);

    public static string? Current()
    {
        try
        {
            var klid = new StringBuilder(9);
            if (!GetKeyboardLayoutName(klid) || klid.Length != 8) return null;
            var lang = (ushort)((long)GetKeyboardLayout(0) & 0xFFFF);
            return $"{lang:X4}:{klid.ToString().ToUpperInvariant()}";
        }
        catch { return null; }
    }
}
