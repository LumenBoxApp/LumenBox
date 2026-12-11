namespace LumenBox.Service;

/// <summary>The service's own log: &lt;StorageRoot&gt;\logs\service\service-YYYYMMDD.log (and the console in --console mode).</summary>
static class Log
{
    private static readonly object Gate = new();
    private static string? _dir;
    public static bool ToConsole { get; set; }

    public static void Init(string storageRoot)
    {
        _dir = Path.Combine(storageRoot, "logs", "service");
        try
        {
            Directory.CreateDirectory(_dir);
            var cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (var f in Directory.EnumerateFiles(_dir, "service-*.log"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); }
                catch { }
            }
        }
        catch { _dir = null; }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}";
        lock (Gate)
        {
            if (ToConsole) Console.WriteLine(line);
            if (_dir is null) return;
            try { File.AppendAllText(Path.Combine(_dir, $"service-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch { }
        }
    }
}
