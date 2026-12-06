using System.Globalization;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>The numbers behind the daily summary.</summary>
public sealed record DaySummary(double HoursOnBattery, double AvgDrainPctPerHour, List<(string Name, double Mwh)> TopApps,
    double? ScreenOnHours = null);

/// <summary>Where the summary numbers come from (the database in production, a fake in tests).</summary>
public interface ISummarySource
{
    DaySummary Summarize(DateTime fromUtc, DateTime toUtc);
}

public sealed class DbSummarySource : ISummarySource
{
    private readonly Db _db;
    public DbSummarySource(Db db) => _db = db;

    public DaySummary Summarize(DateTime fromUtc, DateTime toUtc)
    {
        var (hours, dropped) = _db.DrainStats(fromUtc, toUtc);
        var st = _db.Statement(fromUtc, toUtc, DisplayNames.Resolve);
        var top = st.Apps.Where(a => a.EnergyMwh > 0).Take(5).Select(a => (a.Name, a.EnergyMwh)).ToList();
        var screen = _db.ScreenSplit(fromUtc, toUtc);
        return new DaySummary(hours, hours > 0 ? dropped / hours : 0, top, screen.Known ? screen.OnSeconds / 3600.0 : null);
    }
}

/// <summary>
/// The alert and auto-action rules. Pure and time-injected: the caller passes the time of each tick and
/// every side effect goes through <see cref="IProcessControl"/>, <see cref="IMetaStore"/> or
/// <see cref="ISummarySource"/>. Call <see cref="Evaluate"/> once per collector tick, after attribution.
/// The first tick only records a baseline: CPU is 0 for everything then, and nothing is stopped.
/// </summary>
public sealed class RulesEngine
{
    public const string SummaryDayKey = "summary_last_day";
    public static readonly TimeSpan DrainWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DrainMinSpan = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DrainCooldown = TimeSpan.FromMinutes(30);

    private sealed record DrainPoint(DateTime Utc, int Percent, Dictionary<string, double> Energy);

    private readonly TimeSpan _interval;
    private readonly IProcessControl _pc;
    private readonly IMetaStore _meta;
    private readonly ISummarySource _summary;
    private readonly TimeZoneInfo _tz;
    private readonly UnusualDrain? _unusual;
    private readonly RuleScope? _scope;

    private RulesConfig _cfg;
    private StuckRule _stuck;
    private HeatRule _heat;
    private readonly Dictionary<AutoKillRule, StuckRule> _kills = new(new AutoKillComparer());

    private bool _started;
    private int _prevPercent = -1;
    private bool _chargeFired, _lowFired;
    private readonly Queue<DrainPoint> _drain = new();
    private DateTime _lastDrainAlert = DateTime.MinValue;
    private string? _lastSummaryDay;
    private bool _summaryDayLoaded;

    public RulesEngine(RulesConfig cfg, TimeSpan sampleInterval, IProcessControl pc, IMetaStore meta,
        ISummarySource summary, TimeZoneInfo? tz = null, UnusualDrain? unusual = null, RuleScope? scope = null)
    {
        _scope = scope;
        _unusual = unusual;
        _interval = sampleInterval;
        _pc = pc;
        _meta = meta;
        _summary = summary;
        _tz = tz ?? TimeZoneInfo.Local;
        _cfg = cfg;
        _stuck = NewStuck(cfg);
        _heat = NewHeat(cfg);
        SyncKills(cfg);
    }

    private HeatRule NewHeat(RulesConfig c) => new(c.HeatAlertC, TimeSpan.FromMinutes(c.HeatMinutes), _interval);

    private StuckRule NewStuck(RulesConfig c) =>
        new(c.StuckCpuPercent, TimeSpan.FromMinutes(c.StuckMinutes), _interval);

    /// <summary>Applies new rules. History is kept for rules whose settings did not change.</summary>
    public void Configure(RulesConfig cfg)
    {
        if (cfg.StuckCpuPercent != _cfg.StuckCpuPercent || cfg.StuckMinutes != _cfg.StuckMinutes)
            _stuck = NewStuck(cfg);
        if (cfg.HeatAlertC != _cfg.HeatAlertC || cfg.HeatMinutes != _cfg.HeatMinutes)
            _heat = NewHeat(cfg);
        _cfg = cfg;
        SyncKills(cfg);
    }

