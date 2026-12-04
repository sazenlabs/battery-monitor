namespace BatteryMonitor.Shared;

/// <summary>One live sample for the time-left window: measured battery energy for the interval and each process's share.</summary>
public sealed record LivePoint(DateTime Utc, double IntervalHours, double EnergyMwh, bool OnAc,
    IReadOnlyList<(int Pid, string Name, double Mwh)> Procs);

/// <summary>Time left and the what-if gains, from the last 10 minutes on battery. Pure.</summary>
public static class TimeLeftCalc
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const double MinMinutes = 2;

    /// <summary>
    /// Minutes of battery left = remaining mWh / average discharge mW over the window. Null on AC, with less than
    /// 2 minutes of data, or when no discharge was measured. The what-if list holds the top processes by attributed
    /// power with the minutes gained if that power were removed.
    /// </summary>
    public static (double? Minutes, List<WhatIfDto> WhatIf) Compute(IReadOnlyList<LivePoint> points, DateTime nowUtc,
        int? remainingMwh, int top = 5, Func<string, string>? appName = null)
    {
        var none = (default(double?), new List<WhatIfDto>());
        if (remainingMwh is not int rem || rem <= 0 || points.Count == 0) return none;

        // Only the unbroken run of battery points at the end counts.
        var win = new List<LivePoint>();
        for (int i = points.Count - 1; i >= 0; i--)
        {
            var p = points[i];
            if (p.OnAc) break;
            if (p.Utc < nowUtc - Window) break;
            win.Add(p);
        }
        double hours = win.Sum(p => p.IntervalHours);
        if (hours * 60 < MinMinutes) return none;
        double avgMw = win.Sum(p => p.EnergyMwh) / hours;
        if (avgMw <= 0) return none;
        double minutes = rem / avgMw * 60.0;

        // One row per app: processes that share a display name (all the brave.exe helpers) are added together.
        appName ??= n => n;
        var byApp = new Dictionary<string, (double Mwh, int Pid, double Best, string Exe)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in win)
            foreach (var (pid, name, mwh) in p.Procs)
            {
                var key = appName(name);
                var cur = byApp.TryGetValue(key, out var c) ? c : (0, pid, -1, name);
                cur.Mwh += mwh;
                if (mwh > cur.Best) { cur.Best = mwh; cur.Pid = pid; cur.Exe = name; }
                byApp[key] = cur;
            }

        var list = new List<WhatIfDto>();
        foreach (var kv in byApp.OrderByDescending(k => k.Value.Mwh))
        {
            if (list.Count >= top) break;
            double procMw = kv.Value.Mwh / hours;
            if (procMw <= 0 || procMw >= avgMw) continue;
            if (ProcessControl.NameProtectedReason(kv.Value.Exe, Array.Empty<string>()) is not null) continue;
            double gain = rem / (avgMw - procMw) * 60.0 - minutes;
            list.Add(new WhatIfDto(kv.Key, kv.Value.Pid, Math.Round(procMw / 1000.0, 2), Math.Round(gain, 1)));
        }
        return (minutes, list);
    }
}
