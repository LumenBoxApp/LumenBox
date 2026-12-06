global using LumenBox.Core;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Markup;

namespace LumenBox.App;

/// <summary>XAML: <c>Text="{l:T 'Start'}"</c> shows the text in the app's language.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class T(string text) : MarkupExtension
{
    public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}

/// <summary>The app's language: %APPDATA%\LumenBox\language.txt (English if missing).</summary>
public static class Lang
{
    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LumenBox", "language.txt");

    public static void Load()
    {
        string? code = null;
        try { if (File.Exists(FilePath)) code = File.ReadAllText(FilePath).Trim(); } catch { }
        L.Set(code);
        var culture = L.Culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    /// <summary>Saves the language and restarts the app so every window is built again in it.</summary>
    public static void Change(string code)
    {
        if (L.Normalize(code) == L.Current) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, L.Normalize(code));
        }
        catch { return; }
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        // The new copy waits for this one to release the single-instance mutex (--restart).
        Process.Start(new ProcessStartInfo(exe, "--restart") { UseShellExecute = false });
        System.Windows.Application.Current.Shutdown();
    }
}
