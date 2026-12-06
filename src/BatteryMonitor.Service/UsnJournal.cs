using System.Runtime.InteropServices;
using BatteryMonitor.Shared;
using Microsoft.Win32.SafeHandles;

namespace BatteryMonitor.Service;

/// <summary>
/// Which files changed on each NTFS fixed drive, from the volume's change journal (USN journal). Windows already
/// writes every change there; this only reads the new entries once per sample, so it costs very little.
/// For each changed file it reads its size now and compares it with the size seen before, so growth and shrinking
/// are known; the journal itself does not say which app made a change. Needs admin rights (the service has them).
/// Changes too small to matter are not kept (see <see cref="Keep"/>).
/// </summary>
public sealed class UsnJournal : IDisposable
{
    public const long MinDeltaBytes = 64 * 1024;
    public const int MinWrites = 20;
    private const int MaxResolvePerTick = 400;
    private const int MaxReadsPerTick = 64;
    private const int BufferSize = 64 * 1024;

    private sealed class Volume
    {
        public required string Drive;      // "C:\"
        public required SafeFileHandle Handle;
        public ulong JournalId;
        public long NextUsn;
        public readonly Dictionary<ulong, long> Sizes = new();   // file id -> last size seen
        public readonly Dictionary<ulong, string> Paths = new(); // file id -> last full path seen
    }

    private sealed class Seen
    {
        public string Name = "";
        public ulong Parent;
        public uint Reasons;
        public int Writes;
    }

    private readonly ILogger<UsnJournal> _log;
    private readonly List<Volume> _vols = new();
    private DateTime _lastOpen = DateTime.MinValue;

    public UsnJournal(ILogger<UsnJournal> log) => _log = log;

