using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Per-session controller isolation viewer and assignment tool (DEVPKEY_Device_SessionId):
/// shows physical and virtual (ViGEmBus) controllers, their active Windows SessionId,
/// and lets the user pin any controller to the host console, a specific Session user, or automatic mode.
/// </summary>
sealed class ControllersWindow : ToolWindow
{
    private readonly IReadOnlyList<string> _sessionUsers;
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = new()
    {
        FontSize = 12.5, Foreground = (Brush)Res["Muted"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8),
    };

    public ControllersWindow(IReadOnlyList<string> sessionUsers) : base(L.T("Controllers"), "\uE7FC", 600)
    {
        _sessionUsers = sessionUsers;
        Subtitle.Text = L.T("Physical controllers stay on your PC while Windows user sessions are running; virtual ViGEmBus controllers are isolated per streaming session.");
        Body.Children.Add(_empty);
        Body.Children.Add(_list);

        var refresh = Lockable(Btn(L.T("Refresh"), "BaseButton", "\uE72C"));
        refresh.Click += (_, _) => _ = LoadAsync();
        var close = Lockable(Btn(L.T("Close")));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        Buttons.Children.Add(refresh);
        Buttons.Children.Add(close);
        Loaded += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Gamepads), 8000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not list controllers.")); return; }
            var pads = JsonSerializer.Deserialize<List<GamepadInfo>>(r.Message ?? "[]", Protocol.Json) ?? [];
            Render(pads);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Render(List<GamepadInfo> pads)
    {
        ClearPanel(_list);
        if (pads.Count == 0)
        {
            _empty.Text = L.T("No physical or virtual (ViGEmBus) controllers detected right now.");
            _empty.Visibility = Visibility.Visible;
            return;
        }
        _empty.Visibility = Visibility.Collapsed;

        foreach (var g in pads)
        {
            var sessionBadge = g.SessionId is uint sid
                ? L.T("Isolated · Session #{0}", sid)
                : L.T("Shared (all sessions)");
            var kindText = g.IsVirtual ? L.T("Virtual (ViGEmBus)") : L.T("Physical controller");

            var dock = new DockPanel();
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            AddAssignBtn(actions, g, "", L.T("Auto"));
            AddAssignBtn(actions, g, "console", L.T("This PC"));
            foreach (var u in _sessionUsers)
                AddAssignBtn(actions, g, u, u);
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            info.Children.Add(new TextBlock { Text = g.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(new TextBlock { Text = $"{kindText}  ·  {sessionBadge}", FontSize = 11.5, Foreground = (Brush)Res["Muted"], Margin = new Thickness(0, 2, 0, 0) });
            dock.Children.Add(info);

            var card = new Border
            {
                Background = (Brush)Res["Panel"],
                BorderBrush = (Brush)Res["Line"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 8),
                Child = dock,
            };
            _list.Children.Add(card);
        }
    }

    private void AddAssignBtn(Panel panel, GamepadInfo g, string target, string label)
    {
        bool active = string.Equals(g.AssignedTo, target, StringComparison.OrdinalIgnoreCase);
        var b = Lockable(new Button
        {
            Content = label,
            Style = (Style)FindResource("BaseButton"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(6, 2, 0, 2),
            FontSize = 11.5,
        });
        if (active)
        {
            b.BorderBrush = (Brush)Res["Cyan"];
            b.Foreground = (Brush)Res["Cyan"];
        }
        b.Click += async (_, _) => await AssignAsync(g.InstanceId, target);
        panel.Children.Add(b);
    }

    private async Task AssignAsync(string instanceId, string target)
    {
        Busy = true;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.AssignGamepad) { GamepadId = instanceId, GamepadTarget = target }, 8000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not update controller isolation.")); return; }
            if (r.Message is { Length: > 0 }) ShowOk(r.Message);
            await LoadAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy = false; }
    }
}
