namespace BatteryMonitor.Shared;

/// <summary>SSD/HDD health from its SMART data (LibreHardwareMonitorLib). Null fields were not reported.</summary>
public sealed record DriveHealthDto(string Name, double? TempC, double? WarnTempC, double? CritTempC, double? LifePct,
    double? SparePct, double? ReadGb, double? WrittenGb, double? PowerOnHours, double? PowerOnCount, double? UsedPct, double? TotalGb);

/// <summary>A fixed volume (drive letter) and its free space.</summary>
public sealed record VolumeDto(string Name, string? Label, string? Format, long TotalBytes, long FreeBytes);

/// <summary>State: ok, or error with a Note.</summary>
public sealed record StorageDto(string State, string? Note, IReadOnlyList<DriveHealthDto> Drives, IReadOnlyList<VolumeDto> Volumes, DateTime Utc);

public sealed record DiskAppDto(int Pid, string Name, double ReadBps, double WriteBps);

/// <summary>A file read from or written to disk in the window. App is the process that did it, or for writes that
/// Windows flushed later (shown under System) the process that last opened the file.</summary>
public sealed record DiskFileDto(string Path, string App, double ReadBps, double WriteBps);

/// <summary>
/// Live disk activity from a Windows event trace (physical disk reads and writes, with file names), running only
/// while the Storage view asks for it. State: ok, starting, no_access, error.
/// </summary>
public sealed record DiskLiveDto(string State, string? Note, double WindowSeconds, double ReadBps, double WriteBps,
    IReadOnlyList<DiskAppDto> Apps, IReadOnlyList<DiskFileDto> Files, DateTime Utc);

public sealed record SpaceFolderDto(string Path, string? Parent, long Bytes, long Files);
public sealed record SpaceFileDto(string Path, long Bytes, DateTime ModifiedUtc);

/// <summary>
/// Disk space scan of one drive, run only on request. State: none, running, done, cancelled, error.
/// Folders hold every folder of 100 MB or more plus the drive's top-level folders; Parent links them into a tree.
/// </summary>
public sealed record SpaceDto(string State, string? Note, string? Drive, DateTime? StartedUtc, DateTime? FinishedUtc,
    long FilesSeen, long BytesSeen, string? Current, long TotalBytes, long FreeBytes,
    IReadOnlyList<SpaceFolderDto> Folders, IReadOnlyList<SpaceFileDto> LargestFiles);

/// <summary>One file's change during one sample, from the NTFS change journal. Kind: created, deleted, changed.
/// SizeBytes is its size afterwards (null when deleted).</summary>
public sealed record FileChange(DateTime Utc, string Drive, string Path, long DeltaBytes, long? SizeBytes, int Writes, string Kind);

/// <summary>Used space over time for one drive: points are [utcIso, usedBytes].</summary>
public sealed record DriveSeriesDto(string Drive, long TotalBytes, IReadOnlyList<object?[]> Points);
public sealed record StorageSeriesDto(IReadOnlyList<DriveSeriesDto> Drives);

public sealed record DriveChangeDto(string Drive, long TotalBytes, long StartUsed, long EndUsed);
/// <summary>Bytes an app read and wrote (files and devices, all drives) in the span.</summary>
public sealed record DiskAppTotalDto(string Key, string Name, long ReadBytes, long WriteBytes);
/// <summary>A file's net change in the span. Kinds lists what happened (created, changed, deleted).</summary>
public sealed record FileChangeDto(string Path, string Drive, long DeltaBytes, long? SizeBytes, long Writes, string Kinds, DateTime LastUtc);
public sealed record StorageStatementDto(DateTime FromUtc, DateTime ToUtc, IReadOnlyList<DriveChangeDto> Drives,
    IReadOnlyList<DiskAppTotalDto> Apps, IReadOnlyList<FileChangeDto> Files);

public static class StorageMap
{
    /// <summary>
    /// Picks the useful SMART readings out of LibreHardwareMonitor's storage sensors, e.g. on an NVMe SSD:
    /// "Composite Temperature", "Warning/Critical Temperature", Level "Life" (or 100 − "Percentage Used"),
    /// "Available Spare", Data "Data Read"/"Data Written" (GB), Factor "Power On Hours"/"Power On Count",
    /// Load "Used Space", Data "Total Space".
    /// </summary>
    public static DriveHealthDto Map(string name, IEnumerable<RawSensor> raw)
    {
        var list = raw.ToList();
        double? V(string type, params string[] names)
        {
            foreach (var n in names)
                if (list.FirstOrDefault(s => s.Type == type && s.Name == n) is { Value: float v } && !float.IsNaN(v))
                    return Math.Round(v, 2);
            return null;
        }
        var used = V("Level", "Percentage Used");
        var life = V("Level", "Life", "Remaining Life") ?? (used is double u ? Math.Max(0, 100 - u) : null);
        var temp = V("Temperature", "Composite Temperature", "Temperature", "Temperature #1");
        return new DriveHealthDto(name, temp is > 0 ? temp : null, V("Temperature", "Warning Temperature"), V("Temperature", "Critical Temperature"),
            life, V("Level", "Available Spare"), V("Data", "Data Read", "Total Bytes Read"), V("Data", "Data Written", "Total Bytes Written"),
            V("Factor", "Power On Hours"), V("Factor", "Power On Count", "Power Cycle Count"), V("Load", "Used Space"), V("Data", "Total Space"));
    }

    /// <summary>Files Windows keeps only in the cloud (OneDrive "online-only") take no space on the disk.</summary>
    public static bool TakesNoSpace(FileAttributes a) =>
        (a & FileAttributes.Offline) != 0 || ((int)a & 0x400000) != 0 /* RECALL_ON_DATA_ACCESS */ || ((int)a & 0x40000) != 0 /* RECALL_ON_OPEN */;
}
