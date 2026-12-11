using System.Windows;

namespace LumenBox.App;

public partial class App : Application
{
    private Mutex? _single;
    private bool _ownsMutex;
    private volatile bool _exiting;
    private EventWaitHandle? _showSignal;
    private const string ShowEventName = @"Local\LumenBox.App.Show";

    /// <summary>When starting with Windows (Run key with --tray) it starts in the tray only.</summary>
    public static bool StartInTray { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // A single copy per user. If there is one already, it is asked to show its window and this one closes.
        Lang.Load();
        _single = new Mutex(true, @"Local\LumenBox.App", out bool first);
        // After a language change the old copy is still closing: wait for it.
        if (!first && e.Args.Any(a => a.Equals("--restart", StringComparison.OrdinalIgnoreCase)))
        {
            try { first = _single.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
            catch { MessageBox.Show(L.T("LumenBox is already open (look in the tray, next to the clock)."), "LumenBox", MessageBoxButton.OK, MessageBoxImage.Information); }
            Shutdown();
            return;
        }
        _ownsMutex = true;
        base.OnStartup(e);
        StartInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        var main = new MainWindow();
        MainWindow = main;
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var signal = _showSignal;
        var t = new Thread(() =>
        {
            try
            {
                while (!_exiting && signal.WaitOne())
                {
                    if (_exiting) break;
                    Dispatcher.BeginInvoke(main.ShowFromTray);
                }
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Name = "Show window" };
        t.Start();
        if (StartInTray) main.StartHidden();
        else main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        try { _showSignal?.Set(); } catch { }
        try { _showSignal?.Dispose(); } catch { }
        if (_ownsMutex)
        {
            try { _single?.ReleaseMutex(); } catch { }
        }
        _single?.Dispose();
        base.OnExit(e);
    }
}
