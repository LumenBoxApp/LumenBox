using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// New user that is a copy: of a template, of another user (clone) or of a backup. It keeps the Windows, the programs and
/// the games of what it comes from, with its own network, computer name and Sunshine (Moonlight has to be paired again).
/// </summary>
sealed class CopyWindow : ToolWindow
{
    public enum Kind { Template, Clone, Backup }
    private static readonly Regex ValidName = new("^[a-z][a-z0-9-]{1,10}$");

    private readonly Kind _kind;
    private readonly string? _source;
    private readonly HashSet<string> _existing;
    private readonly TextBox _name;
    private readonly TextBlock _nameHint;
    private readonly TextBox? _folder;
    private readonly TextBlock _backupInfo = Text("", 12.5, "Muted");
    private readonly PasswordBox _password = Password(L.T("Password"));
    private readonly StackPanel _passwordBox = new() { Visibility = Visibility.Collapsed };
    private readonly Button _create;
    private BackupInfo? _backup;
    private readonly Choice<string?>? _drive;

    /// <param name="source">Template id or user to copy (not for a backup).</param>
    public CopyWindow(Kind kind, string? source, string? sourceTitle, IReadOnlyCollection<string> existingNames)
        : base(kind switch
        {
            Kind.Template => L.T("New user from “{0}”", sourceTitle ?? source ?? ""),
            Kind.Clone => L.T("Copy of “{0}”", sourceTitle ?? source ?? ""),
            _ => L.T("Restore a backup"),
        }, kind == Kind.Backup ? "" : "")
    {
        _kind = kind;
        _source = source;
        _existing = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        Subtitle.Text = kind switch
        {
            Kind.Template => L.T("It starts with everything the template has installed."),
            Kind.Clone => L.T("Its Windows, programs and games are copied; its files too."),
            _ => L.T("A user saved with “Back up”, from this PC or another one."),
        };

        if (kind == Kind.Backup)
        {
            Body.Children.Add(Label(L.T("Backup folder")));
            var row = new DockPanel();
            var browse = Lockable(Btn(L.T("Choose…")));
            browse.Margin = new Thickness(8, 6, 0, 14);
            browse.Click += async (_, _) => await BrowseAsync();
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            _folder = Field(L.T("Backup folder"));
            _folder.IsReadOnly = true;
            row.Children.Add(_folder);
            Body.Children.Add(row);
            _backupInfo.Margin = new Thickness(2, -6, 0, 14);
            Body.Children.Add(_backupInfo);
            _passwordBox.Children.Add(Label(L.T("Backup password")));
            _passwordBox.Children.Add(_password);
            Body.Children.Add(_passwordBox);
        }

        Body.Children.Add(Label(L.T("Name of the new user")));
        _name = Field(L.T("Name"), "", 11);
        _name.Margin = new Thickness(0, 6, 0, 4);
        _name.TextChanged += (_, _) => Validate();
        Body.Children.Add(_name);
        _nameHint = Hint(L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters)."), 16);
        Body.Children.Add(_nameHint);

        _drive = DriveChoice();
        if (_drive is not null)
        {
            Body.Children.Add(Label(L.T("Save its disk on")));
            Body.Children.Add(_drive.Panel);
        }

        var note = kind switch
        {
            Kind.Clone => L.T("“{0}” has to be off while it is copied. The copy takes up only what differs from the Windows base, and gets its own network, name and Sunshine: pair Moonlight with it again. Its Windows account and password are the same.", source ?? ""),
            Kind.Template => L.T("It takes a few minutes. It gets its own network, name and Sunshine: pair Moonlight with it. Its Windows account and password are the template’s."),
            _ => L.T("A backup made on another PC must be “portable” (with a password). The restored user gets its own network, name and Sunshine: pair Moonlight with it again."),
        };
        Body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 16),
            Background = (System.Windows.Media.Brush)Res["Panel"], BorderBrush = (System.Windows.Media.Brush)Res["Line"], BorderThickness = new Thickness(1),
            Child = Text(note, 12, "Muted"),
        });

        _create = Lockable(Btn(L.T("Create"), "PrimaryButton"), () => Problem() is null);
        _create.IsDefault = true;
        _create.Click += async (_, _) => await CreateAsync();
        var cancel = Lockable(Btn(L.T("Cancel")));
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        Buttons.Children.Add(_create);
        Buttons.Children.Add(cancel);
        Loaded += (_, _) => _name.Focus();
        Validate();
    }

    private string? Problem()
    {
        var n = _name.Text.Trim();
        if (n.Length == 0) return "";
        if (!ValidName.IsMatch(n)) return L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters).");
        if (_existing.Contains(n)) return L.T("There is already a user called “{0}”.", n);
        if (_kind == Kind.Backup && _backup is null) return "";
        return null;
    }

    private void Validate()
    {
        var p = Problem();
        if (p is { Length: > 0 }) { _nameHint.Text = p; _nameHint.Foreground = (System.Windows.Media.Brush)Res["Danger"]; }
        else { _nameHint.Text = L.T("Lowercase letters, numbers and hyphens; starts with a letter (2-11 characters)."); _nameHint.Foreground = (System.Windows.Media.Brush)Res["Faint"]; }
        RefreshEnabled();
    }

    private async Task BrowseAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("Choose the backup folder (LumenBox-…)") };
        if (dlg.ShowDialog(this) != true) return;
        _folder!.Text = dlg.FolderName;
        _backup = null;
        HideStatus();
        Busy = true;
        var r = await SendAsync(new PipeRequest(Commands.BackupInfo) { BackupPath = dlg.FolderName });
        Busy = false;
        if (r is null) { _backupInfo.Text = ""; Validate(); return; }
        try { _backup = JsonSerializer.Deserialize<BackupInfo>(r.Message ?? "{}", Protocol.Json); }
        catch (JsonException ex) { ShowError(L.T("Invalid response: ") + ex.Message); _backupInfo.Text = ""; Validate(); return; }
        if (_backup is null) { Validate(); return; }
        var parts = new List<string> { L.T("User “{0}”", _backup.Name), _backup.CreatedUtc.ToLocalTime().ToString("g", L.Culture) };
        if (_backup.SizeGB is double gb) parts.Add(L.T("{0} GB", gb.ToString("0.0", L.Culture)));
        if (_backup.MemoryGB is int m) parts.Add(L.T("{0} GB RAM", m));
        parts.Add(_backup.Portable ? L.T("portable (with password)") : L.T("for this PC"));
        _backupInfo.Text = string.Join("  ·  ", parts);
        _passwordBox.Visibility = _backup.Portable ? Visibility.Visible : Visibility.Collapsed;
        if (_name.Text.Trim().Length == 0 && !_existing.Contains(_backup.Name)) _name.Text = _backup.Name;
        Validate();
    }

    private async Task CreateAsync()
    {
        var name = _name.Text.Trim();
        if (Busy || Problem() is not null) return;
        var req = new PipeRequest(Commands.Create, name) { Drive = _drive?.Value };
        switch (_kind)
        {
            case Kind.Template: req.Template = _source; break;
            case Kind.Clone: req.CloneFrom = _source; break;
            default:
                req.BackupPath = _folder!.Text;
                if (_backup?.Portable == true)
                {
                    if (_password.Password.Length == 0) { ShowError(L.T("This backup has a password: type it.")); return; }
                    req.BackupPassword = _password.Password;
                }
                break;
        }
        HideStatus();
        Busy = true;
        var r = await SendAsync(req, 30_000);
        Busy = false;
        if (r is not null) DialogResult = true;
    }
}
