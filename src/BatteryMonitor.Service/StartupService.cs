using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// The startup audit behind the pipe ops startup_list, startup_set, startup_record and startup_changes.
/// The service reads and changes everything outside the signed-in user's own context (HKLM Run, common Startup folder,
/// scheduled tasks, services). The tray sends the user-context items (HKCU, user Startup folder) with each list request
/// and changes those itself, then reports the change back with startup_record.
/// </summary>
public sealed class StartupService
{
    public const int BootWindowMinutes = 10;
    public const int MaxBootRows = 6;

    private readonly Db _db;
    private readonly IStartupSource _source;
    private readonly StartupManager _manager;
    private readonly string _systemRoot;
    private readonly bool _enumerateUser;
    private readonly Func<bool> _elevated;
    private readonly Func<DateTime> _now;
    private readonly Func<DateTime> _bootUtc;
    private readonly Func<DateTime, BootTimingDto?> _bootTiming;
    private volatile Tuple<DateTime, BootTimingDto?>? _timingCache; // a reference, so pipe threads never see half of it
    private volatile Tuple<DateTime, List<StartupItemRaw>>? _machineCache; // walking every task and service is slow

    /// <summary>The machine scan is reused for this long (it walks every scheduled task and service).</summary>
    public static readonly TimeSpan MachineCacheFor = TimeSpan.FromSeconds(60);

    /// <summary>Machine items, from a scan at most <see cref="MachineCacheFor"/> old unless <paramref name="fresh"/>.</summary>
    private List<StartupItemRaw> Machine(bool fresh = false)
    {
        var now = _now();
        if (!fresh && _machineCache is { } c && now - c.Item1 < MachineCacheFor && now >= c.Item1) return c.Item2;
        var list = _source.EnumerateMachine();
        _machineCache = Tuple.Create(now, list);
        return list;
    }

