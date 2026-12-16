using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace LumenBox.Service;

/// <summary>
/// Isolates Steam per Session user so multiple Windows accounts can run different Steam accounts
/// and play games simultaneously on the same PC without closing or hijacking each other:
///  - Mirrors Steam's read-only runtime folders and steamapps via NTFS directory junctions (0 GB duplicated games).
///  - Gives each Session user its own writable config/, userdata/, appcache/, logs/, package/, and steam.pid.
///  - Configures HKU\&lt;SID&gt;\Software\Valve\Steam, steam:// URL protocol, Desktop shortcut, and Sunshine app
///    with -master_ipc_name_override lumenbox_&lt;name&gt;.
/// </summary>
static class SteamIsolation
{
    private static readonly string[] SharedJunctionDirs =
    [
        "bin", "clientui", "controller_base", "friends", "graphics",
        "public", "resource", "steam", "steamapps", "steamui", "tenfoot", "win64",
    ];

    private static readonly string[] PrivateWritableDirs =
    [
        "appcache", "config", "depotcache", "dumps", "logs", "package", "userdata",
    ];

    private const string IfeoSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\steam.exe";

    public static bool HasHostSteam() => FindHostSteamDir() is not null;

    public static bool IsIsolatedForUser(string instanceName, string storageRoot)
        => File.Exists(Path.Combine(storageRoot, "instances", instanceName, "steam", "steam.exe"));

