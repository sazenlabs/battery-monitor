using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// Raises an "unusual" alert when the last 30 minutes on battery drain much faster than the same hour of the week
/// has over the last 4 weeks (median of the hourly rollups with at least 30 battery minutes; needs 3 of them).
/// Pure and time-injected: the caller passes the time of each tick; history comes from an <see cref="IRollupSource"/>.
/// </summary>
public sealed class UnusualDrain
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MinSpan = TimeSpan.FromMinutes(25);
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(60);
    public const int BaselineDays = 28;
    public const int MinPoints = 3;
    public const double MinBatteryMinutes = 30;
    /// <summary>Below this the drain is never called unusual, however low the baseline.</summary>
    public const double MinAbsolutePctPerHour = 5;
    private const double BaselineFloor = 0.5;

    private sealed record Point(DateTime Utc, int Percent, Dictionary<string, double> Energy);
    private sealed record Baseline(double Median, int Points, Dictionary<string, double> AppShare);

    private readonly IRollupSource _source;
    private readonly TimeZoneInfo _tz;
    private readonly Func<ProcessSample, string> _appName;
    private readonly Queue<Point> _window = new();
    private DateTime _lastAlert = DateTime.MinValue;
    private (int How, DateTime Hour, Baseline? Value)? _cache;

    public UnusualDrain(IRollupSource source, TimeZoneInfo? tz = null, Func<ProcessSample, string>? appName = null)
    {
        _source = source;
        _tz = tz ?? TimeZoneInfo.Local;
        _appName = appName ?? (p => DisplayNames.Resolve(p.Path, p.Name));
    }

    /// <summary>Median %/h of the matching hours, and how many there were. Pure.</summary>
    public static (double? Median, int Points) MedianBaseline(IReadOnlyList<HourRollup> rollups, int how, DateTime nowUtc)
    {
        var vals = rollups
            .Where(h => h.How == how && h.HourUtc >= Db.FloorHour(nowUtc).AddDays(-BaselineDays) && h.HourUtc < Db.FloorHour(nowUtc)
                        && h.BatteryMinutes >= MinBatteryMinutes && h.PctPerHour is not null)
            .Select(h => h.PctPerHour!.Value).OrderBy(v => v).ToList();
        if (vals.Count == 0) return (null, 0);
        double med = vals.Count % 2 == 1 ? vals[vals.Count / 2] : (vals[vals.Count / 2 - 1] + vals[vals.Count / 2]) / 2.0;
        return (med, vals.Count);
    }

    private Baseline? GetBaseline(DateTime utc)
    {
        int how = Db.HourOfWeek(utc, _tz);
        var hour = Db.FloorHour(utc);
        if (_cache is { } c && c.How == how && c.Hour == hour) return c.Value;

        var from = hour.AddDays(-BaselineDays);
        var hours = _source.Hours(from);
        var (med, points) = MedianBaseline(hours, how, utc);
        Baseline? result = null;
        if (med is double m && points >= MinPoints)
        {
            var good = hours.Where(h => h.How == how && h.BatteryMinutes >= MinBatteryMinutes && h.PctPerHour is not null
                                        && h.HourUtc < hour).Select(h => h.HourUtc).ToHashSet();
            var energy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in _source.AppEnergy(from))
                if (good.Contains(a.HourUtc)) energy[a.App] = energy.GetValueOrDefault(a.App) + a.EnergyMwh;
            double total = energy.Values.Sum();
            var share = total > 0
                ? energy.ToDictionary(kv => kv.Key, kv => kv.Value / total, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            result = new Baseline(m, points, share);
        }
        _cache = (how, hour, result);
        return result;
    }

    public AlertDto? Evaluate(DateTime utc, BatterySample b, IReadOnlyList<ProcessSample> procs, RulesConfig cfg)
    {
        if (b.OnAc || b.Percent < 0 || !cfg.AlertOnUnusualDrain) { _window.Clear(); return null; }
        if (_window.Count > 0 && utc - _window.Last().Utc > TimeSpan.FromMinutes(5)) _window.Clear(); // slept or paused

        var energy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs)
            if (p.EnergyMwh > 0) { var n = _appName(p); energy[n] = energy.GetValueOrDefault(n) + p.EnergyMwh; }
        _window.Enqueue(new Point(utc, b.Percent, energy));
        while (_window.Count > 0 && _window.Peek().Utc < utc - Window) _window.Dequeue();

        var oldest = _window.Peek();
        var span = utc - oldest.Utc;
        if (span < MinSpan) return null;
        double rate = (oldest.Percent - b.Percent) / span.TotalHours;
        if (rate < MinAbsolutePctPerHour) return null;
        if (utc - _lastAlert < Cooldown) return null;

        var baseline = GetBaseline(utc);
        if (baseline is null) return null;
        double usual = Math.Max(baseline.Median, BaselineFloor);
        double factor = rate / usual;
        if (factor < cfg.UnusualDrainFactor) return null;
        _lastAlert = utc;

        // Apps whose share of the window's energy grew most compared with their usual share.
        var now = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var pt in _window)
            foreach (var kv in pt.Energy) now[kv.Key] = now.GetValueOrDefault(kv.Key) + kv.Value;
        double nowTotal = now.Values.Sum();
        var grown = nowTotal <= 0 ? new List<string>() : now
            .Select(kv => (Name: kv.Key, Growth: kv.Value / nowTotal - baseline.AppShare.GetValueOrDefault(kv.Key)))
            .Where(x => x.Growth > 0.02)
            .OrderByDescending(x => x.Growth).Take(3).Select(x => x.Name).ToList();

        string msg = $"Draining {factor:0.0}× your usual ({rate:0.#}%/h now, {baseline.Median:0.#}%/h at this hour of the week).";
        if (grown.Count > 0) msg += " Most above their usual share: " + string.Join(", ", grown) + " (estimates).";
        return new AlertDto(utc, "unusual", 0, "Battery", msg);
    }
}
