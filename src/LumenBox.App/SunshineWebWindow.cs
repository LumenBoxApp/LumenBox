using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Shows where a user's Sunshine web UI is and its account, and opens it in the browser of this PC.</summary>
sealed class SunshineWebWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly TextBox _url = ReadOnly(L.T("Address"));
    private readonly TextBox _user = ReadOnly(L.T("User"));
    private readonly TextBox _pass = ReadOnly(L.T("Password"));
    private readonly Button _show, _open;
    private string _password = "";
    private bool _visible;

    public SunshineWebWindow(InstanceCard card) : base(L.T("Sunshine web UI"), "", 480)
    {
        _card = card;
        Subtitle.Text = L.T("Sunshine settings of {0}, from this PC", card.Title);

        Body.Children.Add(Label(L.T("Address")));
        Body.Children.Add(Row(_url, CopyBtn(() => _url.Text)));
        Body.Children.Add(Label(L.T("User"), top: 10));
        Body.Children.Add(Row(_user, CopyBtn(() => _user.Text)));
        Body.Children.Add(Label(L.T("Password"), top: 10));
        _show = Lockable(Btn(L.T("Show"), "BaseButton", ""));
        _show.Click += (_, _) => { _visible = !_visible; Paint(); };
        Body.Children.Add(Row(_pass, _show, CopyBtn(() => _password)));
        Body.Children.Add(Hint(L.T("The browser warns about the certificate the first time: Sunshine uses its own. LumenBox already pairs Moonlight for you, so you only need this to change Sunshine's settings."), 6));

        _open = Lockable(Btn(L.T("Open in the browser"), "PrimaryButton", ""), () => _url.Text.Length > 0);
        _open.Click += (_, _) => Open();
        var close = Lockable(Btn(L.T("Close")));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        close.Click += (_, _) => Close();
        _open.Margin = new Thickness(0, 0, 8, 0);
        Buttons.Children.Add(_open);
        Buttons.Children.Add(close);
        Loaded += (_, _) => _ = LoadAsync();
        Closed += (_, _) => { _password = ""; _pass.Text = ""; };
    }

    private static TextBox ReadOnly(string label)
    {
        var t = Field(label);
        t.IsReadOnly = true;
        t.FontFamily = (FontFamily)Res["MonoFont"];
        return t;
    }

    private Button CopyBtn(Func<string> text)
    {
        var b = Lockable(Btn(L.T("Copy"), "BaseButton", ""));
        b.Click += (_, _) =>
        {
            var s = text();
            if (s.Length == 0) return;
            try { Clipboard.SetText(s); ShowOk(L.T("Copied.")); }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        return b;
    }

    private static DockPanel Row(TextBox box, params Button[] buttons)
    {
        var dock = new DockPanel { LastChildFill = true };
        foreach (var b in buttons.Reverse())
        {
            b.Margin = new Thickness(8, 0, 0, 0);
            b.Padding = new Thickness(12, 6, 12, 6);
            DockPanel.SetDock(b, Dock.Right);
            dock.Children.Add(b);
        }
        dock.Children.Add(box);
        return dock;
    }

    private void Paint()
    {
        _pass.Text = _visible ? _password : new string('•', Math.Min(_password.Length, 16));
        if (_show.Content is StackPanel sp && sp.Children.Count == 2 && sp.Children[1] is TextBlock t)
            t.Text = _visible ? L.T("Hide") : L.T("Show");
        AutomationProperties.SetName(_show, _visible ? L.T("Hide") : L.T("Show"));
    }

    private async Task LoadAsync()
    {
        Busy = true;
        try
        {
            HideStatus();
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SunshineWeb, _card.Name), 10_000);
            if (!r.Ok) { ShowError(r.Error ?? L.T("Could not read Sunshine credentials.")); return; }
            var info = JsonSerializer.Deserialize<SunshineWebInfo>(r.Message ?? "{}", Protocol.Json) ?? new();
            _url.Text = info.Url ?? "";
            _user.Text = info.User;
            _password = info.Password;
            Paint();
            if (info.Url is null) ShowInfo(L.T("This user has no address yet: start it once."));
            else if (!_card.IsRunning) ShowInfo(L.T("It is off: start it to open its Sunshine."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { Busy = false; }
    }

    private void Open()
    {
        if (!Uri.TryCreate(_url.Text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }
}
