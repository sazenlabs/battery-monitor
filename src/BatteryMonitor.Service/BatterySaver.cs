using System.Runtime.InteropServices;
using System.Text.Json;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>The Windows power-mode overlay (Settings > Power mode), as an interface so tests can fake it.</summary>
public interface IPowerMode
{
    Guid? GetOverlay();
    bool SetOverlay(Guid overlay);
}

/// <summary>powrprof PowerGetEffectiveOverlayScheme / PowerSetActiveOverlayScheme.</summary>
public sealed class WindowsPowerMode : IPowerMode
{
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid effective);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlay);

    public Guid? GetOverlay()
    {
        try { return PowerGetEffectiveOverlayScheme(out var g) == 0 ? g : null; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    public bool SetOverlay(Guid overlay)
    {
        try { return PowerSetActiveOverlayScheme(ref overlay) == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }
}

/// <summary>
/// Battery saver. When enabled and AC goes away it suspends the listed processes that are running and
/// switches the power mode to best power efficiency; when AC returns (or the service stops) it resumes exactly
/// the PIDs it suspended and restores the previous mode. What it did is stored in the meta table, so a
/// restarted service can still undo it. Never throws: failures are logged and reported in the alert.
/// </summary>
public sealed class BatterySaver
{
    public const string MetaKey = "saver_state";
    public static readonly Guid BestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");

    private sealed class Persisted
    {
        public bool Active { get; set; }
        public List<SuspendedDto> Suspended { get; set; } = new();
        /// <summary>The overlay to restore, or null when the mode was not changed.</summary>
        public Guid? PreviousOverlay { get; set; }
        /// <summary>How many times turning off has failed for what is still listed; given up after <see cref="MaxUndoTries"/>.</summary>
        public int UndoTries { get; set; }
    }

    /// <summary>A resume or power-mode restore that fails is retried on later ticks this many times, then dropped.</summary>
    public const int MaxUndoTries = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IProcessControl _pc;
    private readonly IPowerMode _power;
    private readonly IMetaStore _meta;
    private readonly ILogger? _log;
    private readonly object _gate = new();
    private Persisted _state;

    private readonly RuleScope? _scope;

    public BatterySaver(IProcessControl pc, IPowerMode power, IMetaStore meta, ILogger? log = null, RuleScope? scope = null)
    {
        _scope = scope;
        _pc = pc;
        _power = power;
        _meta = meta;
        _log = log;
        _state = Load();
    }

    public SaverStateDto State()
    {
        lock (_gate)
            return new SaverStateDto(_state.Active, _state.Suspended.ToList(), _state.PreviousOverlay is not null);
    }

    /// <summary>
    /// Call every tick with the current AC state (<paramref name="previousOnAc"/> is null on the first tick).
    /// Returns an alert when the saver switched on or off.
    /// </summary>
    public AlertDto? Update(DateTime utc, bool? previousOnAc, bool onAc, RulesConfig cfg, IReadOnlyList<ProcessSample> procs)
    {
        try
        {
            lock (_gate)
            {
                if (_state.Active && (onAc || !cfg.BatterySaver.Enabled)) return Deactivate(utc, onAc ? "AC power is back" : "it was turned off");
                if (!_state.Active && cfg.BatterySaver.Enabled && previousOnAc == true && !onAc) return Activate(utc, cfg, procs);
                return null;
            }
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Battery saver failed");
            return null;
        }
    }

    /// <summary>Undoes everything the saver did. Called when the service stops.</summary>
    public AlertDto? Stop(DateTime utc)
    {
        try { lock (_gate) return _state.Active ? Deactivate(utc, "the service is stopping") : null; }
        catch (Exception ex) { _log?.LogError(ex, "Battery saver could not stop cleanly"); return null; }
    }

    private AlertDto? Activate(DateTime utc, RulesConfig cfg, IReadOnlyList<ProcessSample> procs)
    {
        var s = new Persisted();
        var wanted = cfg.BatterySaver.Suspend.Select(ProcessControl.NormalizeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = new List<string>();

        foreach (var p in procs)
        {
            if (!wanted.Contains(ProcessControl.NormalizeName(p.Name))) continue;
            if (_pc.ProtectedReason(p.Pid, p.Name) is not null) continue;
            if (_scope is not null && !_scope.Allows(cfg, p.Pid)) continue; // only the processes of whoever saved the rules
            var r = _pc.Suspend(p.Pid);
            if (r.Ok) s.Suspended.Add(new SuspendedDto(p.Pid, ProcessControl.NormalizeName(p.Name)));
            else failed.Add($"{p.Name}: {r.Message}");
        }

        bool modeChanged = false;
        if (cfg.BatterySaver.SwitchPowerMode)
        {
            var current = _power.GetOverlay();
            if (current == BestEfficiency) { /* already there; leave it as the user had it */ }
            else if (current is Guid prev && _power.SetOverlay(BestEfficiency)) { s.PreviousOverlay = prev; modeChanged = true; }
            else failed.Add("power mode could not be changed");
        }

        if (s.Suspended.Count == 0 && !modeChanged && failed.Count == 0) return null;

        s.Active = s.Suspended.Count > 0 || modeChanged;
        _state = s;
        Save();

        var did = new List<string>();
        if (s.Suspended.Count > 0) did.Add($"suspended {Describe(s.Suspended)}");
        if (modeChanged) did.Add("set power mode to best power efficiency");
        string msg = "Battery saver on: " + (did.Count > 0 ? string.Join(" and ", did) : "nothing changed") + ".";
        if (failed.Count > 0) msg += " Problems: " + string.Join("; ", failed) + ".";
        _log?.LogInformation("{Message}", msg);
        return new AlertDto(utc, "saver", 0, "Battery saver", msg);
    }

    private AlertDto? Deactivate(DateTime utc, string why)
    {
        var resumed = new List<SuspendedDto>();
        var retry = new List<SuspendedDto>();
        var problems = new List<string>();
        foreach (var sp in _state.Suspended)
        {
            // Only resume a PID that is still the same program; a reused PID is not ours.
            var name = _pc.NameOf(sp.Pid);
            if (name is null) continue; // exited while suspended
            if (!string.Equals(ProcessControl.NormalizeName(name), sp.Name, StringComparison.OrdinalIgnoreCase))
            { problems.Add($"PID {sp.Pid} is now a different program"); continue; }
            var r = _pc.Resume(sp.Pid);
            if (r.Ok) resumed.Add(sp); else { retry.Add(sp); problems.Add($"{sp.Name}: {r.Message}"); }
        }

        bool restored = false;
        if (_state.PreviousOverlay is Guid prev)
        {
            restored = _power.SetOverlay(prev);
            if (!restored) problems.Add("power mode could not be restored");
        }

        bool hadMode = _state.PreviousOverlay is not null;
        // Whatever failed stays recorded and is tried again on the next tick (and after a service restart), so a process
        // is not left suspended, or the power mode changed, without anything to undo it. After MaxUndoTries it is dropped.
        int tries = _state.UndoTries + 1;
        bool keep = (retry.Count > 0 || (hadMode && !restored)) && tries < MaxUndoTries;
        bool firstTry = _state.UndoTries == 0;
        _state = keep
            ? new Persisted { Active = true, Suspended = retry, PreviousOverlay = restored ? null : _state.PreviousOverlay, UndoTries = tries }
            : new Persisted();
        Save();
        // A retry that changed nothing stays quiet; the first attempt, any success and giving up are reported.
        if (keep && !firstTry && resumed.Count == 0 && !restored) return null;
        if (!keep && (retry.Count > 0 || (hadMode && !restored))) problems.Add($"gave up after {tries} tries");

        var did = new List<string>();
        if (resumed.Count > 0) did.Add($"resumed {Describe(resumed)}");
        if (restored) did.Add("restored the power mode");
        string msg = $"Battery saver off ({why}): " + (did.Count > 0 ? string.Join(" and ", did) : hadMode ? "nothing to resume" : "nothing was left running") + ".";
        if (problems.Count > 0) msg += " Problems: " + string.Join("; ", problems) + ".";
        _log?.LogInformation("{Message}", msg);
        return new AlertDto(utc, "saver", 0, "Battery saver", msg);
    }

    private static string Describe(List<SuspendedDto> list)
    {
        var groups = list.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key);
        return string.Join(", ", groups);
    }

    private Persisted Load()
    {
        try
        {
            var text = _meta.GetMeta(MetaKey);
            if (!string.IsNullOrEmpty(text)) return JsonSerializer.Deserialize<Persisted>(text, Json) ?? new Persisted();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not read the saved battery saver state");
        }
        return new Persisted();
    }

    private void Save()
    {
        try { _meta.SetMeta(MetaKey, _state.Active ? JsonSerializer.Serialize(_state, Json) : null); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not save the battery saver state"); }
    }
}
