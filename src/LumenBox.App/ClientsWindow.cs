using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Lists Moonlight clients paired with a user's Sunshine and allows unpairing them.</summary>
sealed class ClientsWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = new()
    {
        FontSize = 12.5, Foreground = (Brush)Res["Muted"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8),
    };

    public ClientsWindow(InstanceCard card) : base(L.T("Paired devices"), "\uE703", 500)
    {
        _card = card;
        Subtitle.Text = L.T("Moonlight devices paired with {0}", card.Title);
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
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Clients, _card.Name), 10_000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not list paired devices.")); return; }
            var clients = JsonSerializer.Deserialize<List<PairedClientInfo>>(r.Message ?? "[]", Protocol.Json) ?? [];
            Render(clients);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Render(List<PairedClientInfo> clients)
    {
        ClearPanel(_list);
        if (clients.Count == 0)
        {
            _empty.Text = L.T("No Moonlight devices are paired with this user yet.");
            _empty.Visibility = Visibility.Visible;
            return;
        }
        _empty.Visibility = Visibility.Collapsed;

        foreach (var c in clients)
        {
            var dock = new DockPanel();
            var unpair = Lockable(Btn(L.T("Unpair"), "DangerButton"));
            unpair.Padding = new Thickness(12, 6, 12, 6);
            unpair.Margin = new Thickness(8, 0, 0, 0);
            unpair.Click += async (_, _) => await UnpairAsync(c.Uuid);
            DockPanel.SetDock(unpair, Dock.Right);
            dock.Children.Add(unpair);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = c.Name, FontSize = 13, FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock { Text = c.Uuid, FontSize = 11, Foreground = (Brush)Res["Faint"], FontFamily = (FontFamily)Res["MonoFont"] });
            dock.Children.Add(info);

            _list.Children.Add(new Border
            {
                Background = (Brush)Res["Panel"],
                BorderBrush = (Brush)Res["Line"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Child = dock,
            });
        }
    }

    private async Task UnpairAsync(string uuid)
    {
        Busy = true;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.UnpairClient, _card.Name) { ClientUuid = uuid }, 10_000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not unpair that device.")); return; }
            if (r.Message is { Length: > 0 }) ShowOk(r.Message);
            await LoadAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy = false; }
    }
}
