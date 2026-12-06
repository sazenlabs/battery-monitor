using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class ChargeSpeedTests
{
    private static readonly DateTime T0 = new(2026, 12, 6, 6, 0, 0, DateTimeKind.Utc);
    private const int Full = 56_420;

    private static SpeedPoint P(int sec, int pct, bool ac, int? rate, int? rem) => new(T0.AddSeconds(sec), pct, ac, rate, rem);
    private static ChargeRow R(int min, int pct, bool ac, int? rate) => new(T0.AddMinutes(min), pct, ac, rate);

    [Fact]
    public void Charging_speed_is_the_measured_energy_change_with_time_to_the_limit()
    {
        // 37 W for 5 minutes = 3,083 mWh; the instant rate jumps around.
        var pts = Enumerable.Range(0, 11).Select(i => P(i * 30, 20, true, i % 2 == 0 ? 30_000 : 44_000, 11_000 + (int)(37_000 * i * 30 / 3600.0))).ToList();
        var s = ChargeSpeed.Live(pts, Full, 90);
        Assert.Equal("charging", s.State);
        Assert.InRange(s.SpeedMw!.Value, 36_900, 37_100);
        Assert.InRange(s.PctPerHour!.Value, 65, 66);
        Assert.Equal(90, s.TargetPct);
        // (0.9 × 56,420 − 14,083) / 37,000 × 60 ≈ 59.5 min
        Assert.InRange(s.MinutesToTarget!.Value, 58, 61);
    }

    [Fact]
    public void Under_two_minutes_uses_the_reported_rate_and_charges_to_100_without_a_limit()
    {
        var s = ChargeSpeed.Live([P(0, 50, false, -9_000, 28_000), P(30, 50, true, 25_000, 28_100)], Full, null);
        Assert.Equal("charging", s.State);
        Assert.Equal(25_000, s.SpeedMw);
        Assert.Equal(100, s.TargetPct);
    }

    [Fact]
    public void Paused_on_the_charger_below_full_is_held_and_at_full_is_full()
    {
        var held = Enumerable.Range(0, 6).Select(i => P(i * 30, 89, true, 0, 50_200 - i)).ToList();
        var s = ChargeSpeed.Live(held, Full, 90);
        Assert.Equal("held", s.State);
        Assert.Equal(0, s.SpeedMw);
        Assert.Null(s.MinutesToTarget);
        Assert.Equal("full", ChargeSpeed.Live([P(0, 100, true, 0, Full)], Full, null).State);
    }

    [Fact]
    public void On_the_charger_but_dropping_is_a_weak_charger()
    {
        var pts = Enumerable.Range(0, 6).Select(i => P(i * 30, 40, true, -8_000, 22_000 - i * 67)).ToList();
        Assert.Equal("weak_charger", ChargeSpeed.Live(pts, Full, 90).State);
    }

    [Fact]
    public void Discharging_ignores_the_charger_run_before_the_unplug()
    {
        var pts = new List<SpeedPoint> { P(0, 60, true, 30_000, 34_000), P(30, 60, true, 30_000, 34_250) };
        pts.AddRange(Enumerable.Range(2, 8).Select(i => P(i * 30, 60, false, -12_000, 34_250 - (i - 2) * 100)));
        var s = ChargeSpeed.Live(pts, Full, 90);
        Assert.Equal("discharging", s.State);
        Assert.InRange(s.SpeedMw!.Value, -12_100, -11_900);
        Assert.True(s.PctPerHour < 0);
        Assert.Null(s.TargetPct);
    }

    [Fact]
    public void Limit_is_the_level_where_charging_stopped_and_stayed_paused()
    {
        var rows = new List<ChargeRow>();
        // Session 1: charges to 90, paused 30 min (slipping to 89 counts as the same stop).
        for (int m = 0; m < 10; m++) rows.Add(R(m, 82 + m * 8 / 10, true, 20_000));
        rows.Add(R(10, 90, true, 0));
        for (int m = 11; m < 40; m++) rows.Add(R(m, m < 25 ? 90 : 89, true, 0));
        // A short pause at 70 (5 min) does not count.
        rows.Add(R(100, 69, true, 15_000)); rows.Add(R(101, 70, true, 0)); rows.Add(R(105, 70, true, 0)); rows.Add(R(106, 70, false, -9_000));
        // Session 2: stops at 90 again.
        rows.Add(R(200, 89, true, 9_000)); for (int m = 201; m <= 221; m += 5) rows.Add(R(m, 90, true, 0));
        Assert.Equal(90, ChargeSpeed.LearnLimit(rows));
        Assert.Null(ChargeSpeed.LearnLimit([R(0, 50, true, 20_000), R(1, 100, true, 0), R(30, 100, true, 0)]));
        Assert.True(ChargeSpeed.HoursHeld(rows) > 0.5);
    }

    [Fact]
    public void Average_discharge_leaves_out_sleep_gaps_and_the_charger()
    {
        var rows = new List<ChargeRow>();
        for (int m = 0; m <= 20; m++) rows.Add(R(m, 60, false, -10_000));
        rows.Add(R(500, 50, false, -1_000)); // after sleep: the 480-minute gap is left out
        for (int m = 501; m <= 510; m++) rows.Add(R(m, 50, true, 30_000));
        Assert.Equal(10_000, ChargeSpeed.AvgDischargeMw(rows));
        Assert.Null(ChargeSpeed.AvgDischargeMw([R(0, 60, false, -10_000), R(5, 60, false, -10_000)]));
    }

    [Fact]
    public void Status_carries_the_speed_and_the_tooltip_says_what_the_charger_is_doing()
    {
        var live = new LiveState { ChargeLimitPct = 90 };
        for (int i = 0; i < 6; i++)
            live.Update(new BatterySample(T0.AddSeconds(i * 30), 89, true, 0, 50_200, Full), [], 30 / 3600.0);
        var st = live.Status()!;
        Assert.Equal("held", st.Speed!.State);
        Assert.Equal(90, st.Speed.LimitPct);
        Assert.Equal("89% · 0.0 W · charging paused at limit", TrayText.Summary(st));

        var charging = new StatusDto(60, true, 33_000, 34_000, Full, null, T0,
            Speed: new LiveSpeedDto("charging", 33_000, 58.5, 90, 90, 30.6));
        Assert.Equal("60% · +33.0 W · 90% in ~31 m", TrayText.Summary(charging));
        var weak = new StatusDto(40, true, -8_000, 22_000, Full, null, T0, Speed: new LiveSpeedDto("weak_charger", -8_000, -14.2, 90, null, null));
        Assert.EndsWith("charger too weak", TrayText.Summary(weak));
    }
}
