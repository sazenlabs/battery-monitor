using System.Text.Json;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

internal sealed class FakeMeta : IMetaStore
{
    public readonly Dictionary<string, string> Values = new();
    public string? GetMeta(string key) => Values.GetValueOrDefault(key);
    public void SetMeta(string key, string? value) { if (value is null) Values.Remove(key); else Values[key] = value; }
}

internal sealed class FakePc : IProcessControl
{
    public readonly Dictionary<int, string> Live = new();
    public readonly List<int> Killed = new(), Suspended = new(), Resumed = new();
    public bool KillFails, ResumeFails;

    public string? ProtectedReason(int pid, string? name) => ProcessControl.ProtectedReason(pid, name);
    public ActionResultDto Kill(int pid) { if (KillFails) return new(false, "Windows refused: Access is denied."); Killed.Add(pid); return new(true, "ok"); }
    public ActionResultDto Suspend(int pid) { Suspended.Add(pid); return new(true, "ok"); }
    public ActionResultDto Resume(int pid) { if (ResumeFails) return new(false, "Windows refused: Access is denied."); Resumed.Add(pid); return new(true, "ok"); }
    public string? NameOf(int pid) => Live.GetValueOrDefault(pid);
}

internal sealed class FakePower : IPowerMode
{
    public Guid? Current = Guid.Empty; // "balanced"
    public readonly List<Guid> Sets = new();
    public Guid? GetOverlay() => Current;
    public bool SetOverlay(Guid overlay) { Sets.Add(overlay); Current = overlay; return true; }
}

internal sealed class FakeSummary : ISummarySource
{
    public readonly List<(DateTime From, DateTime To)> Calls = new();
    public DaySummary Result = new(3.5, 11.8, new() { ("Brave", 4100), ("Java", 2500), ("Teams", 900) });
    public DaySummary Summarize(DateTime fromUtc, DateTime toUtc) { Calls.Add((fromUtc, toUtc)); return Result; }
}

