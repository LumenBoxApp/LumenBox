using System.Windows;
using System.Windows.Controls;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// CPU limit and priority of a user. The GPU can't be limited: GPU-PV shares the whole GPU among the VMs without quotas
/// (that is what lets every user play with the full GPU).
/// </summary>
sealed class LimitsWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly Choice<int> _limit;
    private readonly Choice<string> _prio;

    public LimitsWindow(InstanceCard card) : base(L.T("Limits of “{0}”", card.Title), "", 520)
    {
        _card = card;
        var s = card.Status!;
        Subtitle.Text = L.T("So one user doesn’t slow the others down.");
        Body.Children.Add(Label(L.T("Maximum CPU")));
        int cur = s.CpuLimit;
        var options = new List<int> { 25, 50, 75, 100 };
        if (!options.Contains(cur))
        {
            int idx = options.FindIndex(o => o > cur);
            if (idx < 0) options.Add(cur);
            else options.Insert(idx, cur);
        }
        _limit = new Choice<int>(options.Select(o => (o == 100 ? L.T("No limit") : $"{o} %", o)), cur);
        Body.Children.Add(_limit.Panel);
        Body.Children.Add(Hint(L.T("Of its {0} CPUs. With a limit it never uses more, even if the PC is idle.", s.Cpu ?? 0)));
        Body.Children.Add(Label(L.T("Priority")));
        _prio = new Choice<string>([(L.T("Low"), "Low"), (L.T("Normal"), "Normal"), (L.T("High"), "High")], s.CpuPriority);
        Body.Children.Add(_prio.Panel);
        Body.Children.Add(Hint(L.T("When the PC is busy, users with more priority get the CPU first. Whoever is playing always gets a little more (game mode).")));
        Body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 16),
            Background = (System.Windows.Media.Brush)Res["Panel"], BorderBrush = (System.Windows.Media.Brush)Res["Line"], BorderThickness = new Thickness(1),
            Child = Text(L.T("The GPU can’t be limited per user: Windows shares the whole GPU among the VMs (GPU-PV) without quotas. To keep RAM in check, use “RAM and CPU” on the card."), 12, "Muted"),
        });
        var ok = Lockable(Btn(L.T("Save"), "PrimaryButton"), () => _limit.Value != s.CpuLimit || _prio.Value != s.CpuPriority);
        ok.IsDefault = true;
        ok.Click += async (_, _) => await SaveAsync();
        _limit.Changed += RefreshEnabled;
        _prio.Changed += RefreshEnabled;
        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        Buttons.Children.Add(ok);
        Buttons.Children.Add(cancel);
        RefreshEnabled();
    }

    private async Task SaveAsync()
    {
        HideStatus();
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.Limits, _card.Name) { CpuLimit = _limit.Value, CpuPriority = _prio.Value });
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