    private void SyncKills(RulesConfig cfg)
    {
        var wanted = cfg.AutoKill.ToList();
        foreach (var gone in _kills.Keys.Where(k => !wanted.Contains(k, new AutoKillComparer())).ToList())
            _kills.Remove(gone);
        foreach (var r in wanted)
            if (!_kills.ContainsKey(r))
                _kills[r] = new StuckRule(r.CpuPercent, TimeSpan.FromMinutes(r.Minutes), _interval, TimeSpan.FromMinutes(5));
    }

    public List<AlertDto> Evaluate(DateTime utc, BatterySample battery, IReadOnlyList<ProcessSample> procs, double? cpuTempC = null)
    {
        var alerts = new List<AlertDto>();
        bool first = !_started;
        _started = true;

        if (battery.Percent >= 0)
        {
            Drain(utc, battery, procs, alerts);
            if (_unusual?.Evaluate(utc, battery, procs, _cfg) is { } unusual) alerts.Add(unusual);
            Crossings(utc, battery, alerts);
            _prevPercent = battery.Percent;
        }

        if (!first)
        {
            foreach (var h in _stuck.EvaluateHits(utc, procs))
                alerts.Add(new AlertDto(h.Utc, "stuck", h.Pid, h.Name,
                    $"{h.Name} (PID {h.Pid}) has averaged {h.AvgCpu:0}% CPU for {_cfg.StuckMinutes:0.#} min."));
            AutoKill(utc, battery, procs, alerts);
        }

        // Heat history is kept while the alert is off, so turning it on uses the readings already seen.
        if (_heat.Evaluate(utc, cpuTempC, procs) is { } heat && _cfg.AlertOnHeat) alerts.Add(heat);

        Summary(utc, alerts);
        return alerts;
    }

    // ---- drain ----

    private void Drain(DateTime utc, BatterySample b, IReadOnlyList<ProcessSample> procs, List<AlertDto> alerts)
    {
        if (b.OnAc) { _drain.Clear(); return; }
        if (_drain.Count > 0 && utc - _drain.Last().Utc > 3 * _interval) _drain.Clear(); // slept or paused

        var energy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs)
            if (p.EnergyMwh > 0)
            {
                var app = DisplayNames.Resolve(p.Path, p.Name); // "Android Emulator", not qemu-system-x86_64.exe
                energy[app] = energy.GetValueOrDefault(app) + p.EnergyMwh;
            }
        _drain.Enqueue(new DrainPoint(utc, b.Percent, energy));
        while (_drain.Count > 0 && _drain.Peek().Utc < utc - DrainWindow) _drain.Dequeue();

        if (_drain.Count < 2) return;
        var oldest = _drain.Peek();
        var span = utc - oldest.Utc;
        if (span < DrainMinSpan) return;
        double rate = (oldest.Percent - b.Percent) / span.TotalHours;
        if (rate < _cfg.DrainAlertPctPerHour) return;
        if (utc - _lastDrainAlert < DrainCooldown) return;
        _lastDrainAlert = utc;