public sealed class Stage4EngineTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Min1 = TimeSpan.FromMinutes(1);

    private static BatterySample B(DateTime utc, int pct, bool ac = false) => new(utc, pct, ac, ac ? 20000 : -9000, null, null);

    private static ProcessSample P(DateTime utc, int pid, string name, double cpu = 0, double mwh = 0) =>
        new(utc, pid, 1, name, null, cpu, 0, 0, null, mwh);

    private static RulesConfig Cfg(Action<RulesConfig>? tweak = null)
    {
        var c = new RulesConfig { DailySummaryTime = "23:59" };
        tweak?.Invoke(c);
        return c;
    }

    private static RulesEngine Engine(RulesConfig cfg, FakePc? pc = null, FakeMeta? meta = null, FakeSummary? sum = null,
        TimeSpan? interval = null, TimeZoneInfo? tz = null) =>
        new(cfg, interval ?? Min1, pc ?? new FakePc(), meta ?? new FakeMeta(), sum ?? new FakeSummary(), tz ?? TimeZoneInfo.Utc);

    // ---- drain ----

    [Fact]
    public void Drain_needs_ten_minutes_then_fires_once_per_cooldown_and_names_top_three()
    {
        var e = Engine(Cfg());
        var fired = new List<(int Minute, AlertDto Alert)>();
        for (int m = 0; m <= 45; m++)
        {
            var t = T0.AddMinutes(m);
            var procs = new[]
            {
                P(t, 100, "a.exe", 10, 10), P(t, 101, "b.exe", 5, 5), P(t, 102, "c.exe", 3, 3), P(t, 103, "d.exe", 1, 1),
            };
            // 1% every 3 minutes = 20%/h
            foreach (var a in e.Evaluate(t, B(t, 80 - m / 3), procs).Where(a => a.Kind == "drain"))
                fired.Add((m, a));
        }

        Assert.Equal(2, fired.Count);
        Assert.Equal(10, fired[0].Minute);          // not before 10 minutes of samples
        Assert.Equal(40, fired[1].Minute);          // 30 minute cooldown
        var msg = fired[0].Alert.Message;
        Assert.Contains("a.exe", msg);
        Assert.Contains("b.exe", msg);
        Assert.Contains("c.exe", msg);
        Assert.DoesNotContain("d.exe", msg);
        Assert.True(msg.IndexOf("a.exe") < msg.IndexOf("b.exe"));
    }

    [Fact]
    public void Slow_drain_and_ac_never_alert()
    {
        var e = Engine(Cfg());
        for (int m = 0; m <= 40; m++)
        {
            var t = T0.AddMinutes(m);
            Assert.DoesNotContain(e.Evaluate(t, B(t, 80 - m / 10), []), a => a.Kind == "drain"); // 6%/h
        }
        var e2 = Engine(Cfg());
        for (int m = 0; m <= 40; m++)
        {
            var t = T0.AddMinutes(m);
            Assert.DoesNotContain(e2.Evaluate(t, B(t, 80 - m / 3, ac: true), []), a => a.Kind == "drain");
        }
    }

    [Fact]
    public void Drain_window_resets_after_a_gap()
    {
        var e = Engine(Cfg());
        for (int m = 0; m < 6; m++) { var t = T0.AddMinutes(m); e.Evaluate(t, B(t, 80 - m), []); }
        // the laptop slept for 7 minutes, then the next samples would span 11 minutes if the gap were counted
        var after = T0.AddMinutes(12);
        Assert.Empty(e.Evaluate(after, B(after, 60), []));
        Assert.Empty(e.Evaluate(after.AddMinutes(1), B(after.AddMinutes(1), 59), []));
    }

    // ---- 80% / 20% ----

    [Fact]
    public void Charge_high_fires_once_per_charge_session()
    {
        var e = Engine(Cfg());
        int fires = 0, step = 0;
        void Feed(int pct, bool ac) { var t = T0.AddMinutes(step++); fires += e.Evaluate(t, B(t, pct, ac), []).Count(a => a.Kind == "charge_high"); }

        foreach (var p in new[] { 78, 79, 80, 81, 80, 79, 80, 81 }) Feed(p, true);
        Assert.Equal(1, fires);              // wobbling around 80 does not repeat it
        Feed(75, false);                     // unplugged: a new session starts
        Feed(79, true); Feed(80, true);
        Assert.Equal(2, fires);
    }

    [Fact]
    public void Charge_high_does_not_fire_when_already_above_on_the_first_tick()
    {
        var e = Engine(Cfg());
        var t = T0;
        Assert.DoesNotContain(e.Evaluate(t, B(t, 90, true), []), a => a.Kind == "charge_high");
        t = T0.AddMinutes(1);
        Assert.DoesNotContain(e.Evaluate(t, B(t, 91, true), []), a => a.Kind == "charge_high");
    }

    [Fact]
    public void Battery_low_fires_once_per_discharge()
    {
        var e = Engine(Cfg());
        int fires = 0, step = 0;
        void Feed(int pct, bool ac) { var t = T0.AddMinutes(step++); fires += e.Evaluate(t, B(t, pct, ac), []).Count(a => a.Kind == "battery_low"); }

        foreach (var p in new[] { 22, 21, 20, 19, 20, 19, 18 }) Feed(p, false);
        Assert.Equal(1, fires);
        Feed(30, true);                      // charged, discharge ends
        foreach (var p in new[] { 22, 21, 20, 19 }) Feed(p, false);
        Assert.Equal(2, fires);
    }

    // ---- auto-kill ----

    private static RulesConfig KillCfg(string name, bool onBatteryOnly = true) => Cfg(c =>
        c.AutoKill.Add(new AutoKillRule { Name = name, CpuPercent = 50, Minutes = 1, OnBatteryOnly = onBatteryOnly }));

    [Fact]
    public void Autokill_only_acts_on_listed_names_never_on_the_first_tick_and_once()
    {
        var pc = new FakePc();
        var e = Engine(KillCfg("java.exe"), pc, interval: TimeSpan.FromSeconds(30));
        var alerts = new List<AlertDto>();
        for (int i = 0; i <= 8; i++)
        {
            var t = T0.AddSeconds(30 * i);
            var procs = new[] { P(t, 10, "java.exe", 80), P(t, 11, "notepad.exe", 99), P(t, 12, "Java.exe", 5) };
            alerts.AddRange(e.Evaluate(t, B(t, 70), procs));
            if (i <= 2) Assert.Empty(pc.Killed); // first tick is a baseline; the window is not full yet
        }

        Assert.Equal(new[] { 10 }, pc.Killed);   // not notepad (not listed), not pid 12 (low CPU)
        var kill = Assert.Single(alerts, a => a.Kind == "autokill");
        Assert.Equal(10, kill.Pid);
        Assert.StartsWith("Stopped java.exe", kill.Message);
    }

    [Fact]
    public void Autokill_never_touches_protected_processes_even_if_listed()
    {
        var pc = new FakePc();
        // Bypasses validation on purpose: the engine must still refuse.
        var e = Engine(KillCfg("explorer.exe"), pc, interval: TimeSpan.FromSeconds(30));
        for (int i = 0; i <= 8; i++)
        {
            var t = T0.AddSeconds(30 * i);
            e.Evaluate(t, B(t, 70), [P(t, 500, "explorer.exe", 99), P(t, 4, "System", 99)]);
        }
        Assert.Empty(pc.Killed);
    }

    [Fact]
    public void Autokill_on_battery_only_waits_for_battery_and_reports_failure()
    {
        var pc = new FakePc { KillFails = true };
        var e = Engine(KillCfg("java.exe"), pc, interval: TimeSpan.FromSeconds(30));
        var alerts = new List<AlertDto>();
        for (int i = 0; i <= 8; i++)
        {
            var t = T0.AddSeconds(30 * i);
            alerts.AddRange(e.Evaluate(t, B(t, 70, ac: true), [P(t, 10, "java.exe", 80)]));
        }
        Assert.DoesNotContain(alerts, a => a.Kind == "autokill"); // on AC, rule is battery-only

        for (int i = 9; i <= 20; i++)
        {
            var t = T0.AddSeconds(30 * i);
            alerts.AddRange(e.Evaluate(t, B(t, 70), [P(t, 10, "java.exe", 80)]));
        }
        var a1 = Assert.Single(alerts, a => a.Kind == "autokill");
        Assert.StartsWith("Could not stop java.exe", a1.Message);
        Assert.Empty(pc.Killed);
    }

    [Fact]
    public void Stuck_rule_is_fed_by_config()
    {
        var e = Engine(Cfg(c => { c.StuckCpuPercent = 40; c.StuckMinutes = 2; }), interval: TimeSpan.FromSeconds(30));
        var kinds = new List<string>();
        for (int i = 0; i <= 10; i++)
        {
            var t = T0.AddSeconds(30 * i);
            kinds.AddRange(e.Evaluate(t, B(t, 70, true), [P(t, 10, "hot.exe", 60), P(t, 11, "warm.exe", 20)])
                .Where(a => a.Kind == "stuck").Select(a => a.Name));
        }
        Assert.Equal(new[] { "hot.exe" }, kinds);
    }

    // ---- summary ----

    [Fact]
    public void Summary_fires_once_per_local_day_at_the_set_time()
    {
        var meta = new FakeMeta();
        var sum = new FakeSummary();
        var e = Engine(Cfg(c => c.DailySummaryTime = "21:00"), meta: meta, sum: sum);
        var day = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        int Count(DateTime t) => e.Evaluate(t, B(t, 70), []).Count(a => a.Kind == "summary");

        Assert.Equal(0, Count(day.AddHours(20).AddMinutes(59)));
        Assert.Equal(1, Count(day.AddHours(21)));
        Assert.Equal(0, Count(day.AddHours(21).AddMinutes(1)));
        Assert.Equal(0, Count(day.AddHours(23)));
        Assert.Equal(1, Count(day.AddDays(1).AddHours(21).AddMinutes(5)));
        Assert.Equal(2, sum.Calls.Count);
        Assert.Equal(day, sum.Calls[0].From);
    }

    [Fact]
    public void Summary_late_start_sends_once_and_a_restart_does_not_repeat_it()
    {
        var meta = new FakeMeta();
        var sum = new FakeSummary();
        var late = new DateTime(2026, 12, 2, 22, 30, 0, DateTimeKind.Utc);

        var e1 = Engine(Cfg(c => c.DailySummaryTime = "21:00"), meta: meta, sum: sum);
        var first = e1.Evaluate(late, B(late, 70), []);
        var alert = Assert.Single(first, a => a.Kind == "summary");
        Assert.Contains("3.5 h awake on battery", alert.Message);
        Assert.Contains("11.8%/h", alert.Message);
        Assert.Contains("Brave 4.1 Wh", alert.Message);

        var e2 = Engine(Cfg(c => c.DailySummaryTime = "21:00"), meta: meta, sum: sum); // service restarted
        Assert.DoesNotContain(e2.Evaluate(late.AddMinutes(5), B(late, 70), []), a => a.Kind == "summary");
    }

    [Fact]
    public void Summary_uses_the_local_day()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        var sum = new FakeSummary();
        var e = Engine(Cfg(c => c.DailySummaryTime = "21:00"), sum: sum, tz: tz);
        var t = new DateTime(2026, 12, 2, 19, 30, 0, DateTimeKind.Utc); // 21:30 local
        Assert.Single(e.Evaluate(t, B(t, 70), []), a => a.Kind == "summary");
        Assert.Equal(new DateTime(2026, 12, 1, 22, 0, 0, DateTimeKind.Utc), sum.Calls[0].From); // local midnight
    }
}

