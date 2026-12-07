namespace BatteryMonitor.Shared;

/// <summary>
/// Whether a path names a file on a local disk. The service runs as LocalSystem, and opening a network path (UNC,
/// WebDAV, a mapped drive) as SYSTEM sends the computer account's credentials to that server, so the service only
/// opens paths this accepts. A process image path or a scheduled-task action path can be chosen by any user.
/// </summary>
public static class LocalPath
{
    /// <summary>True for "X:\..." on a fixed or removable drive (or a RAM disk). False for UNC, device and network paths.</summary>
    public static bool IsLocal(string? path, Func<string, DriveType>? driveType = null)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 3) return false;
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return false;
        DriveType t;
        try { t = (driveType ?? (root => new DriveInfo(root).DriveType))(path[..3]); }
        catch (Exception) { return false; }
        return t is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
    }
}
