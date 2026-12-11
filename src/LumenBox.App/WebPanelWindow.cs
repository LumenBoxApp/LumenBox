using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Web panel: see the users and start, shut down or restart them from the phone's browser. At home with the PC's address;
/// from outside with a temporary public link (Cloudflare quick tunnel, opened by this app). Always with a password.
/// </summary>
sealed class WebPanelWindow : ToolWindow
{
    private readonly Func<ListResult?> _list;
    private readonly Toggle _on;
    private readonly TextBox _port;
    private readonly PasswordBox _pass1 = Password(L.T("New password")), _pass2 = Password(L.T("Repeat the password"));
    private readonly StackPanel _links = new();
    private readonly Image _qr = new() { Width = 168, Height = 168, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _passLabel;
    private WebPanelInfo _info;

    public WebPanelWindow(Func<ListResult?> list) : base(L.T("Web panel"), "", 600)
    {
        _list = list;
        _info = list()?.WebPanel ?? new WebPanelInfo { Port = 47200 };
        Subtitle.Text = L.T("Your users from the phone’s browser: who is playing, start, shut down and restart.");
        _on = new Toggle(L.T("Web panel on"), _info.Enabled);
        Body.Children.Add(_on.Button);
        Body.Children.Add(Label(L.T("Port")));
        _port = Field(L.T("Port"), _info.Port.ToString(), 5);
        _port.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        _port.Width = 120;
        _port.HorizontalAlignment = HorizontalAlignment.Left;
        Body.Children.Add(_port);
        _passLabel = Label(_info.HasPassword ? L.T("Change the password (leave it empty to keep it)") : L.T("Password (at least 8 characters)"));
        Body.Children.Add(_passLabel);
        Body.Children.Add(_pass1);
        Body.Children.Add(_pass2);
        Body.Children.Add(Hint(L.T("Whoever has it can start and shut down your users, so choose a good one. After 5 wrong attempts it waits 5 minutes.")));
        var linkRow = new DockPanel { Margin = new Thickness(0, 4, 0, 14) };
        DockPanel.SetDock(_qr, Dock.Left);
        linkRow.Children.Add(_qr);
        linkRow.Children.Add(_links);
        Body.Children.Add(linkRow);

        var save = Lockable(Btn(L.T("Save"), "PrimaryButton"));
        save.IsDefault = true;
        save.Click += async (_, _) => await SaveAsync();
        var close = Lockable(Btn(L.T("Close")));
        close.IsCancel = true;
        close.Margin = new Thickness(0);
        Buttons.Children.Add(save);
        Buttons.Children.Add(close);
        DrawLinks(_info);
    }

    private void DrawLinks(WebPanelInfo info)
    {
        _info = info;
        ClearPanel(_links);
        _qr.Source = null;
        _qr.Visibility = Visibility.Collapsed;
        if (!info.Enabled) { _links.Children.Add(Text(L.T("Off."), 12.5, "Muted")); return; }
        if (info.Error is { } err) { _links.Children.Add(Text(err, 12.5, "Danger")); return; }
        _links.Children.Add(Label(L.T("At home (same network)")));
        foreach (var u in info.Urls) _links.Children.Add(LinkRow(u));
        var pub = WebPanelTunnel.CurrentUrl();
        _links.Children.Add(Label(L.T("From outside (temporary link)"), 10));
        if (pub is not null)
        {
            _links.Children.Add(LinkRow(pub));
            var stop = Lockable(Btn(L.T("Close the public link"), "GhostButton"));
            stop.HorizontalAlignment = HorizontalAlignment.Left;
            stop.Margin = new Thickness(-10, 0, 0, 0);
            stop.Click += (_, _) => { WebPanelTunnel.Stop(); DrawLinks(_info); };
            _links.Children.Add(stop);
            _links.Children.Add(Hint(L.T("It works while this PC is on, even with LumenBox closed. Each time you open it the address changes."), 0));
        }
        else
        {
            var open = Lockable(Btn(L.T("Open a public link"), "BaseButton", ""), () => WebPanelTunnel.Available);
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Click += async (_, _) =>
            {
                HideStatus();
                Busy = true;
                try { await WebPanelTunnel.StartAsync(_info.Port); }
                catch (Exception ex) { ShowError(ex.Message); }
                finally { Busy = false; }
                if (IsLoaded) DrawLinks(_info);
            };
            _links.Children.Add(open);
            _links.Children.Add(Hint(L.T("A Cloudflare address (https), without opening ports on your router. The password still protects it."), 0));
        }
        var qrText = pub ?? info.Urls.FirstOrDefault();
        if (qrText is not null)
        {
            _qr.Source = QrImage.Create(qrText);
            _qr.Visibility = Visibility.Visible;
            _qr.ToolTip = L.T("Scan it with the phone: {0}", qrText);
        }
        RefreshEnabled();
    }

    private UIElement LinkRow(string url)
    {
        var d = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var copy = new Button { Style = (Style)Res["IconButton"], Content = "", ToolTip = L.T("Copy") };
        copy.Click += (_, _) => { try { Clipboard.SetText(url); ShowOk(L.T("Copied.")); } catch { } };
        DockPanel.SetDock(copy, Dock.Right);
        d.Children.Add(copy);
        d.Children.Add(new TextBlock { Text = url, FontFamily = (FontFamily)Res["MonoFont"], FontSize = 12.5, Foreground = (Brush)Res["Cyan"], VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return d;
    }

    private async Task SaveAsync()
    {
        HideStatus();
        if (!int.TryParse(_port.Text.Trim(), out var port)) { ShowError(L.T("The port has to be a number.")); return; }
        var req = new PipeRequest(Commands.WebPanel) { Enabled = _on.IsOn, WebPort = port };
        if (_pass1.Password.Length > 0)
        {
            if (_pass1.Password.Length < 8) { ShowError(L.T("The password has to have at least 8 characters.")); return; }
            if (_pass1.Password != _pass2.Password) { ShowError(L.T("The passwords don’t match.")); return; }
            req.WebPassword = _pass1.Password;
        }
        Busy = true;
        var r = await SendAsync(req);
        if (r is not null)
        {
            _pass1.Clear(); _pass2.Clear();
            ShowOk(r.Message ?? "");
            // The public link points to the port: if it changed or the panel was turned off, it is closed.
            if (!_on.IsOn || WebPanelTunnel.Port() is int tp && tp != port) WebPanelTunnel.Stop();
            try
            {
                var l = await PipeClient.SendAsync(new PipeRequest(Commands.List), 15_000);
                if (l.List?.WebPanel is { } wi)
                {
                    _passLabel.Text = (wi.HasPassword ? L.T("Change the password (leave it empty to keep it)") : L.T("Password (at least 8 characters)")).ToUpper(L.Culture);
                    DrawLinks(wi);
                }
            }
            catch { }
        }
        Busy = false;
    }
}