        var top = _drain.SelectMany(d => d.Energy)
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Mwh: g.Sum(kv => kv.Value)))
            .OrderByDescending(x => x.Mwh).Take(3).ToList();
        string msg = $"Draining {rate:0.#}%/h over the last {span.TotalMinutes:0} min (alert at {_cfg.DrainAlertPctPerHour:0.#}%/h).";
        if (top.Count > 0)
            msg += " Most energy: " + string.Join(", ", top.Select(t => $"{t.Name} {t.Mwh / 1000.0:0.0} Wh")) + " (estimates).";
        alerts.Add(new AlertDto(utc, "drain", 0, "Battery", msg));
    }

    // ---- 80% / 20% ----

    private void Crossings(DateTime utc, BatterySample b, List<AlertDto> alerts)
    {
        if (!b.OnAc) _chargeFired = false;
        if (b.OnAc) _lowFired = false;
        if (_prevPercent < 0) return;

        if (b.OnAc && !_chargeFired && _prevPercent < _cfg.HighChargePct && b.Percent >= _cfg.HighChargePct)
        {
            _chargeFired = true;
            alerts.Add(new AlertDto(utc, "charge_high", 0, "Battery",
                $"Charged to {b.Percent}% (alert at {_cfg.HighChargePct}%). Unplugging around here is easier on the battery."));
        }
        if (!b.OnAc && !_lowFired && _prevPercent > _cfg.LowBatteryPct && b.Percent <= _cfg.LowBatteryPct)
        {
            _lowFired = true;
            alerts.Add(new AlertDto(utc, "battery_low", 0, "Battery",
                $"Battery at {b.Percent}% (alert at {_cfg.LowBatteryPct}%). Plug in soon."));
        }
    }

    // ---- auto-kill ----

    private void AutoKill(DateTime utc, BatterySample b, IReadOnlyList<ProcessSample> procs, List<AlertDto> alerts)
    {
        foreach (var (rule, sr) in _kills)
        {
            if (rule.OnBatteryOnly && b.OnAc) continue;
            string key = ProcessControl.NormalizeName(rule.Name);
            var named = procs.Where(p => string.Equals(ProcessControl.NormalizeName(p.Name), key, StringComparison.OrdinalIgnoreCase));
            foreach (var h in sr.EvaluateHits(utc, named))
            {
                if (_pc.ProtectedReason(h.Pid, h.Name) is not null) continue; // never act on a protected process
                if (_scope is not null && !_scope.Allows(_cfg, h.Pid)) continue; // only the processes of whoever saved the rules
                var r = _pc.Kill(h.Pid);
                string msg = r.Ok
                    ? $"Stopped {h.Name} (PID {h.Pid}): it averaged {h.AvgCpu:0}% CPU for {rule.Minutes:0.#} min (rule: {rule.CpuPercent:0.#}%)."
                    : $"Could not stop {h.Name} (PID {h.Pid}): {r.Message}";
                alerts.Add(new AlertDto(utc, "autokill", h.Pid, h.Name, msg));
            }
        }
    }

    // ---- daily summary ----

    private void Summary(DateTime utc, List<AlertDto> alerts)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _tz);
        var at = RulesConfig.ParseTime(_cfg.DailySummaryTime) ?? TimeSpan.FromHours(21);
        if (local.TimeOfDay < at) return;

        string day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!_summaryDayLoaded) { _lastSummaryDay = _meta.GetMeta(SummaryDayKey); _summaryDayLoaded = true; }
        if (_lastSummaryDay == day) return;
        _lastSummaryDay = day;
        _meta.SetMeta(SummaryDayKey, day); // first, so a failure below cannot repeat it every tick

        DateTime fromUtc;
        try { fromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified), _tz); }
        catch (ArgumentException) { fromUtc = utc.AddHours(-24); }

        var s = _summary.Summarize(fromUtc, utc);
        string msg = s.HoursOnBattery < 0.05
            ? "Today: no time awake on battery was recorded."
            : $"Today: {s.HoursOnBattery:0.0} h awake on battery, average drain {s.AvgDrainPctPerHour:0.0}%/h.";
        if (s.ScreenOnHours is double screenH && screenH >= 0.05) msg += $" Screen on {screenH:0.0} h.";
        if (s.TopApps.Count > 0)
            msg += " Top apps: " + string.Join(", ", s.TopApps.Take(5).Select(a => $"{a.Name} {a.Mwh / 1000.0:0.0} Wh")) + " (estimates).";
        alerts.Add(new AlertDto(utc, "summary", 0, "Battery", msg));
    }

    /// <summary>Rules are the same entry when name, thresholds and the battery-only flag all match.</summary>
    private sealed class AutoKillComparer : IEqualityComparer<AutoKillRule>
    {
        public bool Equals(AutoKillRule? a, AutoKillRule? b) =>
            a is not null && b is not null
            && string.Equals(ProcessControl.NormalizeName(a.Name), ProcessControl.NormalizeName(b.Name), StringComparison.OrdinalIgnoreCase)
            && a.CpuPercent == b.CpuPercent && a.Minutes == b.Minutes && a.OnBatteryOnly == b.OnBatteryOnly;

        public int GetHashCode(AutoKillRule r) =>
            HashCode.Combine(ProcessControl.NormalizeName(r.Name).ToLowerInvariant(), r.CpuPercent, r.Minutes, r.OnBatteryOnly);
    }
}
