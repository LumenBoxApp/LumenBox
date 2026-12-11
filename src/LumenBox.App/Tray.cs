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
    private readonly Forms.ContextMenuStrip _menu;
    private readonly System.Drawing.Icon? _ownedIcon;
    private readonly Action _show;
    private readonly Action _exit;
    private bool _disposed;

    public Tray(Action show, Action exit)
    {
        _show = show;
        _exit = exit;
        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add(L.T("Open LumenBox"), null, (_, _) => _show());
        _download = new Forms.ToolStripMenuItem { Visible = false };
        _download.Click += (_, _) => { if (_downloadUrl is not null) OpenUrl(_downloadUrl); };
        _menu.Items.Add(_download);
        var check = new Forms.ToolStripMenuItem(L.T("Check for new versions")) { CheckOnClick = true, Checked = UpdateCheck.Enabled };
        check.CheckedChanged += (_, _) => { UpdateCheck.Enabled = check.Checked; UpdateCheckChanged?.Invoke(check.Checked); };
        _menu.Items.Add(check);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(L.T("Exit the app (users stay on)"), null, (_, _) => _exit());
        _ownedIcon = LoadCustomIcon();
        _icon = new Forms.NotifyIcon
        {
            Text = "LumenBox",
            Icon = _ownedIcon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _show(); };
        _icon.BalloonTipClicked += (_, _) => _show();
    }

    private static System.Drawing.Icon? LoadCustomIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LumenBox.ico"))?.Stream;
            if (s is not null) using (s) return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        catch { }
        return null;
    }

    /// <summary>Hover text (max. 127 characters).</summary>
    public void SetTooltip(string text)
    {
        if (_disposed) return;
        _icon.Text = text.Length > 120 ? text[..120] + "…" : text;
    }

    public void Notify(string title, string text, bool error = false)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(title)) title = "LumenBox";
        if (string.IsNullOrWhiteSpace(text)) text = error ? L.T("It didn’t work.") : L.T("Done.");
        _icon.ShowBalloonTip(6000, title, text.Length > 250 ? text[..250] + "…" : text, error ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    private readonly Forms.ToolStripMenuItem _download;
    private string? _downloadUrl;

    /// <summary>The user turned "Check for new versions" on or off.</summary>
    public event Action<bool>? UpdateCheckChanged;

    /// <summary>Shows (or hides, with null) "Download LumenBox X" in the menu.</summary>
    public void SetUpdate(UpdateCheck.Release? r)
    {
        _downloadUrl = r?.Url;
        _download.Visible = r is not null;
        if (r is not null) _download.Text = L.T("Download LumenBox {0}", UpdateCheck.Format(r.Version));
    }

    public static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _ownedIcon?.Dispose();
    }
}
