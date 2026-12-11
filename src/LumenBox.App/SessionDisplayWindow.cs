using System.Windows;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Lets the user choose the RDP desktop resolution for a Session user.</summary>
sealed class SessionDisplayWindow : ToolWindow
{
    private static readonly (string Label, int W, int H)[] Presets =
    [
        ("1280 × 720 (720p)", 1280, 720),
        ("1600 × 900 (900p)", 1600, 900),
        ("1920 × 1080 (1080p)", 1920, 1080),
        ("2560 × 1440 (1440p)", 2560, 1440),
        ("3840 × 2160 (4K)", 3840, 2160),
    ];

    private readonly InstanceCard _card;
    private readonly Choice<int> _choice;

    public SessionDisplayWindow(InstanceCard card) : base(L.T("Display resolution"), "\uE7F4", 460)
    {
        _card = card;
        int curW = card.Status?.SessionWidth ?? 1920;
        int curH = card.Status?.SessionHeight ?? 1080;
        Subtitle.Text = $"{card.Title}  ·  {curW}×{curH}";

        int idx = Array.FindIndex(Presets, p => p.W == curW && p.H == curH);
        if (idx < 0) idx = 2; // 1080p default

        Body.Children.Add(Label(L.T("SESSION DESKTOP RESOLUTION")));
        _choice = new Choice<int>(Presets.Select((p, i) => (p.Label, i)), idx);
        _choice.Panel.Columns = 1;
        _choice.Panel.Rows = Presets.Length;
        Body.Children.Add(_choice.Panel);

        if (card.IsRunning)
            Body.Children.Add(Hint(L.T("Changing the resolution restarts the Windows session to apply it.")));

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
        Busy = true;
        _choice.IsEnabled = false;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SetDisplay, _card.Name) { Width = w, Height = h }, 15_000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not change the resolution.")); return; }
            DialogResult = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy = false; _choice.IsEnabled = true; }
    }
}
