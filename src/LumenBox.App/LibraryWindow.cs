using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// The shared game library (one disk with the games, G: in every user that has it: installed once, for everyone)
/// and the templates (users saved to create new ones from them).
/// </summary>
sealed class LibraryWindow : ToolWindow
{
    private readonly Func<ListResult?> _list;
    private readonly Func<IReadOnlyCollection<string>> _names;
    private readonly StackPanel _library = new();
    private readonly StackPanel _templates = new() { Margin = new Thickness(0, 6, 0, 10) };
    private readonly Choice<int> _size = new([(L.T("{0} GB", 256), 256), (L.T("{0} GB", 512), 512), (L.T("{0} TB", 1), 1024), (L.T("{0} TB", 2), 2048)], 1024);
    /// <summary>Something was started (the main window refreshes).</summary>
    public bool Changed { get; private set; }

    public LibraryWindow(Func<ListResult?> list, Func<IReadOnlyCollection<string>> names) : base(L.T("Library and templates"), "", 600)
    {
        _list = list;
        _names = names;
        Subtitle.Text = L.T("Install the games once for everyone, and create ready-made users.");
        Body.Children.Add(Label(L.T("Shared game library")));
        Body.Children.Add(_library);
        Body.Children.Add(Label(L.T("Templates"), 14));
        Body.Children.Add(Hint(L.T("Save a user as a template with “More” → “Save as template” on its card. New users made from it start with everything it had installed."), 8));
        Body.Children.Add(_templates);
        var restore = Lockable(Btn(L.T("Restore a backup…"), "BaseButton", ""));
        restore.HorizontalAlignment = HorizontalAlignment.Left;
        restore.Margin = new Thickness(0, 0, 0, 16);
        restore.Click += (_, _) =>
        {
            var w = new CopyWindow(CopyWindow.Kind.Backup, null, null, _names()) { Owner = this };
            if (w.ShowDialog() == true) { Changed = true; Close(); }
        };
        Body.Children.Add(restore);
        var close = Btn(L.T("Close"));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        Buttons.Children.Add(close);
        Loaded += async (_, _) => { DrawLibrary(); await LoadTemplatesAsync(); };
    }

