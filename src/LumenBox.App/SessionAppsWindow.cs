using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Manages Sunshine apps.json entries for a Session user (Desktop, Steam Big Picture, Playnite, or custom apps).</summary>
sealed class SessionAppsWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly List<SunshineAppEntry> _apps = [];
    private readonly StackPanel _list = new();
    private readonly Button _steamBtn;
    private readonly Button _playniteBtn;
    private readonly TextBox _customName;
    private readonly TextBox _customCmd;
    private readonly TextBox _customWorkDir;
    private readonly Button _saveBtn;

    public SessionAppsWindow(InstanceCard card) : base(L.T("Sunshine apps"), "\uE71D", 580)
    {
        _card = card;
        Subtitle.Text = L.T("Manage the apps shown in Moonlight for {0}.", card.Title);

        Body.Children.Add(Label(L.T("Quick presets")));
        var presets = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12) };
        _steamBtn = Lockable(Btn(L.T("Steam Big Picture"), "BaseButton", "\uE7FC"));
        _steamBtn.Margin = new Thickness(0, 0, 8, 6);
        _steamBtn.Click += (_, _) => TogglePreset("Steam Big Picture", "steam://open/bigpicture", null, "steam.png");
        presets.Children.Add(_steamBtn);

        _playniteBtn = Lockable(Btn(L.T("Playnite"), "BaseButton", "\uE7FC"));
        _playniteBtn.Margin = new Thickness(0, 0, 8, 6);
        _playniteBtn.Click += (_, _) => TogglePreset("Playnite", @"%LocalAppData%\Playnite\Playnite.FullscreenApp.exe", null, "box.png");
        presets.Children.Add(_playniteBtn);
        Body.Children.Add(presets);

        Body.Children.Add(Label(L.T("Configured apps")));
        Body.Children.Add(_list);

        Body.Children.Add(Label(L.T("Add custom app"), 8));
        var addBox = new Border
        {
            Background = (Brush)Res["Panel"],
            BorderBrush = (Brush)Res["Line"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 4, 0, 12),
        };
        var addStack = new StackPanel();
        _customName = Field(L.T("App name"), "", 80);
        _customCmd = Field(L.T("Command or executable path"), "", 400);
        _customWorkDir = Field(L.T("Working folder (optional)"), "", 400);

        addStack.Children.Add(Hint(L.T("App name (e.g. RetroArch, Chrome)"), 4));
        addStack.Children.Add(_customName);
        addStack.Children.Add(Hint(L.T("Command or executable path"), 4));
        addStack.Children.Add(_customCmd);
        addStack.Children.Add(Hint(L.T("Working folder (optional)"), 4));
        addStack.Children.Add(_customWorkDir);

        var addBtn = Lockable(Btn(L.T("Add app"), "BaseButton", "\uE710"));
        addBtn.HorizontalAlignment = HorizontalAlignment.Left;
        addBtn.Margin = new Thickness(0, 4, 0, 0);
        addBtn.Click += (_, _) => AddCustomApp();
        addStack.Children.Add(addBtn);

        addBox.Child = addStack;
        Body.Children.Add(addBox);

        _saveBtn = Lockable(Btn(L.T("Save"), "PrimaryButton", "\uE74E"));
        _saveBtn.Click += async (_, _) => await SaveAsync();

        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        cancel.Click += (_, _) => Close();

        Buttons.Children.Add(_saveBtn);
        Buttons.Children.Add(cancel);
        Loaded += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        Busy = true;
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SessionApps, _card.Name), 10_000);
            if (!r.Ok)
            {
                ShowError(r.Error ?? L.T("Could not load Sunshine apps."));
                return;
            }
            var loaded = JsonSerializer.Deserialize<List<SunshineAppEntry>>(r.Message ?? "[]", Protocol.Json) ?? [];
            _apps.Clear();
            _apps.AddRange(loaded);
            if (_apps.Count == 0)
                _apps.Add(new SunshineAppEntry { Name = "Desktop", ImagePath = "desktop.png" });
            Render();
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

    private void TogglePreset(string name, string cmd, string? workDir, string imagePath)
    {
        HideStatus();
        int idx = _apps.FindIndex(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            if (_apps.Count <= 1)
            {
                ShowError(L.T("At least one app must remain."));
                return;
            }
            _apps.RemoveAt(idx);
        }
        else
        {
            _apps.Add(new SunshineAppEntry
            {
                Name = name,
                Cmd = cmd,
                WorkingDir = workDir,
                ImagePath = imagePath,
            });
        }
        Render();
    }

    private void AddCustomApp()
    {
        HideStatus();
        var name = _customName.Text.Trim();
        var cmd = _customCmd.Text.Trim();
        var wd = _customWorkDir.Text.Trim();

        if (string.IsNullOrEmpty(name))
        {
            ShowError(L.T("Enter an app name."));
            return;
        }
        if (_apps.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError(L.T("An app with that name already exists."));
            return;
        }
        if (string.IsNullOrEmpty(cmd))
        {
            ShowError(L.T("Enter a command or executable path."));
            return;
        }

        _apps.Add(new SunshineAppEntry
        {
            Name = name,
            Cmd = cmd,
            WorkingDir = string.IsNullOrEmpty(wd) ? null : wd,
        });

        _customName.Text = "";
        _customCmd.Text = "";
        _customWorkDir.Text = "";
        Render();
    }

    private void Render()
    {
        ClearPanel(_list);

        UpdatePresetButton(_steamBtn, "Steam Big Picture");
        UpdatePresetButton(_playniteBtn, "Playnite");

        foreach (var app in _apps)
        {
            bool isDesktop = app.Name.Equals("Desktop", StringComparison.OrdinalIgnoreCase);
            var dock = new DockPanel();

            var removeBtn = Lockable(Btn(L.T("Remove"), "DangerButton"), () => !isDesktop && _apps.Count > 1);
            removeBtn.Padding = new Thickness(10, 5, 10, 5);
            removeBtn.Margin = new Thickness(10, 0, 0, 0);
            removeBtn.Click += (_, _) =>
            {
                _apps.Remove(app);
                Render();
            };
            DockPanel.SetDock(removeBtn, Dock.Right);
            dock.Children.Add(removeBtn);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = app.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var detail = string.IsNullOrWhiteSpace(app.Cmd)
                ? L.T("Windows desktop stream")
                : app.Cmd!;
            info.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = (Brush)Res["Muted"],
                FontFamily = (FontFamily)Res["MonoFont"],
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
            });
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

        RefreshEnabled();
    }

    private void UpdatePresetButton(Button btn, string name)
    {
        bool active = _apps.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        btn.BorderBrush = active ? (Brush)Res["Cyan"] : (Brush)Res["Line"];
        btn.Foreground = active ? (Brush)Res["Cyan"] : (Brush)Res["Text"];
    }

    private async Task SaveAsync()
    {
        Busy = true;
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SaveSessionApps, _card.Name) { Apps = _apps }, 12_000);
            if (!r.Ok)
            {
                ShowError(r.Error ?? L.T("Could not save Sunshine apps."));
                return;
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            Busy = false;
        }
    }
}
