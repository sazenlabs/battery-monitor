using System.Diagnostics;
using BatteryMonitor.Shared;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace BatteryMonitor.Service;

/// <summary>
/// Live disk activity per app and per file, from a Windows kernel event trace (physical disk I/O with file names,
/// the source Resource Monitor uses). The trace costs some CPU, so it runs only while someone polls it: the first
/// <see cref="Snapshot"/> starts it, and it stops by itself 20 s after the last one (the Storage view polls every 2 s
/// while it is open). Uses its own session name, so other tools' traces are never touched.
/// </summary>
public sealed class DiskTrace : IDisposable
{
    public const string SessionName = "BatteryMonitor-DiskTrace";
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);

    private sealed record Io(long Ticks, int Pid, string File, long Read, long Write);

    private readonly object _lock = new();
    private readonly ILogger<DiskTrace> _log;
    private readonly Queue<Io> _ios = new();
    private readonly Dictionary<string, int> _opener = new(StringComparer.OrdinalIgnoreCase); // file -> last process that opened it
    private readonly Dictionary<int, string> _names = new();
    private TraceEventSession? _session;
    private DateTime _lastPoll;
    private DateTime _started;
    private string? _error;
    private readonly Timer _idleTimer;

    public DiskTrace(ILogger<DiskTrace> log)
    {
        _log = log;
        _idleTimer = new Timer(_ => StopIfIdle(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public bool Running { get { lock (_lock) return _session is not null; } }

    public DiskLiveDto Snapshot()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _lastPoll = now;
            if (_session is null && !Start())
                return new DiskLiveDto(_error?.Contains("Access", StringComparison.OrdinalIgnoreCase) == true ? "no_access" : "error",
                    _error, 0, 0, 0, [], [], now);

            var cut = now.Ticks - Window.Ticks;
            while (_ios.Count > 0 && _ios.Peek().Ticks < cut) _ios.Dequeue();
            var secs = Math.Max(1, Math.Min(Window.TotalSeconds, (now - _started).TotalSeconds));
            if ((now - _started).TotalSeconds < 1.5)
                return new DiskLiveDto("starting", null, secs, 0, 0, [], [], now);

            // Writes Windows flushes later run under System (PID 4); credit them to the app that opened the file.
            int Who(Io io) => io.Pid is 4 or <= 0 && _opener.TryGetValue(io.File, out var o) ? o : io.Pid;

            var apps = _ios.GroupBy(Who)
                .Select(g => new DiskAppDto(g.Key, NameOf(g.Key), g.Sum(x => x.Read) / secs, g.Sum(x => x.Write) / secs))
                .OrderByDescending(a => a.ReadBps + a.WriteBps).Take(20).ToList();
            // Leave out the trace's own log file.
            var files = _ios.Where(x => x.File.Length > 0 && !x.File.Contains(SessionName, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.File, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var top = g.GroupBy(Who).OrderByDescending(p => p.Sum(x => x.Read + x.Write)).First().Key;
                    return new DiskFileDto(g.Key, NameOf(top), g.Sum(x => x.Read) / secs, g.Sum(x => x.Write) / secs);
                })
                .OrderByDescending(f => f.ReadBps + f.WriteBps).Take(40).ToList();
            return new DiskLiveDto("ok", null, secs, _ios.Sum(x => x.Read) / secs, _ios.Sum(x => x.Write) / secs, apps, files, now);
        }
    }

    private string NameOf(int pid)
    {
        if (pid == 4) return "System (Windows writing cached data)";
        if (pid <= 0) return "Unknown";
        if (_names.TryGetValue(pid, out var n)) return n;
        try
        {
            using var p = Process.GetProcessById(pid);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            n = DisplayNames.Resolve(path, p.ProcessName + ".exe");
        }
        catch { n = $"PID {pid} (ended)"; }
        if (_names.Count > 5000) _names.Clear();
        return _names[pid] = n;
    }

    private bool Start()
    {
        try
        {
            // A session left behind by a crash of this service would block the name; it is ours, so stop it.
            if (TraceEventSession.GetActiveSessionNames().Contains(SessionName))
                using (var old = new TraceEventSession(SessionName, TraceEventSessionOptions.Attach)) old.Stop();

            var s = new TraceEventSession(SessionName) { StopOnDispose = true };
            s.EnableKernelProvider(KernelTraceEventParser.Keywords.DiskIO | KernelTraceEventParser.Keywords.DiskFileIO
                | KernelTraceEventParser.Keywords.FileIOInit);
            var k = s.Source.Kernel;
            k.DiskIORead += e => Add(e.ProcessID, e.FileName, e.TransferSize, 0);
            k.DiskIOWrite += e => Add(e.ProcessID, e.FileName, 0, e.TransferSize);
            k.FileIOCreate += e =>
            {
                if (e.ProcessID is 4 or <= 0 || string.IsNullOrEmpty(e.FileName)) return;
                lock (_lock)
                {
                    if (_opener.Count > 50_000) _opener.Clear();
                    _opener[e.FileName] = e.ProcessID;
                }
            };
            var thread = new Thread(() =>
            {
                try { s.Source.Process(); }
                catch (Exception ex) { _log.LogWarning(ex, "Disk trace stopped"); }
            }) { IsBackground = true, Name = "DiskTrace", Priority = ThreadPriority.BelowNormal };
            thread.Start();
            _session = s;
            _started = DateTime.UtcNow;
            _ios.Clear();
            _error = null;
            _log.LogInformation("Disk trace started");
            return true;
        }
        catch (Exception ex)
        {
            _error = ex is UnauthorizedAccessException
                ? "Access denied: watching disk activity needs administrator rights, which the installed service has."
                : "Could not start watching disk activity: " + ex.Message;
            _log.LogWarning(ex, "Disk trace failed to start");
            return false;
        }
    }

    private void Add(int pid, string? file, long read, long write)
    {
        lock (_lock)
        {
            if (_session is null) return;
            _ios.Enqueue(new Io(DateTime.UtcNow.Ticks, pid, file ?? "", read, write));
            if (_ios.Count > 200_000) _ios.Dequeue(); // bound memory under a storm
        }
    }

    private void StopIfIdle()
    {
        lock (_lock)
        {
            if (_session is null || DateTime.UtcNow - _lastPoll < Idle) return;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        try { _session?.Dispose(); } catch { }
        _session = null;
        _ios.Clear();
        _opener.Clear();
        _names.Clear();
        _log.LogInformation("Disk trace stopped (nobody watching)");
    }

    public void Dispose()
    {
        _idleTimer.Dispose();
        lock (_lock) StopLocked();
    }
}
