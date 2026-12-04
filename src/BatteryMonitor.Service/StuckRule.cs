using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>One process that crossed the threshold.</summary>
public sealed record StuckHit(DateTime Utc, int Pid, string Name, double AvgCpu);

/// <summary>
/// A process is stuck when its mean CPU over the last window is at least the threshold, the samples
/// cover at least 80% of the window, and the process has been observed for the whole window.
/// One alert per PID per cooldown. Pure: time comes from the caller.
/// </summary>
public sealed class StuckRule
{
    public const double MinCoverage = 0.8;

    private sealed class History
    {
        public string Name = "";
        public DateTime First;
        public DateTime LastAlert = DateTime.MinValue;
        public readonly Queue<(DateTime Utc, double Cpu)> Samples = new();
    }

    private readonly double _threshold;
    private readonly TimeSpan _window;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _cooldown;
    private readonly Dictionary<int, History> _byPid = new();

    public StuckRule(double cpuPercent, TimeSpan window, TimeSpan sampleInterval, TimeSpan? cooldown = null)
    {
        _threshold = cpuPercent;
        _window = window;
        _interval = sampleInterval;
        _cooldown = cooldown ?? TimeSpan.FromMinutes(15);
    }

    /// <summary>Feed one loop's attributed samples (taken at utc). Returns new alerts.</summary>
    public List<AlertDto> Evaluate(DateTime utc, IEnumerable<ProcessSample> procs) =>
        EvaluateHits(utc, procs).Select(h => new AlertDto(h.Utc, "stuck", h.Pid, h.Name,
            $"{h.Name} (PID {h.Pid}) has averaged {h.AvgCpu:0}% CPU for {_window.TotalMinutes:0} min.")).ToList();

    /// <summary>Same as <see cref="Evaluate"/> but returns the raw hits.</summary>
    public List<StuckHit> EvaluateHits(DateTime utc, IEnumerable<ProcessSample> procs)
    {
        var alerts = new List<StuckHit>();
        var seen = new HashSet<int>();

        foreach (var p in procs)
        {
            if (p.Pid <= 4) continue;
            seen.Add(p.Pid);

            if (!_byPid.TryGetValue(p.Pid, out var h) || !string.Equals(h.Name, p.Name, StringComparison.OrdinalIgnoreCase))
            {
                h = new History { Name = p.Name, First = utc };
                _byPid[p.Pid] = h;
            }

            h.Samples.Enqueue((utc, p.CpuPercent));
            while (h.Samples.Count > 0 && h.Samples.Peek().Utc <= utc - _window) h.Samples.Dequeue();

            if (utc - h.First < _window) continue;
            double coverage = h.Samples.Count * _interval.TotalSeconds / _window.TotalSeconds;
            if (coverage < MinCoverage) continue;
            double avg = h.Samples.Average(s => s.Cpu);
            if (avg < _threshold) continue;
            if (utc - h.LastAlert < _cooldown) continue;

            h.LastAlert = utc;
            alerts.Add(new StuckHit(utc, p.Pid, p.Name, avg));
        }

        // Forget processes that are gone, so a reused PID does not inherit history.
        foreach (var pid in _byPid.Keys.Where(k => !seen.Contains(k)).ToList()) _byPid.Remove(pid);
        return alerts;
    }
}
