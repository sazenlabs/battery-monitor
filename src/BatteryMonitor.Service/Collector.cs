using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// Samples battery and processes every SampleSeconds (default 30) and writes them to SQLite.
/// </summary>
public sealed class Collector : BackgroundService
{
    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(1);

    private readonly Db _db;
    private readonly LiveState _live;
    private readonly RulesStore _rules;
    private readonly PowerEvents _power;
    private readonly BatterySaver _saver;
    private readonly WeeklyReportService? _weekly;
    private readonly HardwareSensors? _sensors;
    private readonly UsnJournal? _usn;
    private readonly RulesEngine _engine;
    private readonly IConfiguration _config;
    private readonly ILogger<Collector> _log;
    private readonly ProcessSampler _sampler = new();
    private readonly TimeSpan _interval;

    private DateTime? _lastLoopUtc;
    private BatterySample? _lastBattery;
    private int _lastPercent = -1;
    private DateTime _lastPurgeUtc = DateTime.MinValue;
    private DateTime _lastHousekeepingHour = DateTime.MinValue;
    private readonly HealthService _health;
    private int _healthBusy;
    private int _rulesVersion = -1;
    private RulesConfig _cfg = RulesConfig.Defaults();
    private (DateTime PrevLoop, int Before, DateTime Now, int After)? _pendingGap;

    public Collector(Db db, LiveState live, IConfiguration config, ILogger<Collector> log,
        RulesStore rules, PowerEvents power, BatterySaver saver, IProcessControl processControl, WeeklyReportService? weekly = null,
        HardwareSensors? sensors = null, UsnJournal? usn = null, RuleScope? scope = null)
    {
        _db = db;
        _live = live;
        _log = log;
        _rules = rules;
        _power = power;
        _saver = saver;
        _weekly = weekly;
        _sensors = sensors;
        _usn = usn;
        _config = config;
        var seconds = config.GetValue<int>("SampleSeconds", 30);
        if (seconds < 1) seconds = 30;
        _interval = TimeSpan.FromSeconds(seconds);

        _cfg = EffectiveRules();
        _rulesVersion = _rules.Version;
        _health = new HealthService(db, log);
        _engine = new RulesEngine(_cfg, _interval, processControl, db, new DbSummarySource(db), unusual: new UnusualDrain(db), scope: scope);
    }

    /// <summary>
    /// The rules in force: rules.json, except that the StuckCpuPercent and StuckMinutes keys (appsettings or
    /// environment) override its stuck-process numbers when they are set.
    /// </summary>
    private RulesConfig EffectiveRules()
    {
        var c = _rules.Get();
        if (_config.GetValue<double?>("StuckCpuPercent") is double cpu && cpu > 0) c.StuckCpuPercent = cpu;
        if (_config.GetValue<double?>("StuckMinutes") is double min && min > 0) c.StuckMinutes = min;
        return c;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Undo anything the battery saver did so no process stays frozen after the service is gone.
        if (_saver.Stop(DateTime.UtcNow) is { } alert) _db.InsertAlert(alert);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("Collector started. Interval {Seconds} s. Database {Db}",
            _interval.TotalSeconds, _db.FilePath);

        using var timer = new PeriodicTimer(_interval);
        try
        {
            do
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Sample loop failed; will retry on the next tick");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Service stopping.
        }
    }

    /// <summary>
    /// Once per hour (and on start, which backfills from the raw rows): roll up complete hours and check the weekly
    /// charging reminder. Once per day: read the battery report, off the sampling thread.
    /// </summary>
    private Task _summarising = Task.CompletedTask;
    private DateTime _lastSummarisedHour;

    /// <summary>Keeps the hourly process totals up to date. The first run covers two weeks, so it must not delay sampling.</summary>
    private void SummariseInBackground(DateTime now)
    {
        var hour = Db.FloorHour(now - Db.HourSettle);
        if (hour == _lastSummarisedHour || !_summarising.IsCompleted) return;
        _lastSummarisedHour = hour;
        _summarising = Task.Run(() =>
        {
            try { _db.SummariseProcessHours(now); }
            catch (Exception ex) { _log.LogError(ex, "Summing process hours failed"); }
        });
    }