public sealed class Stage4SaverTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    private static ProcessSample P(int pid, string name) => new(T0, pid, 1, name, null, 1, 0, 0, null, 0);

    private static RulesConfig Cfg(bool enabled = true, bool mode = true, params string[] suspend) => new()
    {
        BatterySaver = new BatterySaverConfig { Enabled = enabled, SwitchPowerMode = mode, Suspend = suspend.ToList() }
    };

    [Fact]
    public void Unplug_suspends_listed_running_processes_and_ac_resumes_exactly_those()
    {
        var pc = new FakePc();
        pc.Live[20] = "Teams"; pc.Live[21] = "Teams";
        var power = new FakePower { Current = Guid.Parse("00000000-0000-0000-0000-000000000000") };
        var meta = new FakeMeta();
        var saver = new BatterySaver(pc, power, meta);
        var procs = new[] { P(20, "Teams.exe"), P(21, "teams.exe"), P(22, "notepad.exe"), P(23, "explorer.exe") };
        var cfg = Cfg(true, true, "teams", "explorer.exe");

        Assert.Null(saver.Update(T0, null, false, cfg, procs));                 // first tick on battery: not an unplug
        Assert.Null(saver.Update(T0, true, true, cfg, procs));                  // still on AC
        var on = saver.Update(T0.AddMinutes(1), true, false, cfg, procs);
        Assert.NotNull(on);
        Assert.Equal("saver", on!.Kind);
        Assert.Equal(new[] { 20, 21 }, pc.Suspended);                          // not notepad, never explorer
        Assert.Equal(new[] { BatterySaver.BestEfficiency }, power.Sets);
        Assert.True(saver.State().Active);

        // A fresh instance (service restarted) still knows what to undo.
        var restarted = new BatterySaver(pc, power, meta);
        Assert.True(restarted.State().Active);
        Assert.Equal(new[] { 20, 21 }, restarted.State().Suspended.Select(s => s.Pid).ToArray());

        var off = restarted.Update(T0.AddMinutes(30), null, true, cfg, []);     // first tick after restart, on AC
        Assert.NotNull(off);
        Assert.Equal(new[] { 20, 21 }, pc.Resumed);
        Assert.Equal(Guid.Empty, power.Current);                                // previous mode restored
        Assert.False(restarted.State().Active);
        Assert.False(meta.Values.ContainsKey(BatterySaver.MetaKey));
    }

    [Fact]
    public void A_failed_resume_stays_recorded_and_is_retried_until_it_works()
    {
        var pc = new FakePc();
        pc.Live[20] = "Teams";
        var meta = new FakeMeta();
        var saver = new BatterySaver(pc, new FakePower(), meta);
        var cfg = Cfg(true, false, "teams");
        saver.Update(T0, true, false, cfg, new[] { P(20, "Teams.exe") });
        Assert.True(saver.State().Active);

        pc.ResumeFails = true;
        var first = saver.Update(T0.AddMinutes(5), false, true, cfg, []);
        Assert.NotNull(first);                                                  // the first failure is reported
        Assert.True(saver.State().Active);                                      // and kept, not forgotten
        Assert.Null(saver.Update(T0.AddMinutes(6), true, true, cfg, []));       // a retry that fails again stays quiet

        pc.ResumeFails = false;
        var done = saver.Update(T0.AddMinutes(7), true, true, cfg, []);
        Assert.NotNull(done);
        Assert.Equal(new[] { 20 }, pc.Resumed);
        Assert.False(saver.State().Active);
        Assert.False(meta.Values.ContainsKey(BatterySaver.MetaKey));
    }

    [Fact]
    public void A_resume_that_never_works_is_given_up_after_the_limit()
    {
        var pc = new FakePc { ResumeFails = true };
        pc.Live[20] = "Teams";
        var saver = new BatterySaver(pc, new FakePower(), new FakeMeta());
        var cfg = Cfg(true, false, "teams");
        saver.Update(T0, true, false, cfg, new[] { P(20, "Teams.exe") });
        AlertDto? last = null;
        for (int i = 0; i < BatterySaver.MaxUndoTries; i++) last = saver.Update(T0.AddMinutes(1 + i), true, true, cfg, []) ?? last;
        Assert.False(saver.State().Active);
        Assert.Contains("gave up", last!.Message);
    }

    [Fact]
    public void Rules_saved_by_one_user_do_not_suspend_another_users_process()
    {
        var pc = new FakePc();
        pc.Live[20] = "Teams"; pc.Live[30] = "Teams";
        var owners = new Dictionary<int, string?> { [20] = "S-me", [30] = "S-other" };
        var saver = new BatterySaver(pc, new FakePower(), new FakeMeta(), scope: new BatteryMonitor.Service.RuleScope(p => owners[p], () => "S-me"));
        var cfg = Cfg(true, false, "teams");
        cfg.ActsForSid = "S-me";
        saver.Update(T0, true, false, cfg, new[] { P(20, "Teams.exe"), P(30, "Teams.exe") });
        Assert.Equal(new[] { 20 }, pc.Suspended);
    }

    [Fact]
    public void Stop_resumes_everything_and_a_reused_pid_is_left_alone()
    {
        var pc = new FakePc();
        pc.Live[20] = "Teams"; pc.Live[21] = "Teams";
        var saver = new BatterySaver(pc, new FakePower(), new FakeMeta());
        saver.Update(T0, true, false, Cfg(true, false, "Teams"), [P(20, "Teams.exe"), P(21, "Teams.exe")]);
        pc.Live[21] = "something-else"; // pid 21 was reused by another program

        Assert.NotNull(saver.Stop(T0.AddHours(1)));
        Assert.Equal(new[] { 20 }, pc.Resumed);
        Assert.False(saver.State().Active);
        Assert.Null(saver.Stop(T0.AddHours(2))); // nothing left to undo
    }

    [Fact]
    public void Disabled_saver_does_nothing_and_turning_it_off_while_active_restores()
    {
        var pc = new FakePc();
        pc.Live[20] = "Teams";
        var power = new FakePower();
        var saver = new BatterySaver(pc, power, new FakeMeta());
        var procs = new[] { P(20, "Teams.exe") };

        Assert.Null(saver.Update(T0, true, false, Cfg(false, true, "Teams"), procs));
        Assert.Empty(pc.Suspended);
        Assert.Empty(power.Sets);

        Assert.NotNull(saver.Update(T0.AddMinutes(1), true, false, Cfg(true, true, "Teams"), procs));
        Assert.NotNull(saver.Update(T0.AddMinutes(2), false, false, Cfg(false, true, "Teams"), procs)); // switched off while unplugged
        Assert.Equal(new[] { 20 }, pc.Resumed);
        Assert.Equal(Guid.Empty, power.Current);
    }
}

