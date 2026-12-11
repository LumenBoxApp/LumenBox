using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Usage graph of a user (the service keeps the last 6 hours, one point every 10 s): CPU and GPU in %, RAM in GB,
/// and the time someone was playing shaded.
/// </summary>
sealed class UsageWindow : ToolWindow
{
    private const double W = 620, H = 220;
    private static readonly Color CpuC = Color.FromRgb(0x1E, 0xE8, 0xFF), GpuC = Color.FromRgb(0x9B, 0x4D, 0xFF), RamC = Color.FromRgb(0x2E, 0xF2, 0xB8);
    private readonly InstanceCard _card;
    private readonly Canvas _chart = new() { Width = W, Height = H, ClipToBounds = true };
    private readonly Choice<int> _range;
    private readonly TextBlock _legend = Text("", 12, "Muted");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private List<HistoryPoint> _points = [];
    private bool _closed;

    public UsageWindow(InstanceCard card) : base(L.T("Usage of “{0}”", card.Title), "", 700)
    {
        _card = card;
        Subtitle.Text = L.T("The last hours, measured from the PC every 10 seconds. It starts again if the service restarts.");
        _range = new Choice<int>([(L.T("15 min"), 15), (L.T("1 hour"), 60), (L.T("6 hours"), 360)], 60);
        _range.Changed += Draw;
        Body.Children.Add(_range.Panel);
        var frame = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 10),
            Background = (Brush)Res["Panel"], BorderBrush = (Brush)Res["Line"], BorderThickness = new Thickness(1), Child = _chart,
        };
        Body.Children.Add(frame);
        var keys = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        keys.Children.Add(Key(CpuC, card.IsSession ? L.T("CPU (% of the PC)") : L.T("CPU (% of its CPUs)")));
        keys.Children.Add(Key(GpuC, L.T("GPU (%)")));
        keys.Children.Add(Key(RamC, card.IsSession ? L.T("RAM (of the PC)") : L.T("RAM (of its maximum)")));
        keys.Children.Add(Key(Color.FromArgb(0x55, CpuC.R, CpuC.G, CpuC.B), L.T("Someone playing")));
        Body.Children.Add(keys);
        _legend.Margin = new Thickness(0, 0, 0, 14);
        Body.Children.Add(_legend);
        var close = Btn(L.T("Close"));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        Buttons.Children.Add(close);
        _timer.Tick += async (_, _) => await LoadAsync();
        Loaded += async (_, _) => { await LoadAsync(); if (!_closed) _timer.Start(); };
        Closed += (_, _) => { _closed = true; _timer.Stop(); };
    }

    private static UIElement Key(Color c, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 0) };
        sp.Children.Add(new Rectangle { Width = 14, Height = 4, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(c), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        sp.Children.Add(Text(text, 12, "Muted"));
        return sp;
    }

    private async Task LoadAsync()
    {
        if (_closed) return;
        var r = await SendAsync(new PipeRequest(Commands.History, _card.Name));
        if (_closed || r is null) return;
        HideStatus();
        try { _points = JsonSerializer.Deserialize<List<HistoryPoint>>(r.Message ?? "[]", Protocol.Json) ?? []; }
        catch (JsonException ex) { ShowError(L.T("Invalid response: ") + ex.Message); return; }
        Draw();
    }

    private void Draw()
    {
        _chart.Children.Clear();
        var to = DateTime.UtcNow;
        var from = to.AddMinutes(-_range.Value);
        double X(DateTime t) => (t - from).TotalSeconds / (to - from).TotalSeconds * W;
        double Y(double frac) => H - 4 - Math.Clamp(frac, 0, 1) * (H - 8);

        // Grid: 25 / 50 / 75 %.
        foreach (var f in new[] { 0.25, 0.5, 0.75 })
            _chart.Children.Add(new Line { X1 = 0, X2 = W, Y1 = Y(f), Y2 = Y(f), Stroke = (Brush)Res["Line"], StrokeThickness = 1, StrokeDashArray = [3, 4] });

        var pts = _points.Where(p => p.T >= from.AddSeconds(-20)).OrderBy(p => p.T).ToList();
        if (pts.Count == 0)
        {
            var t = Text(L.T("No data yet: it is collected while the service runs."), 12.5, "Muted");
            Canvas.SetLeft(t, 12); Canvas.SetTop(t, H / 2 - 10);
            _chart.Children.Add(t);
            _legend.Text = "";
            return;
        }

        // Playing: shaded bands.
        DateTime? start = null;
        void Band(DateTime a, DateTime b) => _chart.Children.Add(Shade(X(a), X(b)));
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].Playing && start is null) start = pts[i].T;
            if (!pts[i].Playing && start is not null) { Band(start.Value, pts[i].T); start = null; }
        }
        if (start is not null) Band(start.Value, pts[^1].T);

        double memMB = _card.IsSession
            ? Math.Max(1024, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0))
            : (_card.Status?.MemoryGB ?? 8) * 1024.0;
        // The service measures CPU as % of the whole PC; for VMs it is shown over its own virtual CPUs, like the card.
        double scale = !_card.IsSession && _card.Status?.Cpu is int vc && vc > 0 ? Environment.ProcessorCount / (double)vc : 1;
        double? Cpu(HistoryPoint p) => p.Cpu is double c ? Math.Min(100, c * scale) : null;
        Series(pts, p => Cpu(p) / 100, CpuC, X, Y);
        Series(pts, p => p.Gpu / 100, GpuC, X, Y);
        Series(pts, p => p.RamMB is long mb ? mb / memMB : null, RamC, X, Y);

        var win = pts.Where(p => p.T >= from).ToList();
        string Avg(Func<HistoryPoint, double?> f) { var v = win.Select(f).Where(x => x is not null).ToList(); return v.Count == 0 ? "–" : v.Average()!.Value.ToString("0", L.Culture); }
        string Max(Func<HistoryPoint, double?> f) { var v = win.Select(f).Where(x => x is not null).ToList(); return v.Count == 0 ? "–" : v.Max()!.Value.ToString("0", L.Culture); }
        var ramMax = win.Where(p => p.RamMB is not null).Select(p => p.RamMB!.Value).DefaultIfEmpty(0).Max() / 1024.0;
        var played = TimeSpan.FromSeconds(win.Count(p => p.Playing) * 10);
        _legend.Text = L.T("CPU: average {0} %, peak {1} %  ·  GPU: average {2} %, peak {3} %  ·  RAM: peak {4} GB  ·  played {5}",
            Avg(Cpu), Max(Cpu), Avg(p => p.Gpu), Max(p => p.Gpu), ramMax.ToString("0.0", L.Culture),
            played.TotalMinutes < 60 ? L.T("{0} min", (int)played.TotalMinutes) : L.T("{0} h {1} min", (int)played.TotalHours, played.Minutes));
    }

    private static Rectangle Shade(double x1, double x2)
    {
        var r = new Rectangle { Width = Math.Max(2, x2 - x1), Height = H, Fill = new SolidColorBrush(Color.FromArgb(0x22, CpuC.R, CpuC.G, CpuC.B)) };
        Canvas.SetLeft(r, x1);
        return r;
    }

    private void Series(List<HistoryPoint> pts, Func<HistoryPoint, double?> f, Color c, Func<DateTime, double> x, Func<double, double> y)
    {
        // A gap of more than 30 s (service restarted, or the user was being created) cuts the line.
        var line = new Polyline { Stroke = new SolidColorBrush(c), StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
        DateTime? prev = null;
        foreach (var p in pts)
        {
            var v = f(p);
            if (v is null || (prev is DateTime pr && (p.T - pr).TotalSeconds > 30))
            {
                if (line.Points.Count > 1) _chart.Children.Add(line);
                line = new Polyline { Stroke = new SolidColorBrush(c), StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
            }
            if (v is double d) line.Points.Add(new Point(x(p.T), y(d)));
            prev = p.T;
        }
        if (line.Points.Count > 1) _chart.Children.Add(line);
    }
}
