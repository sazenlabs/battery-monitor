using BatteryMonitor.Shared;
using Microsoft.Win32;

namespace BatteryMonitor.Service;

/// <summary>
/// The storage views list file and folder names the service (LocalSystem) can see everywhere. A caller who is not an
/// elevated administrator sees nothing inside other users' profile folders: those entries are left out (folder totals
/// above them still count their bytes).
/// </summary>
public sealed class PathPrivacy
{
    private readonly string _profilesRoot;
    private readonly string? _own;

    public PathPrivacy(string profilesRoot, string? ownProfile)
    {
        _profilesRoot = profilesRoot.TrimEnd('\\') + "\\";
        _own = string.IsNullOrEmpty(ownProfile) ? null : ownProfile.TrimEnd('\\') + "\\";
    }

    /// <summary>Null (no filtering) for an elevated administrator; otherwise a filter for the caller's own profile.</summary>
    public static PathPrivacy? For(CallerInfo caller)
    {
        if (caller.IsElevatedAdmin) return null;
        const string list = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
        string root = @"C:\Users";
        string? own = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(list);
            if (k?.GetValue("ProfilesDirectory") is string r) root = Environment.ExpandEnvironmentVariables(r);
            if (caller.Sid is { Length: > 0 } sid)
            {
                using var u = Registry.LocalMachine.OpenSubKey(list + "\\" + sid);
                if (u?.GetValue("ProfileImagePath") is string p) own = Environment.ExpandEnvironmentVariables(p);
            }
        }
        catch (Exception) { /* defaults: hide every profile but none is the caller's */ }
        return new PathPrivacy(root, own);
    }

    /// <summary>False for a path inside another user's profile folder, or one not written as a drive-letter path.</summary>
    public bool Shows(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        // Only "X:\..." paths can be compared with the profiles folder. Any other form (\Device\HarddiskVolumeN\...,
        // \\?\Volume{...}\..., UNC) might point inside a profile, so it is hidden.
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return false;
        var p = path.TrimEnd('\\') + "\\";
        if (!p.StartsWith(_profilesRoot, StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Length == _profilesRoot.Length) return true; // the profiles folder itself
        // Public and Default hold nothing private to one user.
        var first = p[_profilesRoot.Length..].Split('\\')[0];
        if (first.Equals("Public", StringComparison.OrdinalIgnoreCase)) return true;
        return _own is not null && p.StartsWith(_own, StringComparison.OrdinalIgnoreCase);
    }

    public SpaceDto Filter(SpaceDto d) => d with
    {
        Current = Shows(d.Current) ? d.Current : null,
        Folders = d.Folders.Where(f => Shows(f.Path)).ToList(),
        LargestFiles = d.LargestFiles.Where(f => Shows(f.Path)).ToList(),
    };

    public DiskLiveDto Filter(DiskLiveDto d) => d with { Files = d.Files.Where(f => Shows(f.Path)).ToList() };

    public StorageStatementDto Filter(StorageStatementDto d) => d with { Files = d.Files.Where(f => Shows(f.Path)).ToList() };
}
