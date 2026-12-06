using System.Windows;
using System.Windows.Controls;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Backs a user up into a folder. Normal: only what differs from this PC's Windows base (small, only restorable here).
/// Portable: the whole Windows, protected with a password, to restore it on another PC with LumenBox.
/// </summary>
sealed class BackupWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly TextBox _folder;
    private readonly Toggle _portable = new(L.T("Portable: the whole Windows, to take it to another PC (bigger, with a password)"), false);
    private readonly PasswordBox _pass1 = Password(L.T("Password")), _pass2 = Password(L.T("Repeat the password"));
    private readonly StackPanel _passwords = new() { Visibility = Visibility.Collapsed };

    public BackupWindow(InstanceCard card) : base(L.T("Back up “{0}”", card.Title), "")
    {
        _card = card;
        Subtitle.Text = L.T("A copy of its disk in a folder, to restore it if something goes wrong.");
        Body.Children.Add(Label(L.T("Save in")));
        var row = new DockPanel();
        var browse = Lockable(Btn(L.T("Choose…")));
        browse.Margin = new Thickness(8, 6, 0, 14);
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("Folder to save the backup in") };
            if (dlg.ShowDialog(this) == true) { _folder!.Text = dlg.FolderName; RefreshEnabled(); }
        };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _folder = Field(L.T("Folder"));
        _folder.IsReadOnly = true;
        row.Children.Add(_folder);
        Body.Children.Add(row);
        Body.Children.Add(Hint(L.T("A folder “LumenBox-<user>-<date>” is created inside. It has to be on a drive of this PC (an external drive is fine; a network folder isn’t).")));
        Body.Children.Add(_portable.Button);
        _portable.Changed += () => { _passwords.Visibility = _portable.IsOn ? Visibility.Visible : Visibility.Collapsed; RefreshEnabled(); };
        _passwords.Children.Add(Label(L.T("Password (at least 8 characters)")));
        _passwords.Children.Add(_pass1);
        _passwords.Children.Add(_pass2);
        _passwords.Children.Add(Hint(L.T("It protects its Windows password inside the backup. Without it, the backup can’t be restored: LumenBox doesn’t keep it.")));
        Body.Children.Add(_passwords);
        Body.Children.Add(Hint(card.IsRunning
            ? L.T("It is on: it shuts down cleanly, the disk is copied and it starts again. It can take several minutes; whoever is playing is cut off.")
            : L.T("Without “portable”, it only takes up what differs from this PC’s Windows base, and it can only be restored on this PC."), 16));

        var ok = Lockable(Btn(L.T("Back up"), "PrimaryButton"), () => _folder.Text.Length > 0);
        ok.IsDefault = true;
        ok.Click += async (_, _) => await GoAsync();
        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        Buttons.Children.Add(ok);
        Buttons.Children.Add(cancel);
        RefreshEnabled();
    }

    private async Task GoAsync()
    {
        HideStatus();
        var req = new PipeRequest(Commands.Backup, _card.Name) { BackupPath = _folder.Text, Portable = _portable.IsOn };
        if (_portable.IsOn)
        {
            if (_pass1.Password.Length < 8) { ShowError(L.T("The password has to have at least 8 characters.")); return; }
            if (_pass1.Password != _pass2.Password) { ShowError(L.T("The passwords don’t match.")); return; }
            req.BackupPassword = _pass1.Password;
        }
        Busy = true;
        var r = await SendAsync(req);
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