    /// <summary>Reads the journal entries added since the last call and returns the file changes worth keeping.</summary>
    public List<FileChange> Poll(DateTime utc)
    {
        if (DateTime.UtcNow - _lastOpen > TimeSpan.FromMinutes(10)) OpenVolumes(); // drives can appear later
        var all = new List<FileChange>();
        foreach (var v in _vols.ToList())
        {
            try { all.AddRange(PollVolume(v, utc)); }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Reading the change journal of {Drive} failed", v.Drive);
                v.Handle.Dispose();
                _vols.Remove(v);
            }
        }
        return all;
    }

    /// <summary>Which changes are kept: real growth or shrinking, new or deleted files of some size, or busy files.</summary>
    public static bool Keep(FileChange c) =>
        Math.Abs(c.DeltaBytes) >= MinDeltaBytes || c.Writes >= MinWrites
        || (c.Kind != "changed" && (c.SizeBytes ?? Math.Abs(c.DeltaBytes)) >= MinDeltaBytes);

    /// <summary>The size change of a file, given what the journal said and the sizes before and now.</summary>
    public static (long Delta, string Kind) Classify(uint reasons, long? before, long? now)
    {
        bool created = (reasons & FILE_CREATE) != 0, deleted = (reasons & FILE_DELETE) != 0;
        if (deleted) return (created ? 0 : -(before ?? 0), created ? "changed" : "deleted"); // a temp file made and removed nets 0
        if (now is null) return (0, "changed");
        if (before is long b) return (now.Value - b, created ? "created" : "changed");
        return (created ? now.Value : 0, created ? "created" : "changed"); // first time seen: growth unknown unless new
    }

    private void OpenVolumes()
    {
        _lastOpen = DateTime.UtcNow;
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.DriveFormat != "NTFS") continue;
                if (_vols.Any(v => v.Drive.Equals(d.Name, StringComparison.OrdinalIgnoreCase))) continue;
                var h = CreateFile(@"\\.\" + d.Name.TrimEnd('\\'), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) { _log.LogInformation("Change journal of {Drive}: cannot open the volume ({Err})", d.Name, Marshal.GetLastWin32Error()); continue; }
                if (!QueryJournal(h, out var jd)) { h.Dispose(); _log.LogInformation("Change journal of {Drive}: none", d.Name); continue; }
                _vols.Add(new Volume { Drive = d.Name, Handle = h, JournalId = jd.UsnJournalID, NextUsn = jd.NextUsn });
            }
            catch (Exception ex) { _log.LogInformation(ex, "Change journal of {Drive}: skipped", d.Name); }
        }
    }

    private static bool QueryJournal(SafeFileHandle h, out USN_JOURNAL_DATA_V0 jd) =>
        DeviceIoControl(h, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, out jd, Marshal.SizeOf<USN_JOURNAL_DATA_V0>(), out _, IntPtr.Zero);

    private List<FileChange> PollVolume(Volume v, DateTime utc)
    {
        if (!QueryJournal(v.Handle, out var jd)) return [];
        if (jd.UsnJournalID != v.JournalId || v.NextUsn < jd.LowestValidUsn)
        {
            // The journal was recreated or wrapped past us: start again from now.
            v.JournalId = jd.UsnJournalID; v.NextUsn = jd.NextUsn;
            return [];
        }

        var seen = new Dictionary<ulong, Seen>();
        var buf = Marshal.AllocHGlobal(BufferSize);
        try
        {
            for (int i = 0; i < MaxReadsPerTick && v.NextUsn < jd.NextUsn; i++)
            {
                var req = new READ_USN_JOURNAL_DATA_V0
                {
                    StartUsn = v.NextUsn, ReasonMask = 0xFFFFFFFF, ReturnOnlyOnClose = 0, Timeout = 0, BytesToWaitFor = 0,
                    UsnJournalID = v.JournalId,
                };
                if (!DeviceIoControl(v.Handle, FSCTL_READ_USN_JOURNAL, ref req, Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>(), buf, BufferSize, out var got, IntPtr.Zero))
                {
                    v.NextUsn = jd.NextUsn; // could not read (e.g. journal deleted); skip ahead
                    break;
                }
                if (got < 8) break;
                var next = Marshal.ReadInt64(buf);
                int off = 8;
                while (off + 60 <= got)
                {
                    int len = Marshal.ReadInt32(buf, off);
                    if (len <= 0 || off + len > got) break;
                    ushort major = (ushort)Marshal.ReadInt16(buf, off + 4);
                    if (major == 2)
                    {
                        ulong frn = (ulong)Marshal.ReadInt64(buf, off + 8);
                        ulong parent = (ulong)Marshal.ReadInt64(buf, off + 16);
                        uint reason = (uint)Marshal.ReadInt32(buf, off + 40);
                        uint attrs = (uint)Marshal.ReadInt32(buf, off + 52);
                        int nameLen = (ushort)Marshal.ReadInt16(buf, off + 56);
                        int nameOff = (ushort)Marshal.ReadInt16(buf, off + 58);
                        if ((attrs & 0x10) == 0) // files only, not folders
                        {
                            if (!seen.TryGetValue(frn, out var s)) seen[frn] = s = new Seen();
                            s.Name = Marshal.PtrToStringUni(buf + off + nameOff, nameLen / 2);
                            s.Parent = parent;
                            s.Reasons |= reason;
                            if ((reason & (DATA_OVERWRITE | DATA_EXTEND | DATA_TRUNCATION)) != 0 && (reason & CLOSE) == 0) s.Writes++;
                        }
                    }
                    off += len;
                }
                if (next <= v.NextUsn) break;
                v.NextUsn = next;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }

        // Only files whose content or existence changed; the busiest first, at most MaxResolvePerTick of them.
        const uint interesting = DATA_OVERWRITE | DATA_EXTEND | DATA_TRUNCATION | FILE_CREATE | FILE_DELETE;
        var changes = new List<FileChange>();
        foreach (var (frn, s) in seen.Where(kv => (kv.Value.Reasons & interesting) != 0)
                     .OrderByDescending(kv => (kv.Value.Reasons & (FILE_CREATE | FILE_DELETE)) != 0).ThenByDescending(kv => kv.Value.Writes)
                     .Take(MaxResolvePerTick))
        {
            bool deleted = (s.Reasons & FILE_DELETE) != 0;
            long? before = v.Sizes.TryGetValue(frn, out var b) ? b : null;
            long? now = null;
            string? path = null;
            if (!deleted && OpenById(v.Handle, frn) is { } fh)
                using (fh)
                {
                    if (GetFileSizeEx(fh, out var size)) now = size;
                    path = FinalPath(fh);
                }
            if (path is null)
            {
                // Deleted (or not openable): its folder plus the name from the journal.
                v.Paths.TryGetValue(frn, out path);
                if (path is null && OpenById(v.Handle, s.Parent) is { } ph)
                    using (ph) { var dir = FinalPath(ph); if (dir is not null) path = Path.Combine(dir, s.Name); }
                path ??= Path.Combine(v.Drive, "…", s.Name);
            }
            var (delta, kind) = Classify(s.Reasons, before, now);
            if (deleted) { v.Sizes.Remove(frn); v.Paths.Remove(frn); }
            else
            {
                if (now is long n) v.Sizes[frn] = n;
                v.Paths[frn] = path;
            }
            var c = new FileChange(utc, v.Drive, path, delta, deleted ? null : now, s.Writes, kind);
            if (Keep(c)) changes.Add(c);
        }
        if (v.Sizes.Count > 300_000) { v.Sizes.Clear(); v.Paths.Clear(); } // bound memory
        return changes;
    }

    private static SafeFileHandle? OpenById(SafeFileHandle volume, ulong frn)
    {
        var id = new FILE_ID_DESCRIPTOR { dwSize = Marshal.SizeOf<FILE_ID_DESCRIPTOR>(), Type = 0, FileId = (long)frn };
        var h = OpenFileById(volume, ref id, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, FILE_FLAG_BACKUP_SEMANTICS);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    private static string? FinalPath(SafeFileHandle h)
    {
        var sb = new char[1024];
        int n = GetFinalPathNameByHandle(h, sb, sb.Length, 0);
        if (n <= 0 || n >= sb.Length) return null;
        var p = new string(sb, 0, n);
        return p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p;
    }

    public void Dispose()
    {
        foreach (var v in _vols) v.Handle.Dispose();
        _vols.Clear();
    }

    // ---- Win32 ----
    private const uint GENERIC_READ = 0x80000000, FILE_READ_ATTRIBUTES = 0x80;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FSCTL_QUERY_USN_JOURNAL = 0x000900f4, FSCTL_READ_USN_JOURNAL = 0x000900bb;
    public const uint DATA_OVERWRITE = 0x1, DATA_EXTEND = 0x2, DATA_TRUNCATION = 0x4, FILE_CREATE = 0x100, FILE_DELETE = 0x200, CLOSE = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct USN_JOURNAL_DATA_V0
    {
        public ulong UsnJournalID; public long FirstUsn; public long NextUsn; public long LowestValidUsn; public long MaxUsn;
        public ulong MaximumSize; public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct READ_USN_JOURNAL_DATA_V0
    {
        public long StartUsn; public uint ReasonMask; public uint ReturnOnlyOnClose; public ulong Timeout; public ulong BytesToWaitFor; public ulong UsnJournalID;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FILE_ID_DESCRIPTOR
    {
        [FieldOffset(0)] public int dwSize;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public long FileId;
        [FieldOffset(8)] private Guid _pad; // the union is 16 bytes (FILE_ID_128)
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, out USN_JOURNAL_DATA_V0 outBuf, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref READ_USN_JOURNAL_DATA_V0 inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volume, ref FILE_ID_DESCRIPTOR id, uint access, uint share, IntPtr sa, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileSizeEx(SafeFileHandle h, out long size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle h, [Out] char[] path, int len, int flags);
}