    public static void EnsureIsolated(string instanceName, string windowsUser, string storageRoot, Action<string> log)
    {
        var sourceSteam = FindHostSteamDir();
        if (sourceSteam is null)
        {
            log("Steam not found on host; skipping per-user Steam isolation.");
            return;
        }

        var userSteam = Path.Combine(storageRoot, "instances", instanceName, "steam");
        var ipcName = "lumenbox_" + instanceName;
        var steamExe = Path.Combine(userSteam, "steam.exe");

        try
        {
            Directory.CreateDirectory(userSteam);
            GrantUserAccess(userSteam, windowsUser);

            // 1. Copy root runtime binaries/manifests if steam.exe is missing or older than host Steam.
            var srcExe = Path.Combine(sourceSteam, "steam.exe");
            bool refreshRoot = !File.Exists(steamExe) ||
                File.GetLastWriteTimeUtc(srcExe) > File.GetLastWriteTimeUtc(steamExe);
            if (refreshRoot)
            {
                foreach (var srcFile in Directory.EnumerateFiles(sourceSteam))
                {
                    var name = Path.GetFileName(srcFile);
                    if (name.Equals("steam.pid", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".crash", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var dstFile = Path.Combine(userSteam, name);
                    try { File.Copy(srcFile, dstFile, overwrite: true); }
                    catch { }
                }
            }

            // 2. Private writable folders (each user keeps their own login, userdata, saves, appcache).
            foreach (var d in PrivateWritableDirs)
            {
                var p = Path.Combine(userSteam, d);
                Directory.CreateDirectory(p);
                GrantUserAccess(p, windowsUser);
            }

            // 3. Shared read-only asset & game library folders via NTFS junctions (0 GB extra space).
            foreach (var d in SharedJunctionDirs)
            {
                var src = Path.Combine(sourceSteam, d);
                var dst = Path.Combine(userSteam, d);
                if (!Directory.Exists(src) || Directory.Exists(dst)) continue;
                CreateJunction(dst, src);
            }

            // 4. Point the Session user's HKU\<SID> Steam keys & steam:// protocol to this isolated instance.
            ApplyUserRegistry(windowsUser, userSteam, steamExe, ipcName, log);

            // 5. Publish non-secret user->Steam mapping readable by non-elevated Session users (instance.json is Admin-only).
            WriteUserSteamMarker(userSteam, windowsUser, steamExe, ipcName);
            SyncSteamSessionsMap(storageRoot);

            // 6. Register transparent IFEO proxy so any Steam shortcut/launch inside a Session user auto-isolates.
            EnsureIfeoProxy(log);

            // 7. Remove any duplicate Steam shortcut on the user's desktop if Public Desktop already has Steam.lnk.
            SyncDesktopShortcut(windowsUser, steamExe, userSteam, ipcName);

            // 8. Ensure Sunshine's apps.json has an isolated "Steam" entry.
            var appsPath = Path.Combine(storageRoot, "instances", instanceName, "sunshine", "apps.json");
            EnsureSunshineSteamApp(appsPath, steamExe, userSteam, ipcName);

            log($"Steam isolated transparently for '{windowsUser}' ({userSteam}, IPC '{ipcName}').");
        }
        catch (Exception ex)
        {
            log($"Warning: could not finish Steam isolation for '{instanceName}': {ex.Message}");
        }
    }

    /// <summary>Unlinks NTFS junctions inside instances\&lt;name&gt;\steam before deleting the instance folder.</summary>
    public static void CleanupJunctions(string instanceDir)
    {
        var steamDir = Path.Combine(instanceDir, "steam");
        if (!Directory.Exists(steamDir)) return;
        foreach (var d in SharedJunctionDirs)
        {
            var p = Path.Combine(steamDir, d);
            try
            {
                if (Directory.Exists(p) && (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(p, recursive: false);
            }
            catch { }
        }
    }

    private static string? FindHostSteamDir()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                       ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            var path = k?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, "steam.exe")))
                return path;
        }
        catch { }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return File.Exists(Path.Combine(fallback, "steam.exe")) ? fallback : null;
    }

    private static void GrantUserAccess(string dir, string windowsUser)
    {
        try
        {
            var di = new DirectoryInfo(dir);
            var ds = di.GetAccessControl();
            var sid = new NTAccount(windowsUser).Translate(typeof(SecurityIdentifier));
            ds.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            di.SetAccessControl(ds);
        }
        catch { }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        p?.WaitForExit(5000);
    }

    private static void ApplyUserRegistry(string windowsUser, string userSteam, string steamExe, string ipcName, Action<string> log)
    {
        try
        {
            var sid = new NTAccount(windowsUser).Translate(typeof(SecurityIdentifier)).Value;
            using var hive = Registry.Users.OpenSubKey(sid, writable: true);
            if (hive is null) return;

            var slashDir = userSteam.Replace('\\', '/');
            var slashExe = steamExe.Replace('\\', '/');

            using (var steamKey = hive.CreateSubKey(@"Software\Valve\Steam"))
            {
                steamKey?.SetValue("SteamPath", slashDir, RegistryValueKind.String);
                steamKey?.SetValue("SteamExe", slashExe, RegistryValueKind.String);
                steamKey?.SetValue("AutoLoginUser", "", RegistryValueKind.String);
            }

            // Override steam:// URL protocol per user so web/game links launch the isolated Steam.
            using (var cmdKey = hive.CreateSubKey(@"Software\Classes\steam\Shell\Open\Command"))
            {
                cmdKey?.SetValue("", $"\"{steamExe}\" -master_ipc_name_override {ipcName} -- \"%1\"", RegistryValueKind.String);
            }

            // Disable automatic Steam launch from HKCU\Run without IPC flag if present.
            using (var runKey = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                if (runKey?.GetValue("Steam") is not null)
                    runKey.DeleteValue("Steam", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            log($"Note: could not update Steam registry for '{windowsUser}': {ex.Message}");
        }
    }

    public static void EnsureIfeoProxy(Action<string> log)
    {
        try
        {
            var appExe = Path.Combine(AppContext.BaseDirectory, "LumenBox.exe");
            if (!File.Exists(appExe)) return;
            var desired = $"\"{appExe}\" --steam-proxy";
            using var key = Registry.LocalMachine.CreateSubKey(IfeoSubKey);
            if (key is null) return;
            if (!string.Equals(key.GetValue("Debugger") as string, desired, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue("Debugger", desired, RegistryValueKind.String);
                log("Enabled transparent Steam isolation proxy (IFEO).");
            }
        }
        catch (Exception ex)
        {
            log("Warning: could not register Steam IFEO proxy: " + ex.Message);
        }
    }

    public static void RemoveIfeoProxyIfNoSessions(string storageRoot)
    {
        try
        {
            SyncSteamSessionsMap(storageRoot);
            bool anySession = InstanceStore.LoadAll(storageRoot)
                .Any(d => d.Backend.Equals(LumenBox.Core.Backends.Session, StringComparison.OrdinalIgnoreCase));
            if (anySession) return;
            using var key = Registry.LocalMachine.OpenSubKey(IfeoSubKey, writable: true);
            if (key?.GetValue("Debugger") is string dbg && dbg.Contains("LumenBox.exe", StringComparison.OrdinalIgnoreCase))
            {
                key.DeleteValue("Debugger", throwOnMissingValue: false);
                Log.Info("Removed Steam IFEO proxy (no Session users remain).");
            }
        }
        catch { }
    }

    private static void WriteUserSteamMarker(string userSteam, string windowsUser, string steamExe, string ipcName)
    {
        try
        {
            var marker = new JsonObject
            {
                ["user"] = windowsUser,
                ["exe"] = steamExe,
                ["ipc"] = ipcName,
            };
            File.WriteAllText(Path.Combine(userSteam, "lumenbox-steam.json"),
                marker.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>
    /// Writes &lt;StorageRoot&gt;\steam-sessions.json (non-secret mapping: WindowsUser -> isolated steam.exe + IPC name)
    /// readable by BUILTIN\Users so non-elevated SteamProxy processes can resolve their Session user without reading Admin-only instance.json.
    /// </summary>
    public static void SyncSteamSessionsMap(string storageRoot)
    {
        try
        {
            var map = new JsonObject();
            foreach (var d in InstanceStore.LoadAll(storageRoot))
            {
                if (d.Error is not null || !d.Backend.Equals(LumenBox.Core.Backends.Session, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(d.WindowsUser)) continue;
                var exe = Path.Combine(storageRoot, "instances", d.Name, "steam", "steam.exe");
                if (!File.Exists(exe)) continue;
                map[d.WindowsUser] = new JsonObject
                {
                    ["exe"] = exe,
                    ["ipc"] = "lumenbox_" + d.Name.ToLowerInvariant(),
                };
            }

            var path = Path.Combine(storageRoot, "steam-sessions.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, map.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);

            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sec);
        }
        catch { }
    }

    private static void SyncDesktopShortcut(string windowsUser, string steamExe, string workDir, string ipcName)
    {
        try
        {
            var sid = new NTAccount(windowsUser).Translate(typeof(SecurityIdentifier)).Value;
            using var prof = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            var profilePath = prof?.GetValue("ProfileImagePath") as string;
            if (string.IsNullOrWhiteSpace(profilePath)) return;
            var desktop = Path.Combine(profilePath, "Desktop");
            if (!Directory.Exists(desktop)) return;

            var oldLumLnk = Path.Combine(desktop, "Steam (LumenBox).lnk");
            try { if (File.Exists(oldLumLnk)) File.Delete(oldLumLnk); } catch { }

            var userLnk = Path.Combine(desktop, "Steam.lnk");
            var publicLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Steam.lnk");
            if (File.Exists(publicLnk))
            {
                // Public Desktop already shows one "Steam" icon, and IFEO redirects it transparently per user.
                try { if (File.Exists(userLnk)) File.Delete(userLnk); } catch { }
                return;
            }

            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t is null) return;
            var shell = Activator.CreateInstance(t);
            if (shell is null) return;
            try
            {
                dynamic sc = ((dynamic)shell).CreateShortcut(userLnk);
                sc.TargetPath = steamExe;
                sc.Arguments = $"-master_ipc_name_override {ipcName}";
                sc.WorkingDirectory = workDir;
                sc.IconLocation = $"{steamExe},0";
                sc.Description = "Steam";
                sc.Save();
                Marshal.FinalReleaseComObject(sc);
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch { }
    }

    private static void EnsureSunshineSteamApp(string appsPath, string steamExe, string workDir, string ipcName)
    {
        try
        {
            if (!File.Exists(appsPath)) return;
            var root = JsonNode.Parse(File.ReadAllText(appsPath))?.AsObject();
            if (root is null) return;
            var apps = root["apps"] as JsonArray;
            if (apps is null) { apps = new JsonArray(); root["apps"] = apps; }
            if (apps.Any(a => string.Equals(a?["name"]?.GetValue<string>(), "Steam", StringComparison.OrdinalIgnoreCase)))
                return;

            apps.Add(new JsonObject
            {
                ["name"] = "Steam",
                ["cmd"] = $"\"{steamExe}\" -master_ipc_name_override {ipcName} -bigpicture",
                ["working-dir"] = workDir,
                ["image-path"] = "steam.png",
            });
            File.WriteAllText(appsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch { }
    }
}