public sealed class Stage4LastWakeTests
{
    [Fact]
    public void No_wake_source_is_unexpected_and_empty()
    {
        var w = LastWake.Parse("Wake History Count - 1\nWake History [0]\n  Wake Source Count - 0\n");
        Assert.Equal("none", w.Kind);
        Assert.True(w.Unexpected);
        Assert.Equal("Woke by an unknown source", w.Detail);
        Assert.True(LastWake.Parse("").Unexpected);
        Assert.True(LastWake.Parse(null).Unexpected);
    }

    [Fact]
    public void Keyboard_device_is_expected()
    {
        var w = LastWake.Parse("""
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Device
                Instance Path: ACPI\PNP0303\2&daba3ff&0
                Friendly Name: HID Keyboard Device
                Description: HID Keyboard Device
                Manufacturer: (Standard keyboards)
            """);
        Assert.Equal("device", w.Kind);
        Assert.Equal("HID Keyboard Device", w.Description);
        Assert.False(w.Unexpected);
        Assert.Equal("Woke by HID Keyboard Device", w.Detail);
    }

    [Fact]
    public void Wake_timer_is_unexpected()
    {
        var w = LastWake.Parse("""
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Wake Timer
                Owner: [SERVICE] \Device\HarddiskVolume3\Windows\System32\svchost.exe (Schedule)
                Owner Supplied Reason: Windows will execute 'NT TASK\Microsoft\Windows\UpdateOrchestrator\Reboot' scheduled task that requested waking the computer.
            """);
        Assert.Equal("timer", w.Kind);
        Assert.True(w.Unexpected);
        Assert.Contains("wake timer", w.Description);
        Assert.Contains("svchost.exe (Schedule)", w.Description);
    }

