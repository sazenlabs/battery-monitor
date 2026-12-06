using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// CPU heat alert: every reading over the last window is at or above the limit, the readings cover at least 80 % of
/// the window, and there was no gap (sleep, service paused) inside it. Names the apps with the most CPU time in the
/// window. One alert per cooldown. Pure: time comes from the caller.
/// </summary>
public sealed class HeatRule
{
    public const double MinCoverage = 0.8;
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

    private readonly double _limitC;
    private readonly TimeSpan _window;
    private readonly TimeSpan _interval;
    private readonly Queue<(DateTime Utc, double TempC, Dictionary<string, double> CpuMs)> _pts = new();
    private DateTime _lastAlert = DateTime.MinValue;

    public HeatRule(double limitC, TimeSpan window, TimeSpan sampleInterval)
    {
        _limitC = limitC;
        _window = window;
        _interval = sampleInterval;
    }

    /// <summary>Feed one loop's CPU temperature (null when not readable) and processes. Returns an alert or null.</summary>
    public AlertDto? Evaluate(DateTime utc, double? tempC, IReadOnlyList<ProcessSample> procs)
    {
        if (tempC is not double t) { _pts.Clear(); return null; }
        if (_pts.Count > 0 && utc - _pts.Last().Utc > 3 * _interval) _pts.Clear(); // slept or paused

        var cpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs)
            if (p.Pid > 4 && p.CpuMsDelta > 0)
            {
                var app = DisplayNames.Resolve(p.Path, p.Name);
                cpu[app] = cpu.GetValueOrDefault(app) + p.CpuMsDelta;
            }
        _pts.Enqueue((utc, t, cpu));
        while (_pts.Count > 0 && _pts.Peek().Utc <= utc - _window) _pts.Dequeue();

        if (utc - _lastAlert < Cooldown) return null;
        double coverage = _pts.Count * _interval.TotalSeconds / _window.TotalSeconds;
        // The readings must span the whole window (first to last), not just most of it.
        if (utc - _pts.Peek().Utc < _window - _interval) return null;
        if (coverage < MinCoverage || _pts.Any(p => p.TempC < _limitC)) return null;

        _lastAlert = utc;
        var avg = _pts.Average(p => p.TempC);
        var max = _pts.Max(p => p.TempC);
        var top = _pts.SelectMany(p => p.CpuMs)
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Ms: g.Sum(kv => kv.Value)))
            .OrderByDescending(x => x.Ms).Take(3).Select(x => x.Name).ToList();
        var msg = $"CPU at {avg:0.00} °C on average for {_window.TotalMinutes:0.#} min (highest {max:0.00} °C, alert at {_limitC:0.#} °C).";
        if (top.Count > 0) msg += " Busiest: " + string.Join(", ", top) + ".";
        return new AlertDto(utc, "heat", 0, "CPU", msg);
    }
}
