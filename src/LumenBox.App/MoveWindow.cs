using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Moves a user's folder (its disk, snapshots and its part of the game library) to another drive of the PC.
/// The Windows base image, the templates and the game library stay in the data folder.
/// </summary>
sealed class MoveWindow : ToolWindow
{
    private readonly InstanceCard _card;
    private readonly Choice<string?>? _drive;
    private readonly string? _current;

    public MoveWindow(InstanceCard card) : base(L.T("Move “{0}” to another drive", card.Title), "", 540)
    {
        _card = card;
        var s = card.Status!;
        var drives = MainWindow.Drives;
        var here = drives.FirstOrDefault(d => d.Letter == s.Drive);
        _current = here is null ? null : here.IsDataDrive ? null : here.Letter.TrimEnd(':');
        Subtitle.Text = L.T("Its disk, snapshots and its part of the game library are moved. The Windows base image stays in the data folder.");
        var size = s.DiskFileGB is double gb ? L.T(" and takes {0} GB", gb.ToString("0.0", L.Culture)) : "";
        Body.Children.Add(Text(L.T("It is on {0}{1}.", s.Drive ?? L.T("an unknown drive"), size), 13));
        Body.Children.Add(Label(L.T("Move it to"), 14));
        _drive = DriveChoice(_current);
        if (_drive is null) Body.Children.Add(Hint(L.T("This PC has no other fixed drive with NTFS or ReFS.")));
        else
        {
            Body.Children.Add(_drive.Panel);
            _drive.Changed += RefreshEnabled;
        }
        Body.Children.Add(Hint(L.T("If it is on, it shuts down, is moved and starts again. It can take a while: its whole disk is copied, then the old copy is deleted.")));

        var ok = Lockable(Btn(L.T("Move"), "PrimaryButton"), () => _drive is not null && _drive.Value != _current && here is not null);
        ok.IsDefault = true;
        ok.Click += async (_, _) => await MoveAsync();
        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new System.Windows.Thickness(0);
        Buttons.Children.Add(ok);
        Buttons.Children.Add(cancel);
        RefreshEnabled();
    }

    private async Task MoveAsync()
    {
        if (_drive is null) return;
        HideStatus();
        Busy = true;
        // null = the data folder's drive.
        var letter = _drive.Value ?? (MainWindow.Drives.FirstOrDefault(d => d.IsDataDrive) ?? MainWindow.Drives.FirstOrDefault())?.Letter.TrimEnd(':');
        if (string.IsNullOrEmpty(letter)) { Busy = false; ShowError(L.T("This PC has no other fixed drive with NTFS or ReFS.")); return; }
        var r = await SendAsync(new PipeRequest(Commands.Move, _card.Name) { Drive = letter });
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
