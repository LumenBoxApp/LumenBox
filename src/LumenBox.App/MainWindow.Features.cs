using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>The card's "More" menu, "Disconnect", the library and templates, the web panel and creating users from copies.</summary>
public partial class MainWindow
{
    private IReadOnlyCollection<string> Names() => _cards.Select(c => c.Name).ToList();

    private static MenuItem Item(string text, string glyph, Action click, bool enabled = true, string? tip = null)
    {
        var m = new MenuItem { Header = text, Tag = glyph, IsEnabled = enabled };
        if (tip is not null) { m.ToolTip = tip; ToolTipService.SetShowOnDisabled(m, true); }
        m.Click += (_, _) => click();
        return m;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card || card.Status is not { } s) return;
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        if (card.IsSession)
        {
            var sunLog = _lastList?.StorageRoot is { Length: > 0 } root
                ? System.IO.Path.Combine(root, "logs", card.Name, "sunshine.log")
                : null;
            menu.Items.Add(Item(L.T("Display settings…"), "\uE7F4", () => ShowTool(new SessionDisplayWindow(card, _lastList?.RenderAdapters)), card.CanChange));
            menu.Items.Add(Item(L.T("Apps…"), "\uE71D", () => ShowTool(new SessionAppsWindow(card)), card.CanMore));
            menu.Items.Add(Item(L.T("Paired devices…"), "\uE703", () => new ClientsWindow(card) { Owner = this }.Show(),
                card.IsRunning && s.Sunshine == SunshineStates.Listening));
            menu.Items.Add(Item(L.T("Sunshine web UI…"), "", () => new SunshineWebWindow(card) { Owner = this }.Show()));
            menu.Items.Add(Item(L.T("View Sunshine log…"), "\uE7BA",
                () => { if (sunLog is not null) new LogWindow($"{card.Title} · Sunshine", sunLog) { Owner = this }.Show(); },
                sunLog is not null && System.IO.File.Exists(sunLog)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(L.T("Shut down when idle…"), "\uE7E8", () => ShowTool(new OnDemandWindow(card)), card.CanMore));
            menu.Items.Add(Item(L.T("Usage graph…"), "\uE9D2", () => new UsageWindow(card) { Owner = this }.Show(), card.CanMore));
            menu.IsOpen = true;
            return;
        }
        var lib = _lastList?.Library;
        bool off = s.State == VmStates.Off;
        var change = card.CanChange;
        menu.Items.Add(Item(L.T("Snapshots…"), "\uE81C", () => ShowTool(new SnapshotsWindow(card)), change));
        menu.Items.Add(Item(L.T("Save as template…"), "\uE8F1", () => _ = SaveTemplateAsync(card), change));
        menu.Items.Add(Item(L.T("Make a copy…"), "\uE8C8", () => ShowTool(new CopyWindow(CopyWindow.Kind.Clone, card.Name, card.Title, Names())),
            change && off, off ? null : L.T("Shut it down first: its disk is copied with it off.")));
        menu.Items.Add(Item(L.T("Back up…"), "\uE78C", () => ShowTool(new BackupWindow(card)), change));
        if (Drives.Count > 1)
            menu.Items.Add(Item(L.T("Move to another drive…"), "", () => ShowTool(new MoveWindow(card)), change && lib?.EditingBy != card.Name));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(L.T("CPU limit and priority…"), "\uE9D9", () => ShowTool(new LimitsWindow(card)), change));
        menu.Items.Add(Item(L.T("Sunshine web UI…"), "", () => new SunshineWebWindow(card) { Owner = this }.Show()));
        menu.Items.Add(Item(L.T("Start and shut down by itself…"), "\uE7E8", () => ShowTool(new OnDemandWindow(card)), card.CanMore));
        menu.Items.Add(Item(L.T("Paired devices…"), "\uE703", () => new ClientsWindow(card) { Owner = this }.Show(),
            card.IsRunning && s.Sunshine == SunshineStates.Listening));
        menu.Items.Add(Item(L.T("Usage graph…"), "\uE9D2", () => new UsageWindow(card) { Owner = this }.Show(), card.CanMore));
        menu.Items.Add(new Separator());
        if (lib is null)
            menu.Items.Add(Item(L.T("Game library…"), "\uE7FC", () => Library_Click(this, new RoutedEventArgs())));
        else if (lib.EditingBy == card.Name)
            menu.Items.Add(Item(L.T("Finish editing the library"), "\uE73E", () => _ = FinishLibraryAsync(card), s.Operation is null));
        else
        {
            // Old guest files don't put the library on G: (the service refuses it too).
            bool oldGuest = s.Outdated.Contains(OutdatedParts.Guest);
            var updateFirst = L.T("Update it first (“Update” on its card): its LumenBox files are too old for the game library.");
            if (s.Library)
                menu.Items.Add(Item(L.T("Take the game library away"), "", () => _ = LibraryAsync(card, false), change && lib.EditingBy is null));
            else
                menu.Items.Add(Item(L.T("Give it the game library (G:)"), "", () => _ = LibraryAsync(card, true), change && !oldGuest, oldGuest ? updateFirst : null));
            menu.Items.Add(Item(L.T("Install games in the library…"), "", () => _ = EditLibraryAsync(card), change && off && lib.EditingBy is null && !oldGuest,
                lib.EditingBy is { } who ? L.T("“{0}” is already editing the library.", who) : oldGuest ? updateFirst : off ? null : L.T("Shut it down first.")));
        }
        menu.IsOpen = true;
    }

    private async void ShowTool(Window w)
    {
        w.Owner = this;
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    private async Task SendCardAsync(InstanceCard card, PipeRequest req, int timeoutMs = 15_000)
    {
        card.Sending = true;
        try
        {
            var r = await PipeClient.SendAsync(req, timeoutMs);
            card.SetLocalError(r.Ok ? null : r.Error ?? L.T("The service did not accept the action."));
        }
        catch (Exception ex) { card.SetLocalError(ex.Message); }
        finally { card.Sending = false; }
        await RefreshAsync();
    }

    private async Task SaveTemplateAsync(InstanceCard card)
    {
        var on = card.IsRunning ? " " + L.T("It is on: it shuts down cleanly, its disk is copied and it starts again.") : "";
        var name = DarkDialog.Prompt(this, L.T("Save “{0}” as a template", card.Title),
            L.T("New users made from the template start with everything this one has installed (Steam, games, settings), each with its own network, name and Sunshine. Its files are copied too: remove what is personal first.{0}", on),
            L.T("Template name"), card.Title, L.T("Save"), 60);
        if (string.IsNullOrWhiteSpace(name)) return;
        await SendCardAsync(card, new PipeRequest(Commands.Template, card.Name) { Label = name });
    }

    private async Task LibraryAsync(InstanceCard card, bool on)
    {
        var text = on
            ? L.T("At its next start it sees the game library as G:. Install the games in the library with “Install games”, not in this user.")
            : L.T("At its next start it no longer sees G:. The games in the library aren’t deleted.");
        if (!DarkDialog.Show(this, on ? L.T("Give the library to “{0}”?", card.Title) : L.T("Take the library away from “{0}”?", card.Title), text,
                on ? L.T("Give it") : L.T("Take it away"), L.T("Cancel"))) return;
        await SendCardAsync(card, new PipeRequest(Commands.Library, card.Name) { Enabled = on });
    }

    private async Task EditLibraryAsync(InstanceCard card)
    {
        if (!DarkDialog.Show(this, L.T("Install games in the library from “{0}”?", card.Title),
                L.T("It starts with the library writable. Get in through Moonlight, install or update the games on G: (for example, add G:\\ as a Steam library folder) and then use “Finish editing the library”. Meanwhile the other users can’t use the library."),
                L.T("Start editing"), L.T("Cancel"))) return;
        await SendCardAsync(card, new PipeRequest(Commands.LibraryEdit, card.Name));
    }

    private async Task FinishLibraryAsync(InstanceCard card)
    {
        var on = card.IsRunning ? L.T("It shuts down cleanly first (close the game installers before). ") : "";
        if (!DarkDialog.Show(this, L.T("Finish editing the library?"),
                on + L.T("Every user with the library gets the new games at its next start."), L.T("Finish"), L.T("Cancel"))) return;
        await SendCardAsync(card, new PipeRequest(Commands.LibraryDone, card.Name), 30_000);
    }

    private async void Kick_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not InstanceCard card) return;
        if (!DarkDialog.Show(this, L.T("Disconnect whoever is playing on “{0}”?", card.Title),
                L.T("Its Sunshine restarts, so the game session ends (the game itself stays open). They can connect again from Moonlight in a few seconds."),
                L.T("Disconnect"), L.T("Cancel"), danger: true)) return;
        await SendCardAsync(card, new PipeRequest(Commands.Rescue, card.Name) { Action = RescueActions.Sunshine }, 90_000);
    }

    private void Controllers_Click(object sender, RoutedEventArgs e)
    {
        var sessionUsers = _cards.Where(c => c.IsSession).Select(c => c.Name).ToList();
        ShowTool(new ControllersWindow(sessionUsers));
    }

    private async void Health_Click(object sender, RoutedEventArgs e)
    {
        new HealthWindow { Owner = this }.ShowDialog();
        await RefreshAsync();
    }

    private async void Library_Click(object sender, RoutedEventArgs e)
    {
        var w = new LibraryWindow(() => _lastList, Names) { Owner = this };
        w.ShowDialog();
        if (w.Changed) await RefreshAsync();
    }

    private async void WebPanel_Click(object sender, RoutedEventArgs e)
    {
        new WebPanelWindow(() => _lastList) { Owner = this }.ShowDialog();
        await RefreshAsync();
    }

    /// <summary>New user: an empty Windows, from a template or from a backup.</summary>
    private async void NewUser_Click(object sender, RoutedEventArgs e)
    {
        if (_lastList?.BaseImageReady != true) { await NewEmptyAsync(); return; }
        List<TemplateInfo> templates = [];
        if (_lastList?.TemplateCount > 0)
            try
            {
                var r = await PipeClient.SendAsync(new PipeRequest(Commands.Templates), 6000);
                if (r.Ok) templates = JsonSerializer.Deserialize<List<TemplateInfo>>(r.Message ?? "[]", Protocol.Json) ?? [];
            }
            catch { }
        var menu = new ContextMenu { PlacementTarget = NewUserButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item(L.T("New Windows…"), "\uE710", () => _ = NewEmptyAsync()));
        foreach (var t in templates)
            menu.Items.Add(Item(L.T("From the template “{0}”…", t.Label), "\uE8F1", () => ShowTool(new CopyWindow(CopyWindow.Kind.Template, t.Name, t.Label, Names()))));
        menu.Items.Add(Item(L.T("Restore a backup…"), "\uE777", () => ShowTool(new CopyWindow(CopyWindow.Kind.Backup, null, null, Names()))));
        menu.IsOpen = true;
    }

    private async Task NewEmptyAsync()
    {
        var w = new CreateWindow(Names().ToList(), _lastList?.StorageFreeGB, _lastList?.StorageDrive, _lastList?.Drives,
            _lastList?.BaseImageReady == true, _lastList?.LocalUsers, _lastList?.SessionCapabilities, _lastList?.RenderAdapters) { Owner = this };
        if (w.ShowDialog() == true) await RefreshAsync();
    }

    /// <summary>Dot of the "Web panel" button: green if it is on, violet if it also has a public link.</summary>
    private void UpdateWebPanelDot(ListResult list, string? webPanelUrl = null)
    {
        var on = list.WebPanel is { Enabled: true, Error: null };
        WebPanelDot.Fill = !on ? DotOffBrush : webPanelUrl is not null ? DotVioletBrush : DotGreenBrush;
    }
}
