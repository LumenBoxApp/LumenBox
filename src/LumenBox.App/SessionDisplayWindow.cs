using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Configures a Session user's RDP desktop resolution, native DPI scale, and GPU render adapter.</summary>
sealed class SessionDisplayWindow : ToolWindow
{
    private static readonly (string Label, int? W, int? H)[] Presets =
    [
        ("Automatic (match Moonlight)", null, null),
        ("1280 × 720 (720p)", 1280, 720),
        ("1600 × 900 (900p)", 1600, 900),
        ("1920 × 1080 (1080p)", 1920, 1080),
        ("2560 × 1440 (1440p)", 2560, 1440),
        ("3840 × 2160 (4K)", 3840, 2160),
    ];

    private static readonly (string Label, int? Scale)[] ScalePresets =
    [
        ("Automatic (100% 1080p · 125% 2K · 150% 4K)", null),
        ("100%", 100),
        ("125%", 125),
        ("150%", 150),
        ("175%", 175),
        ("200%", 200),
    ];

    private readonly InstanceCard _card;
    private readonly Choice<int> _choice;
    private readonly ComboBox _scaleCombo;
    private readonly ComboBox _gpuCombo;

    public SessionDisplayWindow(InstanceCard card, IReadOnlyList<string>? renderAdapters = null)
        : base(L.T("Display settings"), "\uE7F4", 480)
    {
        _card = card;
        int? curW = card.Status?.SessionWidth;
        int? curH = card.Status?.SessionHeight;
        int? curScale = card.Status?.SessionScale;
        string? curGpu = card.Status?.RenderAdapter;
        var resText = curW is int w && curH is int h ? $"{w}×{h}" : L.T("Automatic");
        var scaleText = curScale is int sc ? $"{sc}%" : L.T("Automatic");
        var gpuText = string.IsNullOrWhiteSpace(curGpu) ? L.T("Automatic") : curGpu;
        Subtitle.Text = $"{card.Title}  ·  {resText}  ·  {scaleText}  ·  {gpuText}";

        int idx = Array.FindIndex(Presets, p => p.W == curW && p.H == curH);
        if (idx < 0) idx = 0;

        Body.Children.Add(Label(L.T("SESSION DESKTOP RESOLUTION")));
        _choice = new Choice<int>(Presets.Select((p, i) => (i == 0 ? L.T(p.Label) : p.Label, i)), idx);
        _choice.Panel.Columns = 1;
        _choice.Panel.Rows = Presets.Length;
        Body.Children.Add(_choice.Panel);

        Body.Children.Add(Label(L.T("DISPLAY SCALE"), top: 14));
        _scaleCombo = new ComboBox
        {
            Style = (Style)Application.Current.FindResource("DarkCombo"),
            Margin = new Thickness(0, 6, 0, 4),
        };
        AutomationProperties.SetName(_scaleCombo, L.T("Display scale"));
        int scaleIdx = 0;
        for (int i = 0; i < ScalePresets.Length; i++)
        {
            _scaleCombo.Items.Add(i == 0 ? L.T(ScalePresets[i].Label) : ScalePresets[i].Label);
            if (ScalePresets[i].Scale == curScale) scaleIdx = i;
        }
        _scaleCombo.SelectedIndex = scaleIdx;
        Body.Children.Add(_scaleCombo);
        Body.Children.Add(Hint(L.T("Applies native Windows DPI scaling live (Windows locks its own Scale menu inside remote sessions)."), bottom: 8));

        Body.Children.Add(Label(L.T("RENDER ADAPTER"), top: 6));
        _gpuCombo = new ComboBox
        {
            Style = (Style)Application.Current.FindResource("DarkCombo"),
            Margin = new Thickness(0, 6, 0, 4),
        };
        AutomationProperties.SetName(_gpuCombo, L.T("Render adapter"));
        _gpuCombo.Items.Add(L.T("Automatic"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gpu in renderAdapters ?? [])
        {
            if (!string.IsNullOrWhiteSpace(gpu) && seen.Add(gpu))
                _gpuCombo.Items.Add(gpu);
        }
        int gpuIdx = 0;
        if (!string.IsNullOrWhiteSpace(curGpu))
        {
            if (seen.Add(curGpu))
                _gpuCombo.Items.Add(curGpu);
            for (int i = 1; i < _gpuCombo.Items.Count; i++)
            {
                if (string.Equals(_gpuCombo.Items[i] as string, curGpu, StringComparison.OrdinalIgnoreCase))
                {
                    gpuIdx = i;
                    break;
                }
            }
        }
        _gpuCombo.SelectedIndex = gpuIdx;
        Body.Children.Add(_gpuCombo);
        Body.Children.Add(Hint(L.T("Choose which GPU renders and encodes this user’s session, or leave on Automatic.")));

        if (card.IsRunning)
            Body.Children.Add(Hint(L.T("Resolution matches Moonlight automatically when connecting. Changing the render adapter restarts Sunshine without closing the session.")));

        var save = Lockable(Btn(L.T("Save"), "PrimaryButton"));
        save.IsDefault = true;
        save.Click += (_, _) => _ = SaveAsync();
        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        cancel.Click += (_, _) => Close();
        Buttons.Children.Add(save);
        Buttons.Children.Add(cancel);
    }

    private async Task SaveAsync()
    {
        var (_, w, h) = Presets[_choice.Value];
        int? scale = _scaleCombo.SelectedIndex >= 0 && _scaleCombo.SelectedIndex < ScalePresets.Length
            ? ScalePresets[_scaleCombo.SelectedIndex].Scale
            : null;
        var adapter = _gpuCombo.SelectedIndex > 0 ? (_gpuCombo.SelectedItem as string ?? "") : "";
        Busy = true;
        _choice.IsEnabled = false;
        _scaleCombo.IsEnabled = false;
        _gpuCombo.IsEnabled = false;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SetDisplay, _card.Name)
            {
                Width = w ?? 0,
                Height = h ?? 0,
                Scale = scale ?? 0,
                RenderAdapter = adapter,
            }, 15_000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not save display settings.")); return; }
            DialogResult = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy = false; _choice.IsEnabled = true; _scaleCombo.IsEnabled = true; _gpuCombo.IsEnabled = true; }
    }
}
