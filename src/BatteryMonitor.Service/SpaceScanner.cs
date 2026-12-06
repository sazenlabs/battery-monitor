using System.IO.Enumeration;
using System.Text.Json;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// Finds what takes space on a drive: walks every folder once (minutes of disk and CPU work), only when asked, on a
/// low-priority thread, and can be cancelled. Keeps folders of 100 MB or more plus the top-level ones, and the 100
/// largest files. Junctions and links are not followed; OneDrive online-only files count as 0 (not on the disk).
/// The last result is kept in space-scan.json in the data folder.
/// </summary>
public sealed class SpaceScanner
{
    public const long KeepFolderBytes = 100L * 1024 * 1024;
    public const int KeepFiles = 100;

    private readonly object _lock = new();
    private readonly ILogger<SpaceScanner> _log;
    private readonly string _file;
    private SpaceDto? _result;
    private bool _loaded;
    private Thread? _thread;
    private volatile bool _cancel;

    // live progress of a running scan
    private string? _drive;
    private DateTime _started;
    private long _files, _bytes;
    private volatile string? _current;

    public SpaceScanner(ILogger<SpaceScanner> log, string? dataDir = null)
    {
        _log = log;
        _file = Path.Combine(dataDir ?? Paths.DataDir, "space-scan.json");
    }

    public SpaceDto Get()
    {
        lock (_lock)
        {
            if (_thread is not null)
            {
                var (total, free) = Space(_drive!);
                return new SpaceDto("running", null, _drive, _started, null, Interlocked.Read(ref _files), Interlocked.Read(ref _bytes),
                    _current, total, free, [], []);
            }
            if (!_loaded)
            {
                _loaded = true;
                try { if (File.Exists(_file)) _result = JsonSerializer.Deserialize<SpaceDto>(File.ReadAllText(_file), PipeProtocol.Json); }
                catch (Exception ex) { _log.LogWarning(ex, "Could not read the last space scan"); }
            }
            return _result ?? new SpaceDto("none", null, null, null, null, 0, 0, null, 0, 0, [], []);
        }
    }

    /// <summary>Starts a scan of a fixed drive such as "C:\", or cancels the running one when drive is "cancel".</summary>
    public ActionResultDto Start(string? drive)
    {
        lock (_lock)
        {
            if (drive == "cancel")
            {
                if (_thread is null) return new ActionResultDto(false, "No scan is running.");
                _cancel = true;
                return new ActionResultDto(true, "Stopping the scan.");
            }
            if (_thread is not null) return new ActionResultDto(false, "A scan is already running.");
            var d = DriveInfo.GetDrives().FirstOrDefault(x => x.DriveType == DriveType.Fixed && x.IsReady
                && string.Equals(x.Name, drive, StringComparison.OrdinalIgnoreCase));
            if (d is null) return new ActionResultDto(false, "Choose a fixed drive such as C:\\.");
            _drive = d.Name;
            _started = DateTime.UtcNow;
            _files = 0; _bytes = 0; _current = d.Name; _cancel = false;
            _thread = new Thread(() => Run(d.Name), 16 * 1024 * 1024) { IsBackground = true, Name = "SpaceScan", Priority = ThreadPriority.Lowest };
            _thread.Start();
            return new ActionResultDto(true, "Scan started.");
        }
    }

    /// <summary>Tests: scans any folder synchronously, as a drive scan would.</summary>
    internal SpaceDto ScanNow(string root)
    {
        lock (_lock) { _drive = root; _started = DateTime.UtcNow; _files = 0; _bytes = 0; _cancel = false; }
        Run(root);
        return Get();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);
    private const int BackgroundBegin = 0x00010000, BackgroundEnd = 0x00020000;

    private void Run(string root)
    {
        // Background mode lowers disk and memory priority too (ThreadPriority.Lowest only lowers CPU), so the scan
        // does not slow the user's own disk work.
        bool bg = SetThreadPriority(GetCurrentThread(), BackgroundBegin);
        try { RunScan(root); }
        finally { if (bg) SetThreadPriority(GetCurrentThread(), BackgroundEnd); }
    }

    private void RunScan(string root)
    {
        var folders = new List<SpaceFolderDto>();
        var top = new PriorityQueue<SpaceFileDto, long>(); // smallest of the kept files on top
        string state = "done", note = null!;
        try
        {
            Walk(root, null, 0, folders, top);
            if (_cancel) state = "cancelled";
        }
        catch (Exception ex)
        {
            state = "error"; note = ex.Message;
            _log.LogWarning(ex, "Space scan failed");
        }
        var (total, free) = Space(root);
        var files = new List<SpaceFileDto>();
        while (top.Count > 0) files.Add(top.Dequeue());
        files.Reverse();
        var result = new SpaceDto(state, note, root, _started, DateTime.UtcNow, _files, _bytes, null, total, free,
            folders.OrderByDescending(f => f.Bytes).ToList(), files);
        lock (_lock)
        {
            _result = result;
            _loaded = true;
            _thread = null;
        }
        try { File.WriteAllText(_file, JsonSerializer.Serialize(result, PipeProtocol.Json)); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not save the space scan"); }
    }

    private (long Bytes, long Files) Walk(string dir, string? parent, int depth, List<SpaceFolderDto> folders,
        PriorityQueue<SpaceFileDto, long> top)
    {
        if (_cancel) return (0, 0);
        _current = dir;
        long bytes = 0, files = 0;
        var subdirs = new List<string>();
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        try
        {
            var e = new FileSystemEnumerable<(string Path, bool Dir, long Len, FileAttributes Attr, DateTime Mod)>(dir,
                (ref FileSystemEntry x) => (x.ToFullPath(), x.IsDirectory, x.Length, x.Attributes, x.LastWriteTimeUtc.UtcDateTime), opts);
            foreach (var x in e)
            {
                if (x.Dir)
                {
                    if ((x.Attr & FileAttributes.ReparsePoint) == 0) subdirs.Add(x.Path); // junctions and links: not followed
                    continue;
                }
                long len = StorageMap.TakesNoSpace(x.Attr) ? 0 : x.Len;
                bytes += len; files++;
                Interlocked.Increment(ref _files);
                Interlocked.Add(ref _bytes, len);
                if (len > 0 && (top.Count < KeepFiles || len > top.Peek().Bytes))
                {
                    top.Enqueue(new SpaceFileDto(x.Path, len, x.Mod), len);
                    if (top.Count > KeepFiles) top.Dequeue();
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { /* unreadable folder */ }

        foreach (var sd in subdirs)
        {
            var (b, f) = Walk(sd, dir, depth + 1, folders, top);
            bytes += b; files += f;
        }
        if (depth <= 1 || bytes >= KeepFolderBytes)
            folders.Add(new SpaceFolderDto(dir, parent, bytes, files));
        return (bytes, files);
    }

    private static (long Total, long Free) Space(string root)
    {
        try { var d = new DriveInfo(root); return (d.TotalSize, d.TotalFreeSpace); }
        catch { return (0, 0); }
    }
}
