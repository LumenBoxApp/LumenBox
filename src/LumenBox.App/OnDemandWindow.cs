using System.Windows;
using System.Windows.Controls;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Start on demand (Moonlight's Wake-on-LAN starts the user) and shut down when nobody plays for a while: users only use the
/// PC while someone plays.
/// </summary>
sealed class OnDemandWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly bool _isSession;
    private readonly Toggle? _wake;
    private readonly Choice<int> _idle;

    public OnDemandWindow(InstanceCard card)
        : base(card.IsSession ? L.T("Shut down when idle") : L.T("Start and shut down by itself"), "", 540)
    {
        _card = card;
        var s = card.Status!;
        _isSession = card.IsSession;
        Subtitle.Text = card.Title;
        if (!_isSession)
        {
            _wake = new Toggle(L.T("Start it when Moonlight asks for it (Wake-on-LAN)"), s.OnDemand);
            Body.Children.Add(_wake.Button);
            Body.Children.Add(Hint(L.T("If it is off, Moonlight shows it as offline: use “Wake PC” on it in Moonlight (right click, or a long press on the phone) and LumenBox starts it (about a minute). Moonlight learns its address when it is paired while it is on{0}.",
                s.Mac is { Length: > 0 } mac ? L.T(" (MAC {0})", mac.Replace('-', ':')) : "")));
        }
        Body.Children.Add(Label(L.T("Shut down when nobody plays for"), _isSession ? 0 : 6));
        int cur = s.IdleMinutes;
        var options = new List<int> { 0, 15, 30, 60, 120 };
        if (!options.Contains(cur)) options.Add(cur);
        _idle = new Choice<int>(options.OrderBy(o => o == 0 ? int.MaxValue : o).Select(o => (o == 0 ? L.T("Never") : o < 60 ? L.T("{0} min", o) : L.T("{0} h", o / 60.0), o)), cur);
        Body.Children.Add(_idle.Panel);
        Body.Children.Add(Hint(_isSession
            ? L.T("It counts from when the session starts or from when the last person stops playing, and signs out the Windows session cleanly.")
            : L.T("It counts from when it starts or from when the last person stops playing, and it shuts down cleanly. It needs this user’s LumenBox to be up to date (to know whether someone plays)."), 16));
        var ok = Lockable(Btn(L.T("Save"), "PrimaryButton"), () => (_wake is not null && _wake.IsOn != s.OnDemand) || _idle.Value != s.IdleMinutes);
        ok.IsDefault = true;
        ok.Click += async (_, _) => await SaveAsync();
        if (_wake is not null) _wake.Changed += RefreshEnabled;
        _idle.Changed += RefreshEnabled;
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
        var req = new PipeRequest(Commands.OnDemand, _card.Name) { IdleMinutes = _idle.Value };
        if (!_isSession && _wake is not null) req.Enabled = _wake.IsOn;
        var r = await SendAsync(req);
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