    /// <param name="enumerateUser">True in a console run, where the service runs as the user. As LocalSystem its HKCU is not the user's.</param>
    public StartupService(Db db, IStartupSource source, StartupManager manager, bool enumerateUser,
        string? systemRoot = null, Func<bool>? elevated = null, Func<DateTime>? now = null, Func<DateTime>? bootUtc = null,
        Func<DateTime, BootTimingDto?>? bootTiming = null)
    {
        _bootTiming = bootTiming ?? BootTiming.Read;
        _db = db;
        _source = source;
        _manager = manager;
        _enumerateUser = enumerateUser;
        _systemRoot = systemRoot ?? Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        _elevated = elevated ?? StartupSystem.IsElevated;
        _now = now ?? (() => DateTime.UtcNow);
        _bootUtc = bootUtc ?? (() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    public StartupListDto List(List<StartupItemRaw>? userItems)
    {
        var now = _now();
        var raw = new List<StartupItemRaw>(Machine());
        if (_enumerateUser) raw.AddRange(_source.EnumerateUser());
        if (userItems is not null) raw.AddRange(userItems.Where(i => StartupId.IsUserScope(i.Id)));
        var (visible, win, prot) = StartupClassifier.Classify(raw, _systemRoot);

        var from = now.AddDays(-7);
        var apps = _db.AppEnergy(from).GroupBy(a => a.App, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(a => a.EnergyMwh), StringComparer.OrdinalIgnoreCase);
        var hours = _db.Hours(Db.FloorHour(from));
        double days = hours.Select(h => h.HourUtc).Distinct().Count() / 24.0;
        double batteryMin = hours.Sum(h => h.BatteryMinutes);
        double? avgW = batteryMin >= 10 ? hours.Sum(h => h.EnergyMwh) / (batteryMin / 60.0) / 1000.0 : null;

        var items = StartupEnergy.Build(visible, apps, days, hours.Sum(h => h.EnergyMwh));
        var flagged = items.Where(i => i.Flagged).ToList();
        double flaggedPerDay = flagged.Sum(i => i.PerDayMwh ?? 0);
        return new StartupListDto(items, win, prot, days > 0 ? days : null, avgW,
            flagged.Select(i => i.Name).ToList(), flaggedPerDay, StartupEnergy.ExtraMinutesPerDay(flaggedPerDay, avgW),
            _elevated(), LastBoot(now));
    }

    /// <summary>Energy per app in the first 10 minutes after boot, if the service was running then.</summary>
    public LastBootDto LastBoot(DateTime now)
    {
        var boot = _bootUtc();
        var to = boot.AddMinutes(BootWindowMinutes);
        if (to > now) to = now;
        var timing = Timing(boot);
        var (up, onBattery, apps) = _db.EnergyInSpan(boot, to, 3, DisplayNames.Resolve);
        if (!up) return new LastBootDto(boot, "no_data", 0, new(), timing);
        double total = apps.Sum(a => a.Mwh);
        if (total <= 0) return new LastBootDto(boot, onBattery ? "ok" : "on_ac", 0, new(), timing);
        var rows = apps.Take(MaxBootRows).Select(a => new BootAppDto(a.Name, a.Mwh)).ToList();
        double rest = apps.Skip(MaxBootRows).Sum(a => a.Mwh);
        if (rest > 0) rows.Add(new BootAppDto("Everything else", rest));
        return new LastBootDto(boot, "ok", total, rows, timing);
    }

    /// <summary>Boot timing, read once per boot (the event log query takes a moment and the answer never changes).
    /// The boot time from the tick count can wobble by a few ms, so a boot within 1 minute counts as the same.</summary>
    private BootTimingDto? Timing(DateTime boot)
    {
        if (_timingCache is { } c && Math.Abs((c.Item1 - boot).TotalMinutes) < 1) return c.Item2;
        var t = _bootTiming(boot);
        // Sign-in may not have happened yet right after boot; cache only a complete answer.
        if (t?.SignInSeconds is not null) _timingCache = Tuple.Create(boot, (BootTimingDto?)t);
        return t;
    }

    public StartupSetDto Set(PipeRequest req)
    {
        if (req.ChangeId is long cid)
        {
            var change = _db.StartupChange(cid);
            if (change is null) return new(false, "That change was not found.", null);
            if (change.UndoneUtc is not null) return new(false, "That change was already undone.", null);
            // Undo writes as SYSTEM too, so it gets the same allow-list as a change: a row in data.db (which an import
            // could have brought in) must not set a Windows or protected service or task.
            if (!StartupId.IsUserScope(change.ItemId) && !IsListed(change.ItemId))
                return new(false, "That item is not on the Startup list, so it can't be changed here.", null);
            var r = _manager.Restore(change);
            if (r.Ok) { _db.MarkStartupUndone(cid, _now()); _machineCache = null; }
            return new(r.Ok, r.Message, null);
        }
        if (string.IsNullOrEmpty(req.Id) || req.Enabled is not bool enable) return new(false, "Missing id or enabled.", null);
        // Only an item the Startup page itself lists may be changed: Windows and protected items, and any service or task
        // the client names that is not in the list, are refused (the service runs as LocalSystem; the caller may not).
        if (!StartupId.IsUserScope(req.Id) && !IsListed(req.Id)) return new(false, "That item is not on the Startup list, so it can't be changed here.", null);
        var (res, ch) = _manager.SetEnabled(req.Id, enable, req.Name, req.PerDayMwh);
        if (ch is null) return new(res.Ok, res.Message, null);
        if (MarkOriginalUndone(ch)) { _machineCache = null; return new(true, res.Message, null); }
        _machineCache = null; // the list must show the change
        long id = _db.InsertStartupChange(ch);
        return new(true, res.Message, ch with { Id = id });
    }

    /// <summary>True when <paramref name="id"/> is one of the machine items the Startup page shows (exact id match).</summary>
    public bool IsListed(string id)
    {
        bool In(List<StartupItemRaw> items) => StartupClassifier.Classify(items, _systemRoot).Visible
            .Any(i => string.Equals(i.Id, id, StringComparison.Ordinal));
        return In(Machine()) || In(Machine(fresh: true)); // a fresh scan only when the cached one lacks it
    }

    /// <summary>Stores a change the tray made in the user's context, or marks one undone.</summary>
    public StartupSetDto Record(PipeRequest req)
    {
        if (req.Change is { } c)
        {
            if (!StartupId.IsUserScope(c.ItemId)) return new(false, "Only user-context changes are recorded this way.", null);
            if (MarkOriginalUndone(c)) return new(true, "Recorded.", null);
            long id = _db.InsertStartupChange(c with { UndoneUtc = null });
            return new(true, "Recorded.", c with { Id = id });
        }
        if (req.ChangeId is long cid)
        {
            // Only a change the tray made (user context) is marked undone this way; a machine change is undone by Set.
            var ch = _db.StartupChange(cid);
            if (ch is null || !StartupId.IsUserScope(ch.ItemId)) return new(false, "Only user-context changes are recorded this way.", null);
            return new(_db.MarkStartupUndone(cid, _now()), "Marked undone.", null);
        }
        return new(false, "Nothing to record.", null);
    }

    /// <summary>
    /// When a change puts an item back to the state an earlier, not yet undone change took it from, that earlier change is
    /// marked undone instead of adding a new row. Returns true when it did.
    /// </summary>
    public bool MarkOriginalUndone(StartupChangeDto c)
    {
        var orig = _db.StartupChanges(200).FirstOrDefault(o => o.UndoneUtc is null && o.ItemId == c.ItemId && o.Prev == c.New);
        return orig is not null && _db.MarkStartupUndone(orig.Id, _now());
    }

    public List<StartupChangeDto> Changes() => _db.StartupChanges(30);
}
