using LumenBox.Core;

namespace LumenBox.Service;

/// <summary>
/// Users on other drives: a user's folder can live in &lt;X&gt;:\LumenBox\instances\&lt;n&gt;, with a junction to it in the data folder
/// (the module creates and moves it; every path keeps going through the data folder).
/// </summary>
sealed partial class ServiceCore
{
    private string DataDriveLetter => Path.GetPathRoot(Path.GetFullPath(settings.StorageRoot))!.Substring(0, 1).ToUpperInvariant();

    /// <summary>Fixed NTFS or ReFS drives that can hold users, the data folder's first.</summary>
    private List<StorageDriveInfo> UserDrives()
    {
        var list = new List<StorageDriveInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                if (d.DriveFormat is not ("NTFS" or "ReFS")) continue;
                var letter = d.Name.Substring(0, 1).ToUpperInvariant();
                list.Add(new StorageDriveInfo
                {
                    Letter = letter + ":",
                    Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? null : d.VolumeLabel,
                    FreeGB = Math.Round(d.AvailableFreeSpace / 1073741824.0, 1),
                    TotalGB = Math.Round(d.TotalSize / 1073741824.0, 1),
                    IsDataDrive = letter == DataDriveLetter,
                });
            }
            catch { }
        }
        return list.OrderByDescending(d => d.IsDataDrive).ThenBy(d => d.Letter, StringComparer.Ordinal).ToList();
    }

    /// <summary>"E" from "e", "E:" or "E:\"; null if it isn't one of <see cref="UserDrives"/>.</summary>
    private string? ValidUserDrive(string? drive, out StorageDriveInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(drive)) return null;
        var letter = drive.Trim().TrimEnd('\\', ':').ToUpperInvariant();
        if (letter.Length != 1 || letter[0] is < 'A' or > 'Z') return null;
        info = UserDrives().FirstOrDefault(d => d.Letter == letter + ":");
        return info is null ? null : letter;
    }

    /// <summary>Drive a user's folder is on ("E:"), following its junction.</summary>
    private string? InstanceDrive(string name)
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(settings.StorageRoot, "instances", name));
            var real = dir.LinkTarget is { } t ? t : dir.FullName;
            return Path.GetPathRoot(Path.GetFullPath(real))!.Substring(0, 1).ToUpperInvariant() + ":";
        }
        catch { return null; }
    }

    private PipeResponse Move(PipeRequest req)
    {
        var name = req.Name?.Trim().ToLowerInvariant();
        if (!InstanceStore.IsValidName(name)) return PipeResponse.Fail("Invalid user name.");
        var def = InstanceStore.LoadAll(settings.StorageRoot).FirstOrDefault(d => d.Name == name);
        if (def is null) return PipeResponse.Fail($"The isolated user '{name}' doesn't exist.");
        if (def.Error is not null) return PipeResponse.Fail(def.Error);
        if (!def.Backend.Equals("Hcs", StringComparison.OrdinalIgnoreCase)) return PipeResponse.Fail("Only light VMs can be moved to another drive.");
        var letter = ValidUserDrive(req.Drive, out var info);
        if (letter is null) return PipeResponse.Fail("Choose a fixed drive with NTFS or ReFS.");
        if (InstanceDrive(name!) == letter + ":") return PipeResponse.Fail($"'{name}' is already on {letter}:.");
        if (ReadLibrary()?.EditingBy == name) return PipeResponse.Fail("Finish editing the game library first.");
        var error = _ops.TryStart(name!, OperationKinds.Move, ["-Drive", letter]);
        return error is null ? PipeResponse.Done($"Moving '{name}' to {letter}:. If it is on, it shuts down and starts again when it is done.") : PipeResponse.Fail(error);
    }
}