    [Fact]
    public void Power_button_is_expected()
    {
        var w = LastWake.Parse("""
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Fixed Feature
                Description: Power Button
            """);
        Assert.Equal("power_button", w.Kind);
        Assert.False(w.Unexpected);
        Assert.Equal("Power Button", w.Description);
    }

    [Fact]
    public void Power_button_on_a_bare_line_is_named()
    {
        // Real output on this laptop (2026-12-03): the source name has no "Description:" key.
        var w = LastWake.Parse("""
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Fixed Feature
                Power Button
            """);
        Assert.Equal("power_button", w.Kind);
        Assert.False(w.Unexpected);
        Assert.Equal("Woke by Power Button", w.Detail);
    }

    [Fact]
    public void Network_adapter_is_unexpected()
    {
        var w = LastWake.Parse("""
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Device
                Instance Path: PCI\VEN_8086&DEV_2723\3&11583659&0&A3
                Friendly Name: Intel(R) Wi-Fi 6 AX201 160MHz
                Description: Intel(R) Wi-Fi 6 AX201 160MHz
            """);
        Assert.Equal("network", w.Kind);
        Assert.True(w.Unexpected);
    }
}

public sealed class Stage4ConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-s4-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        ProcessControl.SetExtraProtected([]);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Defaults_are_as_specified_and_valid()
    {
        var d = RulesConfig.Defaults();
        Assert.Equal(15, d.DrainAlertPctPerHour);
        Assert.Equal(80, d.HighChargePct);
        Assert.Equal(20, d.LowBatteryPct);
        Assert.Equal("21:00", d.DailySummaryTime);
        Assert.True(d.AlertOnUnexpectedWake);
        Assert.Equal(15, d.StuckCpuPercent);
        Assert.Equal(5, d.StuckMinutes);
        Assert.Empty(d.AutoKill);
        Assert.False(d.BatterySaver.Enabled);
        Assert.True(d.BatterySaver.SwitchPowerMode);
        Assert.Empty(d.BatterySaver.Suspend);
        Assert.Equal(["claude.exe", "rclone.exe"], d.ExtraProtected);
        Assert.Empty(d.Validate().Errors);
    }

    [Fact]
    public void Numbers_are_clamped_and_a_bad_time_is_an_error()
    {
        var (c, errors) = new RulesConfig
        {
            DrainAlertPctPerHour = 900, HighChargePct = 10, LowBatteryPct = 99, StuckCpuPercent = 0, StuckMinutes = 99999,
            DailySummaryTime = "9:5",
        }.Validate();
        Assert.Equal(100, c.DrainAlertPctPerHour);
        Assert.Equal(50, c.HighChargePct);
        Assert.Equal(50, c.LowBatteryPct);
        Assert.Equal(1, c.StuckCpuPercent);
        Assert.Equal(240, c.StuckMinutes);
        var e = Assert.Single(errors);
        Assert.Equal("dailySummaryTime", e.Field);

        Assert.Equal("07:05", new RulesConfig { DailySummaryTime = "7:05" }.Validate().Config.DailySummaryTime);
    }

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData("Explorer")]
    [InlineData("dwm.exe")]
    [InlineData("svchost")]
    [InlineData("BatteryMonitor.Service.exe")]
    public void Protected_names_are_refused_for_autokill_and_suspend(string name)
    {
        var cfg = new RulesConfig();
        cfg.AutoKill.Add(new AutoKillRule { Name = name });
        cfg.BatterySaver.Suspend.Add(name);
        var errors = cfg.Validate().Errors;
        Assert.Contains(errors, e => e.Field == "autoKill.0.name" && e.Message.Contains("protected"));
        Assert.Contains(errors, e => e.Field == "batterySaver.suspend.0" && e.Message.Contains("protected"));
    }

    [Fact]
    public void Names_are_checked_for_shape_and_duplicates_and_extras_protect_too()
    {
        var cfg = new RulesConfig { ExtraProtected = { "zz-keepme.exe" } };
        cfg.AutoKill.Add(new AutoKillRule { Name = "" });
        cfg.AutoKill.Add(new AutoKillRule { Name = "C:\\x\\a.exe" });
        cfg.AutoKill.Add(new AutoKillRule { Name = "java.exe" });
        cfg.AutoKill.Add(new AutoKillRule { Name = "JAVA" });
        cfg.AutoKill.Add(new AutoKillRule { Name = "ZZ-KeepMe" });
        var fields = cfg.Validate().Errors.Select(e => e.Field).ToHashSet();
        Assert.Contains("autoKill.0.name", fields);
        Assert.Contains("autoKill.1.name", fields);
        Assert.DoesNotContain("autoKill.2.name", fields);
        Assert.Contains("autoKill.3.name", fields);   // duplicate of java.exe
        Assert.Contains("autoKill.4.name", fields);   // on the user's extra protected list
    }

    [Fact]
    public void Store_creates_defaults_roundtrips_and_applies_extra_protected()
    {
        var path = Path.Combine(_dir, "rules.json");
        var store = new RulesStore(path);
        Assert.True(File.Exists(path));
        Assert.Equal(15, store.Get().DrainAlertPctPerHour);

        var cfg = store.Get();
        cfg.DrainAlertPctPerHour = 22;
        cfg.AutoKill.Add(new AutoKillRule { Name = "java.exe", CpuPercent = 60, Minutes = 10, OnBatteryOnly = false });
        cfg.BatterySaver = new BatterySaverConfig { Enabled = true, SwitchPowerMode = false, Suspend = { "Teams.exe" } };
        cfg.ExtraProtected.Add("zz-protect-me.exe");
        int v = store.Version;
        var (ok, errors, saved) = store.Set(cfg);
        Assert.True(ok);
        Assert.Empty(errors);
        Assert.True(store.Version > v);
        Assert.Equal(22, saved.DrainAlertPctPerHour);
        Assert.NotNull(ProcessControl.ProtectedReason(4321, "zz-protect-me"));
        Assert.False(File.Exists(path + ".tmp"));

        var again = new RulesStore(path).Get();
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(again));
        Assert.Equal("java.exe", again.AutoKill[0].Name);
        Assert.False(again.AutoKill[0].OnBatteryOnly);
        Assert.False(again.BatterySaver.SwitchPowerMode);
        Assert.Contains("\"drainAlertPctPerHour\": 22", File.ReadAllText(path));
    }

    [Fact]
    public void Invalid_set_changes_nothing_and_extra_protected_cannot_remove_the_built_in_list()
    {
        var path = Path.Combine(_dir, "rules.json");
        var store = new RulesStore(path);
        var before = File.ReadAllText(path);

        var cfg = store.Get();
        cfg.AutoKill.Add(new AutoKillRule { Name = "explorer.exe" });
        var (ok, errors, current) = store.Set(cfg);
        Assert.False(ok);
        Assert.NotEmpty(errors);
        Assert.Empty(current.AutoKill);
        Assert.Equal(before, File.ReadAllText(path));

        store.Set(new RulesConfig()); // an empty extra list
        Assert.NotNull(ProcessControl.ProtectedReason(4321, "explorer"));
        Assert.Contains("explorer", ProcessControl.BuiltInProtected);
    }

    [Fact]
    public void Corrupt_file_is_set_aside_and_defaults_are_used()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "rules.json");
        File.WriteAllText(path, "{ not json");
        var store = new RulesStore(path);
        Assert.Equal(15, store.Get().DrainAlertPctPerHour);
        Assert.True(File.Exists(path + ".bad"));
    }

    [Fact]
    public async Task Pipe_rules_get_and_set()
    {
        var path = Path.Combine(_dir, "rules.json");
        var store = new RulesStore(path);
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var saver = new BatterySaver(new FakePc(), new FakePower(), db);
        var config = new ConfigurationBuilder().Build();
        using var server = new PipeServer(new LiveState(), db, config, NullLogger<PipeServer>.Instance, store, saver);

        var got = JsonSerializer.Deserialize<RulesGetDto>(server.Handle("{\"op\":\"rules_get\"}"), PipeProtocol.Json)!;
        Assert.Equal(15, got.Config.DrainAlertPctPerHour);
        Assert.False(got.Saver.Active);
        Assert.Contains("explorer", got.BuiltInProtected);

        got.Config.DrainAlertPctPerHour = 18;
        var req = JsonSerializer.Serialize(new PipeRequest("rules_set", Rules: got.Config), PipeProtocol.Json);
        var set = JsonSerializer.Deserialize<RulesSetDto>(server.Handle(req), PipeProtocol.Json)!;
        Assert.True(set.Ok);
        Assert.Equal(18, store.Get().DrainAlertPctPerHour);

        got.Config.AutoKill.Add(new AutoKillRule { Name = "claude.exe" });
        req = JsonSerializer.Serialize(new PipeRequest("rules_set", Rules: got.Config), PipeProtocol.Json);
        var bad = JsonSerializer.Deserialize<RulesSetDto>(server.Handle(req), PipeProtocol.Json)!;
        Assert.False(bad.Ok);
        Assert.Equal("autoKill.0.name", bad.Errors[0].Field);
        Assert.Empty(store.Get().AutoKill);
        await Task.CompletedTask;
    }
}