    private void Housekeeping(DateTime now)
    {
        var hour = Db.FloorHour(now);
        if (hour != _lastHousekeepingHour)
        {
            _lastHousekeepingHour = hour;
            try
            {
                int n = _db.RollupPending(now, DisplayNames.Resolve);
                if (n > 0) _log.LogInformation("Rolled up {Hours} hours", n);
            }
            catch (Exception ex) { _log.LogError(ex, "Hourly rollup failed"); }
            try
            {
                var week = ChargingAnalyzer.Analyze(_db.ChargeRows(now.AddDays(-7), now.AddMinutes(1)),
                    _db.Hours(Db.FloorHour(now.AddDays(-7))), now, 7);
                if (ChargingAnalyzer.Reminder(week, now, _db) is { } alert)
                {
                    _db.InsertAlert(alert);
                    _log.LogWarning("Alert {Kind}: {Message}", alert.Kind, alert.Message);
                }
            }
            catch (Exception ex) { _log.LogError(ex, "Charging reminder failed"); }
            try { _live.ChargeLimitPct = ChargeSpeed.LearnLimit(_db.ChargeRows(now.AddDays(-30), now.AddMinutes(1))); }
            catch (Exception ex) { _log.LogError(ex, "Charge limit lookup failed"); }
            try
            {
                if (_weekly?.Tick(now) is { } weekly)
                {
                    _db.InsertAlert(weekly);
                    _log.LogInformation("Alert {Kind}: {Message}", weekly.Kind, weekly.Message);
                }
            }
            catch (Exception ex) { _log.LogError(ex, "Weekly report failed"); }
        }

        if (_health.Due(now) && Interlocked.CompareExchange(ref _healthBusy, 1, 0) == 0)
            _ = Task.Run(() =>
            {
                try { _health.Refresh(now); }
                catch (Exception ex) { _log.LogError(ex, "Battery report failed"); }
                finally { Interlocked.Exchange(ref _healthBusy, 0); }
            });
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        var battery = BatteryReader.Read();
        var elapsed = _lastLoopUtc is { } last ? now - last : _interval;

        // Rules may have been changed over the pipe since the last tick.
        if (_rules.Version != _rulesVersion)
        {
            _rulesVersion = _rules.Version;
            _cfg = EffectiveRules();
            _engine.Configure(_cfg);
        }

        // Gap heuristic: fallback only. Real sleep/resume events (PowerEvents) are preferred; when a gap is seen
        // we wait one more tick so a real resume event that is still being recorded can claim it.
        if (_pendingGap is { } pg)
        {
            _pendingGap = null;
            if (_power.ResumeSeenSince(pg.PrevLoop))
            {
                _log.LogInformation("Gap before {Time:u} is covered by real power events", pg.PrevLoop);
            }
            else
            {
                int lost = pg.Before - pg.After;
                _db.InsertEvent(new PowerEvent(pg.PrevLoop, "sleep", pg.Before, null));
                _db.InsertEvent(new PowerEvent(pg.Now, "resume", pg.After, $"{lost}% lost"));
                _log.LogInformation("Gap heuristic: sleep at {Before}%, resume at {After}% ({Lost}% lost)", pg.Before, pg.After, lost);
            }
        }
        if (_lastLoopUtc is { } prevLoop && elapsed > 3 * _interval && _lastPercent >= 0 && battery.Percent >= 0)
        {
            _log.LogInformation("Gap of {Gap:F0} s detected", elapsed.TotalSeconds);
            if (!_power.ResumeSeenSince(prevLoop))
                _pendingGap = (prevLoop, _lastPercent, now, battery.Percent);
        }

        // Energy used since the last loop (mWh), for the battery row and the attribution.
        // A long gap (sleep, service paused) is not battery use at the awake rate, so it is capped
        // to one interval; the lost percent is recorded separately as a sleep session.
        var energyElapsed = elapsed > 3 * _interval ? _interval : elapsed;
        double energy = 0;
        if (!battery.OnAc)
        {
            // Prefer the live rate: the firmware updates RemainingMwh only every ~20-60 s, so the
            // capacity drop alternates between 0 and a burst at a 10-30 s sample interval.
            if (battery.RateMw is int rate && rate != 0)
            {
                energy = Math.Abs(rate) * energyElapsed.TotalHours;
            }
            // Capacity drop only across a normal interval: after sleep it holds the whole sleep loss, which is not app use.
            else if (elapsed <= 3 * _interval && battery.RemainingMwh is int remaining && _lastBattery?.RemainingMwh is int previous
                && previous - remaining >= 0)
            {
                energy = previous - remaining;
            }
        }

        bool? prevOnAc = _lastBattery?.OnAc;
        var procs = _sampler.Sample(now);
        var attributed = EnergyAttribution.Attribute(procs, energy);

        // CPU temperature and package power, when the PawnIO driver is there. Never lets a sensor problem stop the sample.
        double? cpuTemp = null;
        double chipMwh = 0;
        if (_sensors is not null)
        {
            try
            {
                var s = _sensors.Read();
                cpuTemp = s.TempC;
                if (s.TempC is not null || s.PackageW is not null) _db.InsertSensor(now, s.TempC, s.PackageW);
                chipMwh = s.PackageW is double w ? w * 1000 * energyElapsed.TotalHours : 0;
            }
            catch (Exception ex) { _log.LogWarning(ex, "Saving CPU sensors failed"); }
        }

        // The chip's share per process, by CPU time. Also on AC, where nothing is measured at the battery.
        if (chipMwh > 0)
            attributed = EnergyAttribution.AttributeChip(attributed, chipMwh, energyElapsed.TotalMilliseconds, Environment.ProcessorCount);


        if (battery.Percent >= 0)
        {
            _db.InsertBattery(battery, EnergyAttribution.BaselineMwh(energy));

            // The power-status event normally records the switch at the exact second; the sample only records it
            // when that event did not (missed, or the service started mid-way). Shared state prevents a duplicate.
            if (_power.ObserveAcFromSample(battery.OnAc))
            {
                _db.InsertEvent(new PowerEvent(now, battery.OnAc ? "ac_on" : "ac_off", battery.Percent, null));
            }

            _lastBattery = battery;
            _lastPercent = battery.Percent;
        }
        else
        {
            _log.LogWarning("Battery percent unavailable; skipping the battery row this loop");
        }

        _db.InsertProcesses(attributed);

        // Disk space per drive and the files that changed (from the NTFS change journal); both are cheap reads.
        try
        {
            _db.InsertVolumes(now, StorageHealth.Volumes());
            if (_usn is not null && _usn.Poll(now) is { Count: > 0 } changes) _db.InsertFileChanges(changes);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Saving disk space or file changes failed"); }

        if (battery.Percent >= 0)
            _live.Update(battery, attributed, energyElapsed.TotalHours, energy);

        try
        {
            var alerts = new List<AlertDto>();
            if (_saver.Update(now, prevOnAc, battery.OnAc, _cfg, attributed) is { } saverAlert) alerts.Add(saverAlert);
            alerts.AddRange(_engine.Evaluate(now, battery, attributed, cpuTemp));
            foreach (var alert in alerts)
            {
                _db.InsertAlert(alert);
                _log.LogWarning("Alert {Kind}: {Message}", alert.Kind, alert.Message);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Rules evaluation failed; will retry on the next tick");
        }

        Housekeeping(now);
        SummariseInBackground(now);

        if (now - _lastPurgeUtc >= PurgeEvery)
        {
            _db.PurgeOlderThan(now);
            _lastPurgeUtc = now;
        }

        _lastLoopUtc = now;

        var top = attributed.OrderByDescending(p => p.EnergyMwh).ThenByDescending(p => p.CpuPercent).FirstOrDefault();
        _log.LogInformation("{Percent}% | {Rate} mW | {Source} | {Count} processes | top by energy: {Top} ({TopMwh:F1} mWh est.)",
            battery.Percent,
            battery.RateMw?.ToString() ?? "n/a",
            battery.OnAc ? "AC" : "battery",
            attributed.Count,
            top?.Name ?? "-",
            top?.EnergyMwh ?? 0);
    }
}
