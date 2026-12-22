using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Host diagnostics modal: checks TermService, TermWrap, LumenRds, ViGEmBus, GPU NVENC, and storage with 1-click fixes.</summary>
sealed class HealthWindow : ToolWindow
{
    private readonly StackPanel _list = new();
    private readonly Button _fixAllBtn;
    private bool _hasFixable;

    public HealthWindow() : base(L.T("System health"), "\uE95E", 580)
    {
        Subtitle.Text = L.T("Checks host readiness for Windows user sessions, controllers, GPU encoding, and storage.");
        Body.Children.Add(_list);

        _fixAllBtn = Lockable(Btn(L.T("Fix all"), "PrimaryButton", "\uE90F"), () => _hasFixable);
        _fixAllBtn.Click += async (_, _) => await FixAsync("all");

        var refresh = Lockable(Btn(L.T("Refresh"), "BaseButton", "\uE72C"));
        refresh.Click += (_, _) => _ = LoadAsync();

        var close = Lockable(Btn(L.T("Close")));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();

        Buttons.Children.Add(_fixAllBtn);
        Buttons.Children.Add(refresh);
        Buttons.Children.Add(close);
        Loaded += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        Busy = true;
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.HealthCheck), 12_000);
            if (!r.Ok)
            {
                ShowError(r.Error ?? L.T("Could not run system health check."));
                return;
            }
            var items = JsonSerializer.Deserialize<List<HealthItem>>(r.Message ?? "[]", Protocol.Json) ?? [];
            Render(items);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            Busy = false;
            RefreshEnabled();
        }
    }

    private void Render(List<HealthItem> items)
    {
        ClearPanel(_list);
        _hasFixable = items.Any(i => i.Fixable);

        foreach (var item in items)
        {
            var colorHex = item.Status switch
            {
                "ok" => "#2EF2B8",
                "warn" => "#FFB547",
                _ => "#FF5C7A",
            };
            var statusColor = (Color)ColorConverter.ConvertFromString(colorHex);
            var statusBrush = new SolidColorBrush(statusColor);
            statusBrush.Freeze();

            var dock = new DockPanel();

            if (item.Fixable)
            {
                var fixBtn = Lockable(Btn(L.T(item.FixLabel ?? "Fix"), "BaseButton", "\uE90F"));
                fixBtn.Padding = new Thickness(12, 6, 12, 6);
                fixBtn.Margin = new Thickness(10, 0, 0, 0);
                fixBtn.Click += async (_, _) => await FixAsync(item.Id);
                DockPanel.SetDock(fixBtn, Dock.Right);
                dock.Children.Add(fixBtn);
            }

            var dot = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = statusBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = L.Translate(item.Name),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            info.Children.Add(new TextBlock
            {
                Text = L.Translate(item.Detail),
                FontSize = 11.5,
                Foreground = (Brush)Res["Muted"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });
            dock.Children.Add(info);

            _list.Children.Add(new Border
            {
                Background = (Brush)Res["Panel"],
                BorderBrush = item.Status == "error" ? statusBrush : (Brush)Res["Line"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 8),
                Child = dock,
            });
        }
    }

    private async Task FixAsync(string target)
    {
        Busy = true;
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.HealthFix) { Target = target }, 20_000);
            if (!r.Ok)
                ShowError(r.Error ?? L.T("Could not apply fix."));
            else if (r.Message is { Length: > 0 })
                ShowOk(r.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            Busy = false;
        }
        await LoadAsync();
    }
}
