using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Base of the small windows built in code (snapshots, backups, limits...): header with an icon, a body, a message line and
/// the buttons, in the app's style. While <see cref="Busy"/> is on, the window can't be closed.
/// </summary>
class ToolWindow : Window
{
    private static readonly System.Windows.Media.Imaging.BitmapImage AppIcon = LoadIcon();
    private static System.Windows.Media.Imaging.BitmapImage LoadIcon()
    {
        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri("pack://application:,,,/Assets/LumenBox.ico");
        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    protected static ResourceDictionary Res => Application.Current.Resources;
    protected readonly StackPanel Body = new();
    protected readonly StackPanel Buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Border _status = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 14) };
    private readonly TextBlock _statusText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    protected readonly TextBlock Subtitle = new() { FontSize = 12, Foreground = (Brush)Res["Muted"], TextWrapping = TextWrapping.Wrap };
    private bool _busy;

    protected ToolWindow(string title, string glyph, double width = 500)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(380, SystemParameters.WorkArea.Height - 48);
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)Res["WindowBackground"];
        FontFamily = (FontFamily)Res["UiFont"];
        Icon = AppIcon;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Closing += (_, e) => e.Cancel = _busy;
        SizeChanged += (_, _) => KeepOnScreen();

        var root = new Grid { Margin = new Thickness(26, 22, 26, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var icon = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(12), Background = (Brush)Res["BrandGradient"], Margin = new Thickness(0, 0, 12, 0) };
        icon.Child = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 17, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(Subtitle);
        head.Children.Add(titles);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = Body,
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        _status.Child = _statusText;
        Grid.SetRow(_status, 2);
        root.Children.Add(_status);
        Grid.SetRow(Buttons, 3);
        root.Children.Add(Buttons);
        Content = root;
    }

    /// <summary>Content that loads once the window is open makes it grow downwards: moves it up if its buttons would end up off the screen.</summary>
    private void KeepOnScreen()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var scale = target.TransformFromDevice.M22;
        var bottom = area.Bottom * scale;
        if (Top + ActualHeight > bottom) Top = Math.Max(area.Top * scale, bottom - ActualHeight);
    }

    /// <summary>While on, the buttons marked with <see cref="Lockable"/> are disabled and the window doesn't close.</summary>
    protected bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            Cursor = value ? Cursors.Wait : null;
            foreach (var b in _lockable) b.IsEnabled = !value && (b.Tag as Func<bool>)?.Invoke() != false;
            OnBusyChanged();
        }
    }

    protected virtual void OnBusyChanged() { }

    private readonly List<Control> _lockable = [];

    /// <summary>The control is disabled while busy; with <paramref name="enabled"/>, also when it returns false.</summary>
    protected T Lockable<T>(T c, Func<bool>? enabled = null) where T : Control
    {
        c.Tag = enabled;
        _lockable.Add(c);
        return c;
    }

    /// <summary>Re-evaluates which controls are enabled.</summary>
    protected void RefreshEnabled() { foreach (var b in _lockable) b.IsEnabled = !_busy && (b.Tag as Func<bool>)?.Invoke() != false; }

    /// <summary>Clears a panel and removes any lockable controls inside it so rebuilt lists don't retain stale buttons.</summary>
    protected void ClearPanel(Panel panel)
    {
        if (_lockable.Count > 0 && panel.Children.Count > 0)
        {
            var removed = new HashSet<DependencyObject>();
            CollectLogicalTree(panel, removed);
            _lockable.RemoveAll(removed.Contains);
        }
        panel.Children.Clear();
    }

    private static void CollectLogicalTree(DependencyObject root, HashSet<DependencyObject> set)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject d && set.Add(d))
                CollectLogicalTree(d, set);
        }
    }

    protected void ShowError(string text) => ShowStatus("✖  " + text, "#FF5C7A");
    protected void ShowOk(string text) => ShowStatus("✔  " + text, "#2EF2B8");
    protected void ShowInfo(string text) => ShowStatus(text, "#8A93B2");
    protected void HideStatus() => _status.Visibility = Visibility.Collapsed;

    private void ShowStatus(string text, string color)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        _statusText.Text = text;
        _statusText.Foreground = new SolidColorBrush(c);
        _status.Background = new SolidColorBrush(Color.FromArgb(0x14, c.R, c.G, c.B));
        _status.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, c.R, c.G, c.B));
        _status.Visibility = Visibility.Visible;
    }

    // ── Pieces ──

    protected static TextBlock Label(string text, double top = 0) =>
        new() { Text = text.ToUpper(L.Culture), Style = (Style)Res["Label"], Margin = new Thickness(0, top, 0, 3) };

    protected static TextBlock Hint(string text, double bottom = 14) =>
        new() { Text = text, FontSize = 11.5, Foreground = (Brush)Res["Faint"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, bottom) };

    protected static TextBlock Text(string text, double size = 13, string? brush = null) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Res[brush ?? "Text"] };

    protected static TextBox Field(string label, string initial = "", int max = 200)
    {
        var t = new TextBox { Style = (Style)Res["Field"], Text = initial, MaxLength = max };
        AutomationProperties.SetName(t, label);
        return t;
    }

    protected static PasswordBox Password(string label)
    {
        var p = new PasswordBox { Style = (Style)Res["PasswordField"], MaxLength = 128 };
        AutomationProperties.SetName(p, label);
        return p;
    }

    protected static Button Btn(string text, string style = "BaseButton", string? glyph = null, string? glyphBrush = null)
    {
        var b = new Button { Style = (Style)Res[style] };
        AutomationProperties.SetName(b, text);
        if (glyph is null) { b.Content = text; return b; }
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0),
                                        Foreground = glyphBrush is null ? (style == "PrimaryButton" ? Brushes.White : (Brush)Res["Cyan"]) : (Brush)new BrushConverter().ConvertFromString(glyphBrush)! });
        sp.Children.Add(new TextBlock { Text = text, Foreground = style == "PrimaryButton" ? Brushes.White : style == "DangerButton" ? (Brush)new BrushConverter().ConvertFromString("#FF8FA3")! : (Brush)Res["Text"] });
        b.Content = sp;
        return b;
    }

    /// <summary>A row of options where one is chosen (like radio buttons, in the app's style).</summary>
    protected sealed class Choice<T>
    {
        public readonly UniformGrid Panel;
        private readonly List<(Button B, T V)> _items = [];
        public T Value { get; private set; }
        public event Action? Changed;

        public Choice(IEnumerable<(string Text, T Value)> items, T value)
        {
            Value = value;
            var list = items.ToList();
            Panel = new UniformGrid { Rows = 1, Columns = list.Count, Margin = new Thickness(0, 6, -6, 14) };
            foreach (var (text, v) in list)
            {
                var b = new Button { Content = text, Style = (Style)Res["BaseButton"], Padding = new Thickness(6, 8, 6, 8), Margin = new Thickness(0, 0, 6, 0) };
                AutomationProperties.SetName(b, text);
                b.Click += (_, _) => { Value = v; Paint(); Changed?.Invoke(); };
                _items.Add((b, v));
                Panel.Children.Add(b);
            }
            Paint();
        }

        public void Set(T value) { Value = value; Paint(); }

        public bool IsEnabled { set { foreach (var (b, _) in _items) b.IsEnabled = value; } }

        private void Paint()
        {
            foreach (var (b, v) in _items)
            {
                bool on = EqualityComparer<T>.Default.Equals(v, Value);
                b.BorderBrush = on ? (Brush)Res["Cyan"] : (Brush)Res["Line"];
                b.Foreground = on ? (Brush)Res["Cyan"] : (Brush)Res["Text"];
            }
        }
    }

    /// <summary>Text of a drive in the pickers: "E: · 812 GB free".</summary>
    protected static string DriveText(StorageDriveInfo d) =>
        L.T("{0} · {1} GB free", d.Letter, d.FreeGB.ToString("0", L.Culture)) + (d.IsDataDrive ? L.T(" (data folder)") : "");

    /// <summary>Choice of the drive for a user's disk; null if the PC has only one drive that can hold users.
    /// Its value is the letter ("E"), or null for the data folder's drive.</summary>
    protected static Choice<string?>? DriveChoice(string? current = null)
    {
        var drives = MainWindow.Drives;
        if (drives.Count < 2) return null;
        var c = new Choice<string?>(drives.Select(d => (DriveText(d), d.IsDataDrive ? null : (string?)d.Letter.TrimEnd(':'))), current);
        c.Panel.Columns = Math.Min(drives.Count, 2);
        c.Panel.Rows = 0;
        return c;
    }

    /// <summary>On/off switch with a text, like the card's “Start with Windows”.</summary>
    protected sealed class Toggle
    {
        public readonly Button Button;
        private readonly Border _track = new() { Width = 34, Height = 18, CornerRadius = new CornerRadius(9), Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        private readonly Ellipse _knob = new() { Width = 14, Height = 14 };
        public bool IsOn { get; private set; }
        public event Action? Changed;

        public Toggle(string text, bool on)
        {
            IsOn = on;
            Button = new Button { Style = (Style)Res["GhostButton"], Padding = new Thickness(0, 6, 0, 6), Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(Button, text);
            var dock = new DockPanel { LastChildFill = true };
            _track.Child = _knob;
            DockPanel.SetDock(_track, Dock.Right);
            dock.Children.Add(_track);
            dock.Children.Add(new TextBlock { Text = text, FontSize = 13, Foreground = (Brush)Res["Text"], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            Button.Content = dock;
            Button.Click += (_, _) => { IsOn = !IsOn; Paint(); Changed?.Invoke(); };
            Paint();
        }

        public void Set(bool on) { IsOn = on; Paint(); }

        private void Paint()
        {
            _track.Background = IsOn ? (Brush)Res["BrandGradientH"] : (Brush)Res["Line"];
            _knob.Fill = IsOn ? Brushes.White : (Brush)Res["Faint"];
            _knob.HorizontalAlignment = IsOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
    }

    /// <summary>Sends a request to the service; on failure it shows the error and returns null.</summary>
    protected async Task<PipeResponse?> SendAsync(PipeRequest req, int timeoutMs = 15_000)
    {
        try
        {
            var r = await PipeClient.SendAsync(req, timeoutMs);
            if (!r.Ok) { ShowError(r.Error ?? L.T("The service did not accept the action.")); return null; }
            return r;
        }
        catch (Exception ex) { ShowError(ex.Message); return null; }
    }
}
