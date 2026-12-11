using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// A user's snapshots: save the state of its disk and go back to it later (for example, before trying a mod or a driver).
/// Each snapshot only takes what changed since the previous one.
/// </summary>
sealed class SnapshotsWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly TextBox _label;
    private readonly StackPanel _list = new() { Margin = new Thickness(0, 6, 0, 14) };
    private readonly Toggle _saveCurrent = new(L.T("Before going back, save the current state as another snapshot"), true);
    private List<SnapshotInfo> _snaps = [];

    public SnapshotsWindow(InstanceCard card) : base(L.T("Snapshots of “{0}”", card.Title), "", 560)
    {
        _card = card;
        Subtitle.Text = L.T("Save how its Windows is now and go back to it whenever you want.");
        Body.Children.Add(Label(L.T("New snapshot")));
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 0) };
        var take = Lockable(Btn(L.T("Take snapshot"), "PrimaryButton", ""), () => _snaps.Count < 20);
        take.Margin = new Thickness(8, 6, 0, 14);
        take.Click += async (_, _) => await TakeAsync();
        DockPanel.SetDock(take, Dock.Right);
        row.Children.Add(take);
        _label = Field(L.T("Name"), "", 60);
        row.Children.Add(_label);
        Body.Children.Add(row);
        Body.Children.Add(Hint(card.IsRunning
            ? L.T("It is on: it shuts down cleanly, the snapshot is saved and it starts again (about a minute). Whoever is playing is cut off.")
            : L.T("It takes a few seconds. Each snapshot only takes up what changed since the previous one.")));
        Body.Children.Add(Label(L.T("Saved snapshots"), 6));
        Body.Children.Add(_list);
        Body.Children.Add(_saveCurrent.Button);
        var close = Btn(L.T("Close"));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        Buttons.Children.Add(close);
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.Snapshots, _card.Name));
        Busy = false;
        if (r is null) return;
        try { _snaps = JsonSerializer.Deserialize<List<SnapshotInfo>>(r.Message ?? "[]", Protocol.Json) ?? []; }
        catch (JsonException ex) { ShowError(L.T("Invalid response: ") + ex.Message); return; }
        ClearPanel(_list);
        if (_snaps.Count == 0) _list.Children.Add(Text(L.T("None yet."), 12.5, "Muted"));
        foreach (var s in _snaps.OrderByDescending(x => x.CreatedUtc)) _list.Children.Add(Row(s));
        RefreshEnabled();
    }

    private UIElement Row(SnapshotInfo s)
    {
        var b = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8),
                             Background = (Brush)Res["Panel"], BorderBrush = s.Current ? (Brush)Res["Cyan"] : (Brush)Res["Line"], BorderThickness = new Thickness(1) };
        var d = new DockPanel();
        var del = Lockable(Btn(L.T("Delete"), "GhostButton"));
        del.Margin = new Thickness(4, 0, -6, 0);
        del.Click += async (_, _) => await DeleteAsync(s);
        DockPanel.SetDock(del, Dock.Right);
        d.Children.Add(del);
        var back = Lockable(Btn(L.T("Go back to it"), "BaseButton", ""));
        back.Margin = new Thickness(8, 0, 0, 0);
        back.Padding = new Thickness(10, 6, 10, 6);
        back.Click += async (_, _) => await RestoreAsync(s);
        DockPanel.SetDock(back, Dock.Right);
        d.Children.Add(back);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(Text(L.Translate(s.Label), 13.5));
        var meta = s.CreatedUtc.ToLocalTime().ToString("g", L.Culture);
        if (s.SizeGB is double gb) meta += "  ·  " + L.T("{0} GB", gb.ToString("0.0", L.Culture));
        if (s.Current) meta += "  ·  " + L.T("its disk comes from this one");
        info.Children.Add(Text(meta, 11.5, "Muted"));
        d.Children.Add(info);
        b.Child = d;
        return b;
    }

    private async Task TakeAsync()
    {
        HideStatus();
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.Snapshot, _card.Name) { Label = _label.Text.Trim() });
        Busy = false;
        if (r is not null) { DialogResult = true; }
    }

    private async Task RestoreAsync(SnapshotInfo s)
    {
        var save = _saveCurrent.IsOn;
        var lost = save ? L.T("The current state is saved first as another snapshot, so nothing is lost.")
                        : L.T("Whatever changed since then (games, files, settings) is lost.");
        var on = _card.IsRunning ? " " + L.T("It is on: it shuts down cleanly first and starts again afterwards.") : "";
        if (!DarkDialog.Show(this, L.T("Go back to “{0}”?", L.Translate(s.Label)), lost + on, L.T("Go back"), L.T("Cancel"), danger: !save)) return;
        HideStatus();
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.SnapshotRestore, _card.Name) { SnapshotId = s.Id, SaveCurrent = save });
        Busy = false;
        if (r is not null) DialogResult = true;
    }

    private async Task DeleteAsync(SnapshotInfo s)
    {
        if (!DarkDialog.Show(this, L.T("Delete “{0}”?", L.Translate(s.Label)),
                L.T("You won’t be able to go back to it. Its disk itself doesn’t change: what the snapshot held is merged into the next one."),
                L.T("Delete"), L.T("Cancel"), danger: true)) return;
        HideStatus();
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.SnapshotDelete, _card.Name) { SnapshotId = s.Id });
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
