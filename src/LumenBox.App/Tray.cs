using System.Windows;
using Forms = System.Windows.Forms;

namespace LumenBox.App;

/// <summary>
/// LumenBox icon in the tray: when the window closes the app stays here (the users don't depend on it),
/// and it reports when a long action finishes (create, update, grow disk...).
/// </summary>
public sealed class Tray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Action _show;
    private readonly Action _exit;

    public Tray(Action show, Action exit)
    {
        _show = show;
        _exit = exit;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(L.T("Open LumenBox"), null, (_, _) => _show());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.T("Exit the app (users stay on)"), null, (_, _) => _exit());
        _icon = new Forms.NotifyIcon
        {
            Text = "LumenBox",
            Icon = LoadIcon(),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _show(); };
        _icon.BalloonTipClicked += (_, _) => _show();
    }

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LumenBox.ico"))?.Stream;
            if (s is not null) using (s) return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        catch { }
        return System.Drawing.SystemIcons.Application;
    }

    /// <summary>Hover text (max. 127 characters).</summary>
    public void SetTooltip(string text) => _icon.Text = text.Length > 120 ? text[..120] + "…" : text;

    public void Notify(string title, string text, bool error = false) =>
        _icon.ShowBalloonTip(6000, title, text.Length > 250 ? text[..250] + "…" : text, error ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
