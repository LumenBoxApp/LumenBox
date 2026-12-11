using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LumenBox.App;

/// <summary>
/// Viewer of an action log: lines colored by type, search (filters), copy and live follow
/// while the file keeps growing (an action in progress).
/// </summary>
public partial class LogWindow : Window
{
    public sealed record Line(string Text, Brush Brush);

    private static Brush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    private static readonly Brush Normal = B("#C9D1E8"), Dim = B("#6B7394"), Err = B("#FF5C7A"), Warn = B("#FFB547"), Ok = B("#2EF2B8"), Info = B("#9FB4FF");

    private readonly string _path;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private List<Line> _all = [];
    private long _lastLength = -1;
    private DateTime _lastWrite;

    public LogWindow(string title, string path)
    {
        InitializeComponent();
        _path = path;
        Title = $"Log · {title}";
        TitleText.Text = title;
        PathText.Text = path;
        PathText.ToolTip = path;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => { Load(scrollToEnd: true); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
        // If the file grows (action in progress), it reloads by itself and, if you were at the end, it stays at the end.
        _timer.Tick += (_, _) => { if (Changed()) Load(scrollToEnd: AtEnd()); };
    }

    private bool Changed()
    {
        try
        {
            var fi = new FileInfo(_path);
            return fi.Exists && (fi.Length != _lastLength || fi.LastWriteTimeUtc != _lastWrite);
        }
        catch { return false; }
    }

    private void Load(bool scrollToEnd)
    {
        try
        {
            var fi = new FileInfo(_path);
            // The service may be writing it: it is opened shared.
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = sr.ReadToEnd();
            _lastLength = fi.Length;
            _lastWrite = fi.LastWriteTimeUtc;
            var trimmed = text.Replace("\r\n", "\n").TrimEnd('\n');
            var rawLines = trimmed.Length == 0 ? [] : trimmed.Split('\n');
            _all = rawLines.Select(Classify).ToList();
            var lastLine = rawLines.Length > 0 ? rawLines[^1] : "";
            bool isSessionLog = text.Contains("LumenBox (Session):", StringComparison.Ordinal);
            bool finished = text.Contains("PowerShell exit code", StringComparison.Ordinal)
                         || text.Contains("Action cut off:", StringComparison.Ordinal)
                         || text.Contains("was stopped.", StringComparison.Ordinal)
                         || (isSessionLog && (lastLine.Contains("[OK]", StringComparison.Ordinal)
                                              || lastLine.Contains("[FAIL]", StringComparison.Ordinal)
                                              || lastLine.Contains("[ERROR]", StringComparison.Ordinal)));
            LiveText.Text = finished ? L.T("Finished · {0:dd/MM HH:mm:ss}", fi.LastWriteTime) : L.T("● In progress: updates by itself");
            LiveText.Foreground = finished ? Dim : Warn;
        }
        catch (FileNotFoundException) { _all = [new Line(L.T("Can’t find the log file (was it deleted?)."), Err)]; }
        catch (Exception ex) { _all = [new Line(L.T("I couldn’t read the log: ") + ex.Message, Err)]; }
        ApplyFilter(scrollToEnd);
    }

    private static Line Classify(string s)
    {
        Brush b =
            s.Contains("[ERROR]") || s.Contains("[FAIL]") || s.Contains("[stderr]")
                || s.Contains("ERROR:") || s.Contains("FATAL:") || s.Contains("LOGON_ERROR:") ? Err :
            s.Contains("[WARN]") || s.Contains("WARN:") || s.Contains("Warning:") || s.Contains("DISCONNECTED:") ? Warn :
            s.Contains("[OK]") || s.Contains("STATE:LOGIN_COMPLETE") || s.Contains("STATE:CONNECTED") ? Ok :
            s.Contains("[OUTPUT]") ? Dim :
            s.StartsWith("LumenBox:") || s.Contains("LumenBox (Session):") || s.StartsWith("Module:") || s.StartsWith("PowerShell exit code") ? Info :
            Normal;
        return new Line(s, b);
    }

    private IEnumerable<Line> Visible()
    {
        var q = SearchBox.Text.Trim();
        return q.Length == 0 ? _all : _all.Where(l => l.Text.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyFilter(bool scrollToEnd)
    {
        var shown = Visible().ToList();
        Lines.ItemsSource = shown;
        var q = SearchBox.Text.Trim();
        CountText.Text = q.Length == 0 ? L.T("{0} lines", _all.Count) : L.T("{0} of {1} lines contain “{2}”", shown.Count, _all.Count, q);
        if (scrollToEnd && shown.Count > 0) Lines.ScrollIntoView(shown[^1]);
    }

    private bool AtEnd()
    {
        var sv = FindScrollViewer(Lines);
        return sv is null || sv.VerticalOffset >= sv.ScrollableHeight - 1;
    }

    private static System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject d)
    {
        if (d is System.Windows.Controls.ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter(scrollToEnd: false);
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyLines(Visible());

    // Ctrl+C copies the selected lines; Ctrl+F goes to search.
    private void Lines_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.C && Lines.SelectedItems.Count > 0)
        {
            var order = Lines.Items.Cast<Line>().ToList();
            CopyLines(Lines.SelectedItems.Cast<Line>().OrderBy(order.IndexOf));
            e.Handled = true;
        }
        else if (e.Key == Key.F) { SearchBox.Focus(); e.Handled = true; }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    private void CopyLines(IEnumerable<Line> lines)
    {
        try { Clipboard.SetText(string.Join(Environment.NewLine, lines.Select(l => l.Text))); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t copy"), ex.Message, L.T("OK")); }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_path}\"") { UseShellExecute = false }); }
        catch (Exception ex) { DarkDialog.Show(this, L.T("I couldn’t open the folder"), ex.Message, L.T("OK")); }
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Load(scrollToEnd: AtEnd());
}