public sealed class Stage4PowerAndDbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-s4p-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        ProcessControl.SetExtraProtected([]);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private PowerEvents Make(Db db, RulesStore rules, Queue<int> percents, string? wake) =>
        new(db, rules, NullLogger<PowerEvents>.Instance,
            () => new BatterySample(DateTime.UtcNow, percents.Dequeue(), false, null, null, null), () => wake,
            hibernatedAt: (_, _) => null) { ScreenWait = TimeSpan.Zero };

    [Fact]
    public void Real_sleep_and_resume_are_stored_with_percent_and_wake_source()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        var pe = Make(db, rules, new Queue<int>([60, 56]), "Wake Source [0]\n Type: Device\n Friendly Name: HID Keyboard Device\n");

        pe.OnSuspend(T0);
        pe.RecordResume(T0.AddHours(8));

        var s = Assert.Single(db.SleepSessions(T0.AddMinutes(-1), T0.AddDays(1)));
        Assert.Equal(60, s.PercentAtSleep);
        Assert.Equal(56, s.PercentAtResume);
        Assert.Equal(4, s.PercentLost);
        Assert.Equal("Woke by HID Keyboard Device", s.Detail);
        Assert.Empty(db.AlertsSince(T0.AddDays(-1)));
    }

    [Fact]
    public void Unexpected_wake_alerts_only_when_enabled()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        const string timer = "Wake Source [0]\n Type: Wake Timer\n Owner: [SERVICE] \\Device\\x\\svchost.exe (Schedule)\n";

        Make(db, rules, new Queue<int>([50, 49]), timer).RecordResume(T0);
        var a = Assert.Single(db.AlertsSince(T0.AddDays(-1)));
        Assert.Equal("unexpected_wake", a.Kind);
        Assert.Contains("wake timer", a.Message);

        var cfg = rules.Get();
        cfg.AlertOnUnexpectedWake = false;
        Assert.True(rules.Set(cfg).Ok);
        Make(db, rules, new Queue<int>([50, 49]), null).RecordResume(T0.AddHours(1));
        Assert.Single(db.AlertsSince(T0.AddDays(-1)));
    }

    private static PowerEvents MakeAc(Db db, RulesStore rules, Queue<(int Pct, bool Ac)> reads) =>
        new(db, rules, NullLogger<PowerEvents>.Instance,
            () => { var r = reads.Count > 1 ? reads.Dequeue() : reads.Peek(); return new BatterySample(DateTime.UtcNow, r.Pct, r.Ac, null, null, null); },
            () => null);

    private static List<(string Utc, string Kind, int Pct)> AcEvents(Db db)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.FilePath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT utc, kind, percent FROM power_events WHERE kind IN ('ac_on','ac_off') ORDER BY utc;";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, int)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    [Fact]
    public void Power_status_event_records_the_switch_at_the_exact_moment_once()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        // On AC at start (first sample), then the charger is removed.
        var pe = MakeAc(db, rules, new Queue<(int, bool)>([(89, false)]));
        Assert.False(pe.ObserveAcFromSample(true));              // first sample: just learns the state

        var unplug = T0.AddSeconds(17);
        Assert.True(pe.RecordPowerStatus(unplug, retries: 0));   // event: recorded at the exact second
        Assert.False(pe.ObserveAcFromSample(false));             // next sample sees battery: no duplicate

        var e = Assert.Single(AcEvents(db));
        Assert.Equal("ac_off", e.Kind);
        Assert.Equal(89, e.Pct);
        Assert.StartsWith("2026-12-02T08:00:17", e.Utc);
        // A battery row at the same moment, so charging sessions and the chart start there too.
        Assert.Contains(db.ChargeRows(T0, T0.AddMinutes(1)), r => r.Utc == unplug && !r.OnAc);
    }

    [Fact]
    public void Status_event_without_a_switch_records_nothing_and_the_sample_is_the_fallback()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        var pe = MakeAc(db, rules, new Queue<(int, bool)>([(70, true)]));
        pe.ObserveAcFromSample(true);
        Assert.False(pe.RecordPowerStatus(T0, retries: 1, delayMs: 1)); // percent tick, still on AC
        Assert.Empty(AcEvents(db));
        Assert.True(pe.ObserveAcFromSample(false));                    // event missed: the sample records it
    }

    [Fact]
    public void Status_api_lagging_the_broadcast_is_retried()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        var pe = MakeAc(db, rules, new Queue<(int, bool)>([(40, false), (40, true)]));
        pe.ObserveAcFromSample(false);
        Assert.True(pe.RecordPowerStatus(T0, retries: 3, delayMs: 1));
        Assert.Equal("ac_on", Assert.Single(AcEvents(db)).Kind);
    }

    [Fact]
    public void Resume_seen_since_marks_real_events_so_the_gap_heuristic_can_stand_down()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var rules = new RulesStore(Path.Combine(_dir, "rules.json"));
        var pe = Make(db, rules, new Queue<int>([50]), "");
        Assert.False(pe.ResumeSeenSince(T0));
        pe.OnResume(T0.AddMinutes(5));
        Assert.True(pe.ResumeSeenSince(T0));
        Assert.False(pe.ResumeSeenSince(T0.AddMinutes(6)));
    }

    [Fact]
    public void Meta_roundtrip_and_drain_stats()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        Assert.Null(db.GetMeta("k"));
        db.SetMeta("k", "v1");
        db.SetMeta("k", "v2");
        Assert.Equal("v2", db.GetMeta("k"));
        db.SetMeta("k", null);
        Assert.Null(db.GetMeta("k"));

        // 60 minutes on battery losing 12%, then 10 minutes on AC (not counted), then a 30 minute gap (not counted)
        for (int m = 0; m <= 60; m += 5)
            db.InsertBattery(new BatterySample(T0.AddMinutes(m), 80 - m / 5, false, -9000, null, null), 0);
        for (int m = 65; m <= 75; m += 5)
            db.InsertBattery(new BatterySample(T0.AddMinutes(m), 70, true, 20000, null, null), 0);
        db.InsertBattery(new BatterySample(T0.AddMinutes(105), 40, false, -9000, null, null), 0);
        var (hours, dropped) = db.DrainStats(T0, T0.AddHours(3));
        Assert.Equal(1.0, hours, 3);
        Assert.Equal(12, dropped);
    }

    [Fact]
    public void Alert_titles_fit_each_kind()
    {
        string T(string kind, string name, string msg) => TrayText.AlertTitle(new AlertDto(T0, kind, 0, name, msg));
        Assert.Equal("Battery draining fast", T("drain", "Battery", "x"));
        Assert.Equal("Charged to 80%", T("charge_high", "Battery", "Charged to 80% (alert at 80%)."));
        Assert.Equal("Battery low", T("battery_low", "Battery", "x"));
        Assert.Equal("Auto-killed java.exe", T("autokill", "java.exe", "Stopped java.exe (PID 1)"));
        Assert.Equal("Battery saver on", T("saver", "Battery saver", "Battery saver on: suspended Teams."));
        Assert.Equal("Battery saver off", T("saver", "Battery saver", "Battery saver off (AC power is back): resumed Teams."));
        Assert.Equal("Unexpected wake", T("unexpected_wake", "x", "x"));
        Assert.Equal("Today's battery summary", T("summary", "Battery", "x"));
        Assert.Equal("find.exe may be stuck", T("stuck", "find.exe", "x"));
    }
}
