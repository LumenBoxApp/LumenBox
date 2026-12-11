using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>
/// Play with friends on a user: turn on Cloudflare WARP inside it, create invitations (.zip with the program and the invitation) and remove access.
/// The state is read from the user's card (which the main window refreshes every few seconds).
/// </summary>
public partial class FriendsWindow : Window
{
    private static readonly Color Green = C("#2EF2B8"), Amber = C("#FFB547"), Red = C("#FF5C7A"), Gray = C("#8A93B2"), Cyan = C("#1EE8FF");
    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static Brush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static readonly Brush GreenB = Freeze(Green), AmberB = Freeze(Amber), RedB = Freeze(Red), GrayB = Freeze(Gray), CyanB = Freeze(Cyan);

    private readonly string _name;
    private readonly Func<(InstanceStatus? Status, bool WarpConfigured, bool WarpBroker)> _state;
    private bool _broker;
    private readonly Func<Task> _refresh;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _busy;
    private string _shown = "";
    /// <summary>The user's visible name (the one it was given or the internal one).</summary>
    private string Shown => _state().Status?.DisplayName is { Length: > 0 } d ? d : _name;

    /// <summary>Template of the invitation .exe (ships next to the app).</summary>
    private static string StubPath => Path.Combine(AppContext.BaseDirectory, "LumenBoxInvite.exe");
    private static string OwnerFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LumenBox", "owner.txt");

