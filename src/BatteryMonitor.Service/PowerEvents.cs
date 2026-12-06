using System.Diagnostics;
using BatteryMonitor.Shared;
using Microsoft.Win32;

namespace BatteryMonitor.Service;

/// <summary>
/// Real sleep and resume events. In service mode <see cref="BatteryWindowsLifetime"/> calls
/// <see cref="OnSuspend"/> / <see cref="OnResume"/>; in console mode <see cref="HookSystemEvents"/> subscribes to
/// <see cref="SystemEvents.PowerModeChanged"/>. The collector asks <see cref="ResumeSeenSince"/> so it only
/// falls back to its gap heuristic when no real event arrived.
/// </summary>
public sealed class PowerEvents
{
    private readonly Db _db;
    private readonly RulesStore _rules;
    private readonly ILogger<PowerEvents> _log;
    private readonly Func<BatterySample> _readBattery;
    private readonly Func<string?> _lastWake;
    private readonly LiveState? _live;
    private readonly object _gate = new();

    private readonly Func<DateTime, DateTime, DateTime?> _hibernatedAt;

    private int _sleepPercent = -1;
    private DateTime? _sleepUtc;
    private DateTime? _lastResumeUtc;

    /// <summary>How long to wait for the tray's screen-on report before judging a wake with no named source.</summary>
    internal TimeSpan ScreenWait { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Last known AC state, shared by the power-status event and the collector's samples, so a
    /// plug/unplug is recorded once: at the exact second by the event, or by the next sample as a fallback.</summary>
    private bool? _ac;
    private int _statusBusy;
    private bool _hooked;
    private PowerModeChangedEventHandler? _handler;

    public PowerEvents(Db db, RulesStore rules, ILogger<PowerEvents> log,
        Func<BatterySample>? readBattery = null, Func<string?>? lastWake = null, LiveState? live = null,
        Func<DateTime, DateTime, DateTime?>? hibernatedAt = null)
    {
        _hibernatedAt = hibernatedAt ?? ReadHibernatedAt;
        _live = live;
        _db = db;
        _rules = rules;
        _log = log;
        _readBattery = readBattery ?? BatteryReader.Read;
        _lastWake = lastWake ?? RunLastWake;
    }

    /// <summary>True once real events can arrive (service lifetime or SystemEvents hooked).</summary>
    public bool Active { get; set; }

    /// <summary>True when a real resume was recorded after <paramref name="utc"/>.</summary>
    public bool ResumeSeenSince(DateTime utc)
    {
        lock (_gate) return _lastResumeUtc is { } r && r >= utc;
    }

    /// <summary>The machine is going to sleep. Stores a "sleep" event with the battery percent.</summary>
    public void OnSuspend(DateTime? utc = null)
    {
        try
        {
            var now = utc ?? DateTime.UtcNow;
            int pct = _readBattery().Percent;
            lock (_gate) { _sleepPercent = pct; _sleepUtc = now; }
            if (pct >= 0) _db.InsertEvent(new PowerEvent(now, "sleep", pct, null));
            _log.LogInformation("Sleep at {Percent}%", pct);
        }
        catch (Exception ex) { _log.LogError(ex, "Could not record the sleep event"); }
    }

    /// <summary>
    /// The machine woke. Marks the resume at once (so the collector does not guess), then reads the wake source
    /// on a worker thread (powercfg can take seconds) and stores the "resume" event with it.
    /// </summary>
    public void OnResume(DateTime? utc = null)
    {
        var now = utc ?? DateTime.UtcNow;
        lock (_gate) _lastResumeUtc = now;
        // The live state still holds the last pre-sleep reading until the next sample (up to 30 s away): refresh it now.
        try { var b = _readBattery(); if (b.Percent >= 0) _live?.RefreshBattery(b with { Utc = now }); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not refresh the live battery state after resume"); }
        Task.Run(() => RecordResume(now));
    }

    internal void RecordResume(DateTime now)
    {
        try
        {
            int pct = _readBattery().Percent;
            int before;
            DateTime? sleptAt;
            lock (_gate) { before = _sleepPercent; _sleepPercent = -1; sleptAt = _sleepUtc; _sleepUtc = null; }
            var wake = LastWake.Parse(_lastWake());

            // Windows moves a long sleep to hibernate; after a hibernate it names no wake source.
            DateTime? hibernated = null;
            if (sleptAt is { } s)
            {
                try { hibernated = _hibernatedAt(s, now); }
                catch (Exception ex) { _log.LogWarning(ex, "Could not check for hibernate"); }
            }
            bool unknown = wake.Kind == "none";
            string detail = hibernated is { } h && sleptAt is { } s2
                ? $"Hibernated after {Dur(h - s2)}. " + (unknown ? "Windows names no wake source after hibernate" : wake.Detail)
                : wake.Detail;

            if (pct >= 0)
                _db.InsertEvent(new PowerEvent(now, "resume", pct, detail));
            _log.LogInformation("Resume at {Percent}% (was {Before}%). {Wake}", pct, before, detail);

            if (!wake.Unexpected || !_rules.Get().AlertOnUnexpectedWake) return;
            // No named source is only suspicious when nobody was there: a hibernate resume never names one, and a
            // person opening the lid turns the screen on (the tray reports it within seconds).
            if (unknown && (hibernated is not null || ScreenCameOn(sleptAt ?? now.AddMinutes(-2))))
            {
                _log.LogInformation("Wake with no named source treated as user wake ({Why})", hibernated is not null ? "hibernate" : "screen on");
                return;
            }
            string lost = before >= 0 && pct >= 0 ? $" The battery went from {before}% to {pct}% while asleep." : "";
            _db.InsertAlert(new AlertDto(now, "unexpected_wake", 0, wake.Description.Length > 0 ? wake.Description : "Unknown",
                $"{wake.Detail}.{lost}"));
        }
        catch (Exception ex) { _log.LogError(ex, "Could not record the resume event"); }
    }

    /// <summary>Waits up to <see cref="ScreenWait"/> for a screen_on stored at or after <paramref name="sinceUtc"/>.</summary>
    private bool ScreenCameOn(DateTime sinceUtc)
    {
        var until = DateTime.UtcNow + ScreenWait;
        while (true)
        {
            if (_db.HasEventSince("screen_on", sinceUtc)) return true;
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(1000);
        }
    }

    internal static string Dur(TimeSpan t)
    {
        int m = Math.Max(0, (int)Math.Round(t.TotalMinutes));
        return m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} h" : $"{m / 60} h {m % 60} min";
    }

    /// <summary>
    /// The first Kernel-Power 42 ("entering sleep") with EffectiveState 5 (S4, hibernate) between the two times, from
    /// the System log; null when the sleep stayed in S3.
    /// </summary>
    internal static DateTime? ReadHibernatedAt(DateTime fromUtc, DateTime toUtc)
    {
        string q = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=42 and TimeCreated[@SystemTime>='"
            + fromUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture) + "' and @SystemTime<='" + toUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture) + "']]]";
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(
            new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, q));
        for (var e = reader.ReadEvent(); e is not null; e = reader.ReadEvent())
        {
            using (e)
            {
                // Event data: TargetState, EffectiveState, Reason, Flags, TransitionsToOn.
                if (e.Properties.Count > 1 && Convert.ToInt64(e.Properties[1].Value) == 5 && e.TimeCreated is { } t)
                    return t.ToUniversalTime();
            }
        }
        return null;
    }

    /// <summary>
    /// Windows says the power status changed (charger connected or removed, or the percent moved). Reads the
    /// battery on a worker thread and, if the AC state flipped, stores ac_on/ac_off at <paramref name="utc"/> plus
    /// a battery row, so charging sessions and the chart start at the real moment instead of the next sample.
    /// </summary>
    public void OnPowerStatusChange(DateTime? utc = null)
    {
        var now = utc ?? DateTime.UtcNow;
        if (Interlocked.Exchange(ref _statusBusy, 1) == 1) return; // one check at a time; bursts are common
        Task.Run(() => { try { RecordPowerStatus(now); } finally { Volatile.Write(ref _statusBusy, 0); } });
    }

    /// <summary>
    /// Reads the battery; if the AC state differs from the last known one, records the switch at <paramref name="now"/>.
    /// The status API can trail the broadcast by a moment, so it re-reads up to <paramref name="retries"/> times.
    /// Returns true when a switch was recorded.
    /// </summary>
    internal bool RecordPowerStatus(DateTime now, int retries = 3, int delayMs = 700)
    {
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                var b = _readBattery();
                bool changed;
                lock (_gate)
                {
                    changed = _ac is bool prev && prev != b.OnAc;
                    if (changed || _ac is null) _ac = b.OnAc;
                }
                if (changed)
                {
                    if (b.Percent >= 0)
                    {
                        _db.InsertBattery(b with { Utc = now }, 0);
                        _db.InsertEvent(new PowerEvent(now, b.OnAc ? "ac_on" : "ac_off", b.Percent, null));
                    }
                    _log.LogInformation("{What} at {Percent}%", b.OnAc ? "Charger connected" : "Charger removed", b.Percent);
                    return true;
                }
                if (attempt >= retries) return false;
                Thread.Sleep(delayMs);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not record the power status change");
            return false;
        }
    }

    /// <summary>
    /// Called by the collector with each sample's AC state. Returns true when the collector should record the
    /// switch itself (it saw a change the power-status event has not already recorded).
    /// </summary>
    public bool ObserveAcFromSample(bool onAc)
    {
        lock (_gate)
        {
            bool record = _ac is bool prev && prev != onAc;
            _ac = onAc;
            return record;
        }
    }

    /// <summary>Console mode: listen with SystemEvents (it runs its own hidden message window).</summary>
    public void HookSystemEvents()
    {
        if (_hooked) return;
        _hooked = true;
        Active = true;
        _handler = (_, e) =>
        {
            if (e.Mode == PowerModes.Suspend) OnSuspend();
            else if (e.Mode == PowerModes.Resume) OnResume();
            else if (e.Mode == PowerModes.StatusChange) OnPowerStatusChange();
        };
        SystemEvents.PowerModeChanged += _handler;
    }

    public void Unhook()
    {
        if (_handler is not null) SystemEvents.PowerModeChanged -= _handler;
        _handler = null;
        _hooked = false;
    }

    /// <summary>Runs <c>powercfg /lastwake</c> with a 5 second limit and returns stdout, or null.</summary>
    internal static string? RunLastWake()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg.exe", "/lastwake")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return null;
            }
            return stdout.Wait(1000) ? stdout.Result : null;
        }
        catch { return null; }
    }
}
