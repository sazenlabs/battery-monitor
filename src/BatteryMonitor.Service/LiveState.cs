using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>Latest battery reading and attributed processes, written by the Collector and read by the pipe server.</summary>
public sealed class LiveState
{
    private readonly object _gate = new();
    private BatterySample? _battery;
    private IReadOnlyList<ProcessSample> _processes = Array.Empty<ProcessSample>();
    private double _intervalHours;
    private readonly List<LivePoint> _points = new();
    private readonly List<SpeedPoint> _speed = new();

    /// <summary>The charge limit learned from history (see ChargeSpeed.LearnLimit), set by the collector each hour.</summary>
    public int? ChargeLimitPct { get; set; }

    /// <param name="batteryMwh">Measured battery energy for the interval; defaults to the live rate times the interval.</param>
    public void Update(BatterySample battery, IReadOnlyList<ProcessSample> processes, double intervalHours, double? batteryMwh = null)
    {
        lock (_gate)
        {
            _battery = battery;
            _processes = processes;
            _intervalHours = intervalHours;

            double e = battery.OnAc ? 0 : batteryMwh ?? (battery.RateMw is int r && r < 0 ? -r * intervalHours : 0);
            if (battery.OnAc) _points.Clear();
            _points.Add(new LivePoint(battery.Utc, intervalHours, e, battery.OnAc,
                processes.Where(p => p.EnergyMwh > 0).Select(p => (p.Pid, p.Name, p.EnergyMwh)).ToList()));
            _points.RemoveAll(p => p.Utc < battery.Utc - TimeSpan.FromMinutes(15));
            _speed.Add(new SpeedPoint(battery.Utc, battery.Percent, battery.OnAc, battery.RateMw, battery.RemainingMwh));
            _speed.RemoveAll(p => p.Utc < battery.Utc - TimeSpan.FromMinutes(15));
        }
    }

    /// <summary>
    /// Replaces the latest battery reading without adding a sample point (used right after wake so the next status is
    /// real, not the last reading before sleep). Process data and the time-left window are left as they were.
    /// </summary>
    public void RefreshBattery(BatterySample battery)
    {
        lock (_gate)
        {
            _battery = battery;
            _points.Clear(); // the 10-minute window spans the sleep; its average is no longer meaningful
            _speed.Clear();
            _speed.Add(new SpeedPoint(battery.Utc, battery.Percent, battery.OnAc, battery.RateMw, battery.RemainingMwh));
        }
    }

    public BatterySample? Battery { get { lock (_gate) return _battery; } }

    public StatusDto? Status()
    {
        BatterySample? b;
        List<LivePoint> pts;
        List<SpeedPoint> sp;
        Dictionary<string, string> names;
        lock (_gate)
        {
            b = _battery; pts = _points.ToList(); sp = _speed.ToList();
            names = new(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _processes) names.TryAdd(p.Name, DisplayNames.Resolve(p.Path, p.Name));
        }
        if (b is null) return null;
        // Average over the last 10 minutes on battery; until there are 2 minutes of data, the instant rate.
        var (avg, whatIf) = b.OnAc ? (null, new List<WhatIfDto>()) : TimeLeftCalc.Compute(pts, b.Utc, b.RemainingMwh, 5, n => names.GetValueOrDefault(n, n));
        var left = avg ?? PipeProtocol.TimeLeftMinutes(b.OnAc, b.RateMw, b.RemainingMwh);
        if (sp.Count == 0 || sp[^1].Utc != b.Utc) sp.Add(new SpeedPoint(b.Utc, b.Percent, b.OnAc, b.RateMw, b.RemainingMwh));
        var speed = ChargeSpeed.Live(sp, b.FullMwh, ChargeLimitPct);
        return new StatusDto(b.Percent, b.OnAc, b.RateMw, b.RemainingMwh, b.FullMwh, left, b.Utc, whatIf, speed);
    }

    /// <summary>
    /// The full latest sample with tags. Window ownership is unknown to a service running in session 0,
    /// so App is false here and the tray recomputes the window-derived tags (see ProcessTags).
    /// </summary>
    public ProcessesNowDto ProcessesNow()
    {
        IReadOnlyList<ProcessSample> procs;
        double hours;
        DateTime updated;
        lock (_gate) { procs = _processes; hours = _intervalHours; updated = _battery?.Utc ?? DateTime.UtcNow; }

        var list = procs.Select(p =>
        {
            var t = ProcessTags.Compute(hasWindow: false, parentHasWindow: false, p.ServiceNames, p.Elevated);
            return new ProcessNowDto(p.Pid, p.ParentPid, p.Name, DisplayNames.Resolve(p.Path, p.Name), p.Path,
                Math.Round(p.CpuPercent, 1), p.WorkingSetBytes, hours > 0 ? Math.Round(p.EnergyMwh / hours, 0) : 0,
                p.ServiceNames, t.App, t.Background, t.Service, t.Elevated, t.Hidden,
                hours > 0 ? Math.Round(p.ChipMwh / hours, 0) : 0);
        }).OrderByDescending(p => p.PowerMw).ThenByDescending(p => p.CpuPercent).ToList();
        return new ProcessesNowDto(list, updated);
    }

    /// <summary>Top processes by estimated power (energy of the last interval / interval length), then CPU.</summary>
    public TopDto Top(int n)
    {
        IReadOnlyList<ProcessSample> procs;
        double hours;
        lock (_gate) { procs = _processes; hours = _intervalHours; }
        n = Math.Clamp(n, 1, 50);

        var list = procs
            .Select(p => new TopProcessDto(p.Pid, p.Name, p.Path, Math.Round(p.CpuPercent, 1),
                hours > 0 ? Math.Round(p.EnergyMwh / hours, 0) : 0, p.ServiceNames))
            .OrderByDescending(p => p.PowerMw).ThenByDescending(p => p.CpuPercent)
            .Take(n).ToList();
        return new TopDto(list);
    }
}