    public FriendsWindow(string name, Func<(InstanceStatus?, bool, bool)> state, Func<Task> refresh)
    {
        InitializeComponent();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 48);
        _name = name;
        _state = state;
        _refresh = refresh;
        TitleText.Text = L.T("on user “{0}”", name);
        try { OwnerBox.Text = File.Exists(OwnerFile) ? File.ReadAllText(OwnerFile).Trim() : Environment.UserName; } catch { OwnerBox.Text = Environment.UserName; }
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        _timer.Tick += (_, _) => Render();
        Loaded += (_, _) => { Render(); _timer.Start(); FriendBox.Focus(); };
        Closed += (_, _) => _timer.Stop();
    }

    // ── State ──

    private void Render()
    {
        var (s, warpConfigured, broker) = _state();
        _broker = broker;
        TitleText.Text = L.T("on user “{0}”", (s?.DisplayName is { Length: > 0 } dn ? dn : _name));
        FootText.Text = broker
            ? L.T("Give the file only to your friend: it lets them into this PC’s private network. “Remove access” unpairs their Moonlight ") +
              L.T("and takes their PC out of that network, so they can no longer play or reach your PC even if they keep the file.")
            : L.T("Give the file only to your friend: it carries the key to your Cloudflare WARP network. “Remove access” unpairs their Moonlight, ") +
              L.T("so they can no longer play even if they keep the file.");
        if (s is null) { RemoteTitle.Text = L.T("This user no longer exists."); RemoteText.Text = ""; RemoteOnButton.Visibility = RemoteOffButton.Visibility = Visibility.Collapsed; InviteBox.IsEnabled = false; return; }
        bool running = s.State == VmStates.Running;
        string? op = s.Operation?.Kind;

        RemoteOnButton.Visibility = RemoteOffButton.Visibility = Visibility.Collapsed;
        if (op == OperationKinds.Remote)
        {
            RemoteTitle.Text = L.T("Installing Cloudflare WARP inside…");
            RemoteText.Text = L.T("It takes 1 to 3 minutes. You can close this window: the result appears on the card.");
            RemoteTitle.Foreground = Brush(Amber);
        }
        else if (op == OperationKinds.RemoteOff)
        {
            RemoteTitle.Text = L.T("Removing Cloudflare WARP…");
            RemoteText.Text = "";
            RemoteTitle.Foreground = Brush(Amber);
        }
        else if (s.WarpIp is not null)
        {
            RemoteTitle.Text = L.T("✓ On");
            RemoteTitle.Foreground = Brush(Green);
            RemoteText.Text = L.T("Your friends reach “{0}” through Cloudflare WARP at {1}:{2}. Your PC doesn’t run WARP: only this user does.", Shown, s.WarpIp, s.Port);
            RemoteOffButton.Visibility = Visibility.Visible;
            RemoteOffButton.IsEnabled = running && op is null && !_busy;
        }
        else if (!warpConfigured)
        {
            RemoteTitle.Text = L.T("LumenBox is not connected to your Cloudflare yet");
            RemoteTitle.Foreground = Brush(Amber);
            RemoteText.Text = L.T("Done once per PC: your Cloudflare Zero Trust organization and a service token, below.");
        }
        else
        {
            RemoteTitle.Text = L.T("Off");
            RemoteTitle.Foreground = Brush(Gray);
            RemoteText.Text = running
                ? L.T("Install Cloudflare WARP inside this user so your friends can reach it over the internet, without opening ports") +
                  (broker ? L.T(" or creating accounts") : "") + L.T(". Your PC is not touched.")
                : L.T("Start this user to be able to turn it on.");
            RemoteOnButton.Visibility = Visibility.Visible;
            RemoteOnButton.IsEnabled = running && op is null && !_busy;
        }
        ConfigBox.Visibility = !warpConfigured && s.WarpIp is null && op is null ? Visibility.Visible : Visibility.Collapsed;
        if (s.LastResult is { Kind: OperationKinds.Remote or OperationKinds.RemoteOff, Ok: false } lr && op is null && s.WarpIp is null
            && DateTime.UtcNow - lr.FinishedUtc < TimeSpan.FromMinutes(10))
            RemoteText.Text = L.T("Last attempt: ") + lr.Message;

        InviteBox.IsEnabled = s.WarpIp is not null && !_busy;
        InviteBox.Opacity = InviteBox.IsEnabled ? 1 : 0.45;
        UpdateInviteButton();

        // Friends: the list is only rebuilt if it changes (so the buttons don't lose focus).
        var key = string.Join("|", s.Invites.Select(i => $"{i.Id}{i.PairedUtc}{i.Revoking}{i.ExpiresUtc < DateTime.UtcNow}")) + _busy + broker;
        if (key != _shown)
        {
            _shown = key;
            FriendsList.ItemsSource = s.Invites.OrderByDescending(i => i.CreatedUtc).Select(i => new FriendRow(i, _busy, broker)).ToList();
            NoFriendsText.Visibility = s.Invites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Fields_Changed(object sender, TextChangedEventArgs e) => UpdateInviteButton();

    private void UpdateInviteButton() =>
        InviteButton.IsEnabled = InviteBox.IsEnabled && FriendBox.Text.Trim().Length > 0 && OwnerBox.Text.Trim().Length > 0 && File.Exists(StubPath);

    // ── Actions ──

    private async void RemoteOn_Click(object sender, RoutedEventArgs e)
    {
        await Send(new PipeRequest(Commands.Remote, _name), L.T("Installing Cloudflare WARP inside the user…"));
    }

    private async void RemoteOff_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialog.Show(this, L.T("Remove playing from outside"),
                L.T("Cloudflare WARP is uninstalled from “{0}” and its invitations are deleted. Your friends will no longer be able to reach it from outside.", Shown),
                L.T("Remove"), L.T("Cancel"), danger: true)) return;
        await Send(new PipeRequest(Commands.RemoteOff, _name), L.T("Removing Cloudflare WARP…"));
    }

    private async void Invite_Click(object sender, RoutedEventArgs e)
    {
        var friend = FriendBox.Text.Trim();
        var owner = OwnerBox.Text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (friend.Length == 0 || owner.Length == 0) return;
        SetBusy(true);
        LinkBox.Visibility = Visibility.Collapsed;
        ShowStatus(L.T("Creating the invitation…"), Amber);
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.Invite, _name) { Friend = friend }, 15_000);
            if (!r.Ok || r.Message is null) { ShowStatus("✖ " + (r.Error ?? L.T("The invitation could not be created.")), Red); return; }
            var p = JsonSerializer.Deserialize<InvitePayload>(r.Message, Protocol.Json);
            if (p is null) { ShowStatus("✖ " + L.T("The invitation could not be created."), Red); return; }
            var file = WriteInviteZip(p, owner);
            try { Directory.CreateDirectory(Path.GetDirectoryName(OwnerFile)!); File.WriteAllText(OwnerFile, owner); } catch { }
            var done = L.T("✔ Invitation ready on your desktop: “{0}”. Send it to {1}: they have to right-click → “Extract all” and open “LumenBox Friend”; that installs and pairs everything. ", Path.GetFileName(file), friend) +
                       L.T("“{0}” has to be on when they open it.", Shown);
            ShowStatus(done, Green);
            FriendBox.Text = "";
            // With the broker, also a link (and its QR) so it doesn't have to be sent as a file.
            string? linkError = null;
            if (p.Broker is not null)
            {
                ShowStatus(done + "\n" + L.T("Creating the link…"), Green);
                try
                {
                    var (url, until) = await InviteLink.CreateAsync(p, owner, BuildInvite(p, owner), InviteFileName(p), StubPath);
                    LinkText.Text = url;
                    LinkQr.Source = QrImage.Create(url);
                    LinkHint.Text = L.T("Send it to {0} or let them scan it: on their PC it downloads the same invitation. It works until {1:g}; “Remove access” also deletes it.", friend, until.ToLocalTime());
                    LinkBox.Visibility = Visibility.Visible;
                }
                catch (Exception ex) { linkError = ex.Message; }
            }
            ShowStatus(done + (linkError is null ? "" : "\n" + L.T("There is no link this time ({0}): send the .zip.", linkError)), Green);
            if (LinkBox.Visibility != Visibility.Visible)
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = false }); } catch { }
            await _refresh();
        }
        catch (ServiceUnavailableException ex) { ShowStatus("✖ " + ex.Message, Red); }
        catch (Exception ex) { ShowStatus(L.T("✖ I couldn’t save the invitation: ") + ex.Message, Red); }
        finally { SetBusy(false); }
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LinkText.Text); } catch { }
    }

    private static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    private static string InviteFileName(InvitePayload p) => L.T("Invitation for {0}.lumenbox", Safe(p.Friend));

    /// <summary>The .lumenbox text (see Invite.cs: marker + base64 + #END#).</summary>
    private static string BuildInvite(InvitePayload p, string owner)
    {
        var lines = new StringBuilder()
            .Append("org=").Append(p.Organization).Append('\n')
            .Append("cid=").Append(p.ClientId).Append('\n')
            .Append("csec=").Append(p.ClientSecret).Append('\n')
            .Append("host=").Append(p.Host).Append('\n')
            .Append("port=").Append(p.Port).Append('\n')
            .Append("machine=").Append(p.Machine).Append('\n')
            .Append("owner=").Append(owner).Append('\n')
            .Append("friend=").Append(p.Friend).Append('\n')
            .Append("pin=").Append(p.Pin).Append('\n')
            .Append("expires=").Append(p.ExpiresUtc.ToUniversalTime().ToString("o")).Append('\n')
            .Append("app=").Append(p.App).Append('\n');
        if (p.Broker is not null && p.GroupId is not null && p.GroupSecret is not null)
            lines.Append("broker=").Append(p.Broker).Append('\n')
                 .Append("gid=").Append(p.GroupId).Append('\n')
                 .Append("gsec=").Append(p.GroupSecret).Append('\n');
        if (p.Tag is not null) lines.Append("tag=").Append(p.Tag).Append('\n');
        return L.T("LumenBox invitation: {0} invites {1} to play on “{2}”.\r\n", owner, p.Friend, p.Machine) +
               L.T("Open it with “LumenBox Friend.exe” (it is in the same .zip).\r\n") +
               "#LUMENBOX-INVITE-V1#" + Convert.ToBase64String(Encoding.UTF8.GetBytes(lines.ToString())) + "#END#\r\n";
    }

    /// <summary>
    /// Saves to the desktop a .zip with "LumenBox Friend.exe" (always the same, untouched: so it can be signed and build
    /// reputation in SmartScreen) and the invitation in a separate .lumenbox.
    /// </summary>
    private static string WriteInviteZip(InvitePayload p, string owner)
    {
        var invite = BuildInvite(p, owner);
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var file = Path.Combine(desk, L.T("Play on {0} ({1}).zip", Safe(p.Machine), Safe(p.Friend)));
        var tmp = file + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(StubPath, "LumenBox Friend.exe", CompressionLevel.Optimal);
            var entry = zip.CreateEntry(InviteFileName(p), CompressionLevel.Optimal);
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(invite);
        }
        File.Move(tmp, file, overwrite: true);
        return file;
    }

    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not FriendRow row) return;
        if (row.Info.PairedUtc is not null &&
            !DarkDialog.Show(this, L.T("Remove access"),
                _broker ? L.T("{0} will no longer be able to play on “{1}”: their Moonlight is unpaired and their PC leaves your WARP network.", row.Friend, Shown)
                        : L.T("{0} will no longer be able to play on “{1}”: their Moonlight is unpaired.", row.Friend, Shown),
                L.T("Remove access"), L.T("Cancel"), danger: true))
            return;
        await Send(new PipeRequest(Commands.InviteRevoke, _name) { InviteId = row.Info.Id }, L.T("Removing access…"));
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void SaveWarp_Click(object sender, RoutedEventArgs e)
    {
        var req = new PipeRequest(Commands.WarpConfig) { WarpOrganization = OrgBox.Text.Trim(), WarpClientId = ClientIdBox.Text.Trim(), WarpClientSecret = SecretBox.Password.Trim() };
        await Send(req, L.T("Saving…"));
        if (StatusText.Text.StartsWith("✔")) SecretBox.Clear();
    }

    private void CfHelp_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://developers.cloudflare.com/cloudflare-one/connections/connect-devices/warp/deployment/device-enrollment/#check-for-service-token") { UseShellExecute = true }); }
        catch { }
    }

    private async Task Send(PipeRequest req, string working)
    {
        SetBusy(true);
        ShowStatus(working, Amber);
        try
        {
            var r = await PipeClient.SendAsync(req, 30_000);
            ShowStatus(r.Ok ? "✔ " + (r.Message ?? L.T("Done.")) : "✖ " + (r.Error ?? L.T("It didn’t work.")), r.Ok ? Green : Red);
            await _refresh();
        }
        catch (ServiceUnavailableException ex) { ShowStatus("✖ " + ex.Message, Red); }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Cursor = busy ? Cursors.Wait : null;
        Render();
    }

    private static Brush Brush(Color c) => c == Green ? GreenB : c == Amber ? AmberB : c == Red ? RedB : c == Gray ? GrayB : c == Cyan ? CyanB : Freeze(c);

    private void ShowStatus(string text, Color c)
    {
        StatusText.Text = text;
        StatusText.Foreground = Brush(c);
        StatusBorder.Background = Freeze(Color.FromArgb(0x14, c.R, c.G, c.B));
        StatusBorder.BorderBrush = Freeze(Color.FromArgb(0x40, c.R, c.G, c.B));
        StatusBorder.Visibility = Visibility.Visible;
    }

    /// <summary>A row of the friends list.</summary>
    public sealed class FriendRow(InviteInfo i, bool busy, bool broker)
    {
        public InviteInfo Info => i;
        public string Friend => i.Friend;
        public string Initial => i.Friend.Length > 0 ? char.ToUpperInvariant(i.Friend[0]).ToString() : "?";
        public bool CanAct => !busy && !i.Revoking;
        public string ActionText => i.PairedUtc is null ? L.T("Delete") : L.T("Remove access");
        public string StateText =>
            i.Revoking ? (broker ? L.T("No access: they can no longer reach your PC. Their Moonlight will be unpaired when the user is turned on.")
                                 : L.T("Removing access: they will be unpaired when the user is turned on.")) :
            i.PairedUtc is DateTime p ? L.T("Paired on {0:MMMM d, HH:mm}. They can play whenever they want.", p.ToLocalTime()) :
            i.ExpiresUtc < DateTime.UtcNow ? L.T("Expired unused: create another one if they need it.") :
            L.T("Waiting for them to open the invitation (valid until {0:MMMM d}).", i.ExpiresUtc.ToLocalTime());
        public Brush StateBrush => i.Revoking ? AmberB : i.PairedUtc is not null ? GreenB : i.ExpiresUtc < DateTime.UtcNow ? RedB : CyanB;
    }
}