    private Border Box(UIElement child) => new()
    {
        CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 6, 0, 8),
        Background = (Brush)Res["Panel"], BorderBrush = (Brush)Res["Line"], BorderThickness = new Thickness(1), Child = child,
    };

    private void DrawLibrary()
    {
        ClearPanel(_library);
        var l = _list();
        var lib = l?.Library;
        if (l?.LibraryOperation is { } op)
        {
            _library.Children.Add(Box(Text(op.Kind == OperationKinds.LibraryCreate ? L.T("Creating the library…") : L.T("Deleting the library…"), 13, "Muted")));
            return;
        }
        if (lib is null)
        {
            var sp = new StackPanel();
            sp.Children.Add(Text(L.T("A disk only for games, which every user you choose sees as G:. Install a game once (from any user, with “Install games”) and everyone has it, without taking up space again. Saves and settings stay in each user."), 12.5, "Muted"));
            sp.Children.Add(Label(L.T("Maximum size"), 12));
            sp.Children.Add(_size.Panel);
            var create = Lockable(Btn(L.T("Create the library"), "PrimaryButton", ""));
            create.HorizontalAlignment = HorizontalAlignment.Left;
            create.Click += async (_, _) =>
            {
                Busy = true;
                var r = await SendAsync(new PipeRequest(Commands.LibraryCreate) { SizeGB = _size.Value });
                Busy = false;
                if (r is not null) { Changed = true; ShowOk(L.T("Creating the library: it takes a few seconds.")); }
            };
            sp.Children.Add(create);
            sp.Children.Add(Hint(L.T("It only takes up on the PC what the games fill."), 0));
            _library.Children.Add(Box(sp));
            if (l?.LibraryLastResult is { Ok: false } bad) ShowError(bad.Message);
            return;
        }
        var info = new StackPanel();
        var parts = new List<string> { L.T("{0} GB maximum", lib.SizeGB) };
        if (lib.FileGB is double fg) parts.Add(L.T("takes {0} GB on the PC", fg.ToString("0.0", L.Culture)));
        parts.Add(L.T("version {0}", lib.Version));
        info.Children.Add(Text(string.Join("  ·  ", parts), 13));
        info.Children.Add(Text(lib.Users.Count == 0 ? L.T("No user has it yet: give it with “More” → “Game library” on a card.")
                                                    : L.T("Users with the library: {0}", string.Join(", ", lib.Users)), 12, "Muted"));
        if (lib.EditingBy is { } who)
            info.Children.Add(Text(L.T("“{0}” is installing games: when it finishes, use “More” → “Finish editing the library” on its card.", who), 12, "Cyan"));
        info.Children.Add(Hint(L.T("To add or update games: shut down every user with the library, and use “More” → “Install games in the library” on one of them. The others get the new games at their next start."), 8));
        var del = Lockable(Btn(L.T("Delete the library"), "DangerButton"), () => lib.Users.Count == 0 && lib.EditingBy is null);
        del.HorizontalAlignment = HorizontalAlignment.Left;
        del.Click += async (_, _) =>
        {
            if (!DarkDialog.Show(this, L.T("Delete the game library?"), L.T("All the games in it are deleted. This can’t be undone."),
                    L.T("Delete forever"), L.T("Cancel"), danger: true, typeToConfirm: L.T("delete"))) return;
            Busy = true;
            var r = await SendAsync(new PipeRequest(Commands.LibraryDelete));
            Busy = false;
            if (r is not null) { Changed = true; ShowOk(L.T("Deleting the library.")); }
        };
        info.Children.Add(del);
        _library.Children.Add(Box(info));
        RefreshEnabled();
    }

    private async Task LoadTemplatesAsync()
    {
        var r = await SendAsync(new PipeRequest(Commands.Templates));
        if (r is null) return;
        List<TemplateInfo> list;
        try { list = JsonSerializer.Deserialize<List<TemplateInfo>>(r.Message ?? "[]", Protocol.Json) ?? []; }
        catch (JsonException ex) { ShowError(L.T("Invalid response: ") + ex.Message); return; }
        ClearPanel(_templates);
        if (list.Count == 0) _templates.Children.Add(Text(L.T("None yet."), 12.5, "Muted"));
        foreach (var t in list) _templates.Children.Add(Row(t));
        RefreshEnabled();
    }

    private UIElement Row(TemplateInfo t)
    {
        var d = new DockPanel();
        var del = Lockable(Btn(L.T("Delete"), "GhostButton"), () => t.Users.Count == 0);
        del.Margin = new Thickness(4, 0, -6, 0);
        del.ToolTip = t.Users.Count > 0 ? L.T("Users made from it still use it: {0}", string.Join(", ", t.Users)) : null;
        ToolTipService.SetShowOnDisabled(del, true);
        del.Click += async (_, _) =>
        {
            if (!DarkDialog.Show(this, L.T("Delete the template “{0}”?", t.Label), L.T("New users can no longer be created from it. This can’t be undone."),
                    L.T("Delete"), L.T("Cancel"), danger: true)) return;
            Busy = true;
            var r = await SendAsync(new PipeRequest(Commands.TemplateDelete) { Template = t.Name }, 120_000);
            Busy = false;
            if (r is not null) { ShowOk(r.Message ?? ""); await LoadTemplatesAsync(); }
        };
        DockPanel.SetDock(del, Dock.Right);
        d.Children.Add(del);
        var use = Lockable(Btn(L.T("Create user"), "BaseButton", ""));
        use.Margin = new Thickness(8, 0, 0, 0);
        use.Padding = new Thickness(10, 6, 10, 6);
        use.Click += (_, _) =>
        {
            var w = new CopyWindow(CopyWindow.Kind.Template, t.Name, t.Label, _names()) { Owner = this };
            if (w.ShowDialog() == true) { Changed = true; Close(); }
        };
        DockPanel.SetDock(use, Dock.Right);
        d.Children.Add(use);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(Text(t.Label, 13.5));
        var meta = new List<string>();
        if (t.Source is { } src) meta.Add(L.T("from “{0}”", src));
        meta.Add(t.CreatedUtc.ToLocalTime().ToString("d", L.Culture));
        if (t.SizeGB is double gb) meta.Add(L.T("{0} GB", gb.ToString("0.0", L.Culture)));
        if (t.MemoryGB is int m) meta.Add(L.T("{0} GB RAM", m));
        if (t.Users.Count > 0) meta.Add(t.Users.Count == 1 ? L.T("1 user") : L.T("{0} users", t.Users.Count));
        info.Children.Add(Text(string.Join("  ·  ", meta), 11.5, "Muted"));
        d.Children.Add(info);
        return Box(d);
    }
}
