using System.Text.Json;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

internal sealed class TempDb : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm5a-" + Guid.NewGuid().ToString("N"));
    public readonly Db Db;
    public TempDb() => Db = new Db(Path.Combine(_dir, "data.db"));
    public void Dispose()
    {
        Db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}

internal sealed class FakeRollups : IRollupSource
{
    public readonly List<HourRollup> H = new();
    public readonly List<AppHourEnergy> A = new();
    public List<HourRollup> Hours(DateTime fromUtc) => H.Where(h => h.HourUtc >= fromUtc).ToList();
    public List<AppHourEnergy> AppEnergy(DateTime fromUtc) => A.Where(a => a.HourUtc >= fromUtc).ToList();
}

public sealed class RollupTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 30, 0, DateTimeKind.Utc);
    private static DateTime At(int h, int m) => new(2026, 12, 2, h, m, 0, DateTimeKind.Utc);

    private static BatterySample B(DateTime utc, int pct, bool ac = false) => new(utc, pct, ac, ac ? 20000 : -9000, 30000, 50000);

    private static void Seed(Db db)
    {
        // Hour 10: six rows 10 minutes apart on battery, 80% down to 70%. Hour 11: one more row at 68%.
        for (int i = 0; i < 6; i++) db.InsertBattery(B(At(10, i * 10), 80 - 2 * i), 300);
        db.InsertBattery(B(At(11, 0), 68), 300);
        db.InsertBattery(B(At(12, 10), 66), 300); // the current hour: not complete
        db.InsertProcesses([
            new ProcessSample(At(10, 20), 1, 0, "a.exe", null, 5, 0, 0, null, 100),
            new ProcessSample(At(10, 20), 2, 0, "b.exe", null, 5, 0, 0, null, 50),
            new ProcessSample(At(10, 40), 1, 0, "a.exe", null, 5, 0, 0, null, 100),
        ]);
    }

    [Fact]
    public void Rolls_complete_hours_only_with_the_right_numbers()
    {
        using var t = new TempDb();
        Seed(t.Db);
        int n = t.Db.RollupPending(Now, (_, exe) => exe.ToUpperInvariant(), TimeZoneInfo.Utc);
        Assert.Equal(2, n); // hours 10 and 11; 12 is still running

        var hours = t.Db.Hours(At(0, 0));
        Assert.Equal(2, hours.Count);
        var h10 = hours[0];
        Assert.Equal(At(10, 0), h10.HourUtc);
        Assert.Equal(58, h10.How); // Wednesday (2 days after Monday) x 24 + 10
        Assert.Equal(50, h10.BatteryMinutes, 6);
        Assert.Equal(0, h10.AcMinutes, 6);
        Assert.Equal(10, h10.PctDropOnBattery, 6);
        Assert.Equal(12, h10.PctPerHour!.Value, 6); // 10% in 50 min
        Assert.Equal(6 * 1000, h10.EnergyMwh, 3);   // baseline 300 / 0.3 per row
        Assert.Equal((80, 70, 80, 70), (h10.StartPct, h10.EndPct, h10.MaxPct, h10.MinPct));

        var h11 = hours[1];
        Assert.Equal(10, h11.BatteryMinutes, 6); // the pair 10:50 -> 11:00 ends in hour 11
        Assert.Equal(2, h11.PctDropOnBattery, 6);

        var apps = t.Db.AppEnergy(At(0, 0)).OrderBy(a => a.App).ToList();
        Assert.Equal(2, apps.Count);
        Assert.Equal(("A.EXE", 200.0), (apps[0].App, apps[0].EnergyMwh));
        Assert.Equal(("B.EXE", 50.0), (apps[1].App, apps[1].EnergyMwh));
    }

    [Fact]
    public void Rolling_again_changes_nothing_and_later_hours_are_added()
    {
        using var t = new TempDb();
        Seed(t.Db);
        t.Db.RollupPending(Now, null, TimeZoneInfo.Utc);
        int rows = t.Db.Count("rollup_hours"), apps = t.Db.Count("rollup_apps");

        Assert.Equal(0, t.Db.RollupPending(Now, null, TimeZoneInfo.Utc));
        Assert.Equal(0, t.Db.RollupPending(Now.AddMinutes(10), null, TimeZoneInfo.Utc));
        Assert.Equal(rows, t.Db.Count("rollup_hours"));
        Assert.Equal(apps, t.Db.Count("rollup_apps"));

        Assert.Equal(1, t.Db.RollupPending(At(13, 5), null, TimeZoneInfo.Utc)); // hour 12 is complete now
    }

    [Fact]
    public void Ac_minutes_and_purge_keep_rollups_for_a_year()
    {
        using var t = new TempDb();
        for (int i = 0; i < 10; i++) t.Db.InsertBattery(B(At(9, i * 5), 100, ac: true), 0);
        t.Db.RollupPending(Now, null, TimeZoneInfo.Utc);
        var h = Assert.Single(t.Db.Hours(At(0, 0)));
        Assert.Equal(45, h.AcMinutes, 6);
        Assert.Equal(0, h.BatteryMinutes, 6);
        Assert.Null(h.PctPerHour);

        t.Db.PurgeOlderThan(Now.AddDays(30));  // raw rows go (14 days), rollups stay
        Assert.Equal(0, t.Db.Count("battery_samples"));
        Assert.Equal(1, t.Db.Count("rollup_hours"));
        t.Db.PurgeOlderThan(Now.AddDays(400)); // over a year old
        Assert.Equal(0, t.Db.Count("rollup_hours"));
    }
}

public sealed class UnusualDrainTests
{
    private static readonly DateTime Wed10 = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    private static HourRollup Roll(DateTime hour, double pph, double batMin = 50) =>
        new(hour, Db.HourOfWeek(hour, TimeZoneInfo.Utc), batMin, 0, pph * batMin / 60, 1000, pph, 80, 70, 80, 70);

    /// <summary>Baseline: the same Wednesday hours of the last 3 weeks (10:00 and 11:00) at 3, 4 and 5 %/h.</summary>
    private static FakeRollups Source(params double[] pph)
    {
        var s = new FakeRollups();
        for (int w = 0; w < pph.Length; w++)
            foreach (int hr in new[] { 10, 11 })
            {
                var hour = Wed10.AddDays(-7 * (w + 1)).AddHours(hr - 10);
                s.H.Add(Roll(hour, pph[w]));
                s.A.Add(new AppHourEnergy(hour, "Chrome", 800));
                s.A.Add(new AppHourEnergy(hour, "Teams", 100));
                s.A.Add(new AppHourEnergy(hour, "Java", 100));
            }
        return s;
    }

    private static UnusualDrain Make(FakeRollups src) => new(src, TimeZoneInfo.Utc, p => p.Name);

    private static List<AlertDto> Run(UnusualDrain u, int minutes, Func<int, int> pct, RulesConfig? cfg = null, bool ac = false)
    {
        cfg ??= new RulesConfig();
        var alerts = new List<AlertDto>();
        for (int m = 0; m <= minutes; m++)
        {
            var t = Wed10.AddMinutes(m);
            var b = new BatterySample(t, pct(m), ac, ac ? 20000 : -9000, 30000, 50000);
            ProcessSample P(int pid, string n, double e) => new(t, pid, 0, n, null, 10, 0, 0, null, e);
            if (u.Evaluate(t, b, [P(1, "Java", 10), P(2, "Teams", 2), P(3, "Chrome", 3)], cfg) is { } a) alerts.Add(a);
        }
        return alerts;
    }

    [Fact]
    public void Median_uses_same_hour_of_week_last_4_weeks_and_30_battery_minutes()
    {
        var now = Wed10.AddMinutes(30);
        var rolls = new List<HourRollup>
        {
            Roll(Wed10.AddDays(-7), 3), Roll(Wed10.AddDays(-14), 4), Roll(Wed10.AddDays(-21), 5),
            Roll(Wed10.AddDays(-14).AddHours(1), 99),          // another hour of the week
            Roll(Wed10.AddDays(-21), 40, batMin: 20),          // under 30 battery minutes (same key replaced below)
            Roll(Wed10.AddDays(-35), 60),                      // older than 4 weeks
        };
        rolls.RemoveAt(4); // keep the three good ones, plus add the short one on its own hour below
        rolls.Add(Roll(Wed10.AddDays(-28).AddMinutes(0), 70, batMin: 20)); // 28 days back and too short
        var (med, points) = UnusualDrain.MedianBaseline(rolls, Db.HourOfWeek(Wed10, TimeZoneInfo.Utc), now);
        Assert.Equal(4.0, med);
        Assert.Equal(3, points);

        // Four weeks back counts too (the hour is compared, not the minute); an even count takes the mean of the middle two.
        var four = new[] { 2.0, 4, 6, 8 }.Select((v, i) => Roll(Wed10.AddDays(-7 * (i + 1)), v)).ToList();
        Assert.Equal(5.0, UnusualDrain.MedianBaseline(four, Db.HourOfWeek(Wed10, TimeZoneInfo.Utc), now).Median);
        Assert.Null(UnusualDrain.MedianBaseline([], 0, now).Median);
    }

    [Fact]
    public void Fires_at_2_4_times_usual_naming_the_apps_that_grew()
    {
        // 1% every 6 min = 10%/h against a median of 4%/h.
        var alerts = Run(Make(Source(3, 4, 5)), 30, m => 80 - m / 6);
        var a = Assert.Single(alerts);
        Assert.Equal("unusual", a.Kind);
        Assert.Equal(Wed10.AddMinutes(25), a.Utc); // first tick with 25 min of history: 4% in 25 min = 9.6%/h
        Assert.StartsWith("Draining 2.4× your usual", a.Message);
        Assert.Contains("Java, Teams", a.Message); // Chrome's share fell, so it is not named
        Assert.DoesNotContain("Chrome", a.Message);
        Assert.Equal("Draining 2.4× your usual", TrayText.AlertTitle(a));
        Assert.True(TrayText.IsWarning("unusual"));
    }

    [Fact]
    public void Cooldown_is_60_minutes()
    {
        var alerts = Run(Make(Source(3, 4, 5)), 90, m => 90 - m / 6);
        Assert.Equal(2, alerts.Count);
        Assert.Equal(Wed10.AddMinutes(25), alerts[0].Utc);
        Assert.Equal(Wed10.AddMinutes(85), alerts[1].Utc); // 60 minutes later
    }

    [Fact]
    public void Needs_3_baseline_points()
    {
        Assert.Empty(Run(Make(Source(3, 4)), 40, m => 80 - m / 6));
        Assert.Single(Run(Make(Source(3, 4, 5)), 40, m => 80 - m / 6));
    }

    [Fact]
    public void Needs_the_factor_the_switch_and_5_percent_per_hour()
    {
        Assert.Empty(Run(Make(Source(3, 4, 5)), 40, m => 80 - m / 6, new RulesConfig { UnusualDrainFactor = 3 }));
        Assert.Empty(Run(Make(Source(3, 4, 5)), 40, m => 80 - m / 6, new RulesConfig { AlertOnUnusualDrain = false }));
        // 1% every 15 min is 4%/h: 4 times a 1%/h baseline, but under the 5%/h floor.
        Assert.Empty(Run(Make(Source(1, 1, 1)), 40, m => 80 - m / 15));
        // On AC nothing is checked.
        Assert.Empty(Run(Make(Source(3, 4, 5)), 40, m => 80 - m / 6, ac: true));
    }

    [Fact]
    public void Config_validation_and_defaults()
    {
        var d = new RulesConfig();
        Assert.Equal(1.5, d.UnusualDrainFactor);
        Assert.True(d.AlertOnUnusualDrain);
        var (c, errors) = new RulesConfig { UnusualDrainFactor = 0.2, AlertOnUnusualDrain = false }.Validate();
        Assert.Empty(errors);
        Assert.Equal(1.1, c.UnusualDrainFactor);
        Assert.False(c.AlertOnUnusualDrain);
        Assert.Equal(10, new RulesConfig { UnusualDrainFactor = 99 }.Validate().Config.UnusualDrainFactor);
    }
}

public sealed class TimeLeftTests5
{
    private static readonly DateTime T0 = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    private static List<LivePoint> Ten(bool lastOnAc = false) => Enumerable.Range(0, 10).Select(i =>
        new LivePoint(T0.AddMinutes(i), 1 / 60.0, 10000 / 60.0, lastOnAc && i == 9,
            [(1, "java.exe", 3000 / 60.0), (2, "teams.exe", 1000 / 60.0), (3, "explorer.exe", 2000 / 60.0)])).ToList();

    [Fact]
    public void Time_left_and_what_if_gains()
    {
        var (min, wi) = TimeLeftCalc.Compute(Ten(), T0.AddMinutes(9), 30000);
        Assert.Equal(180.0, min!.Value, 6);                      // 30 Wh at an average of 10 W
        Assert.DoesNotContain(wi, w => w.Name == "explorer.exe"); // protected, cannot be closed
        Assert.Equal(2, wi.Count);
        Assert.Equal("java.exe", wi[0].Name);
        Assert.Equal(3.0, wi[0].Watts, 3);
        Assert.Equal(77.1, wi[0].GainMinutes, 1);                // 30000/7000 h = 257.1 min, minus 180
        Assert.Equal(20.0, wi[1].GainMinutes, 1);                // 30000/9000 h = 200 min, minus 180
    }

    [Fact]
    public void Null_on_ac_under_two_minutes_or_without_capacity_and_old_points_are_ignored()
    {
        Assert.Null(TimeLeftCalc.Compute(Ten(lastOnAc: true), T0.AddMinutes(9), 30000).Minutes);
        Assert.Null(TimeLeftCalc.Compute(Ten().Take(1).ToList(), T0, 30000).Minutes);
        Assert.NotNull(TimeLeftCalc.Compute(Ten().Take(2).ToList(), T0.AddMinutes(1), 30000).Minutes); // 2 minutes is enough
        Assert.Null(TimeLeftCalc.Compute(Ten(), T0.AddMinutes(9), null).Minutes);

        var withOld = Ten();
        withOld.Insert(0, new LivePoint(T0.AddMinutes(-30), 1 / 60.0, 99999, false, []));
        Assert.Equal(180.0, TimeLeftCalc.Compute(withOld, T0.AddMinutes(9), 30000).Minutes!.Value, 6);
    }

    [Fact]
    public void Status_carries_the_what_if_and_the_tooltip_names_the_best_one()
    {
        var live = new LiveState();
        for (int i = 0; i < 4; i++)
        {
            var t = T0.AddMinutes(i);
            live.Update(new BatterySample(t, 53, false, -10000, 30000, 56420),
                [new ProcessSample(t, 7, 1, "java.exe", null, 50, 0, 0, null, 50)], 1 / 60.0);
        }
        var s = live.Status()!;
        Assert.Equal(180.0, s.TimeLeftMinutes!.Value, 3);
        var w = Assert.Single(s.WhatIf!);
        Assert.Equal(("Java", 7, 3.0), (w.Name, w.Pid, w.Watts));
        Assert.Equal(77.1, w.GainMinutes, 1);

        var shown = new StatusDto(53, false, -9400, 27_500, 56_420, 175.5, T0,
            [new WhatIfDto("java.exe", 7, 3.0, 25.3), new WhatIfDto("teams.exe", 8, 1.0, 9)]);
        var text = TrayText.Tooltip(shown);
        Assert.Equal("53% · −9.4 W · ~2 h 56 m · closing Java adds ~25 min", text);
        Assert.True(text.Length <= 127);
        Assert.Equal("53% · −9.4 W · ~2 h 56 m", TrayText.Tooltip(shown with { WhatIf = null }));
        Assert.Equal("~1 h 05 m", TrayText.Gain(65));
    }

    [Fact]
    public void Status_on_ac_has_no_time_left()
    {
        var live = new LiveState();
        live.Update(new BatterySample(T0, 90, true, 30000, 40000, 56420), [], 1 / 60.0);
        var s = live.Status()!;
        Assert.Null(s.TimeLeftMinutes);
        Assert.Empty(s.WhatIf!);
        Assert.Equal("", TrayText.WhatIfText(s));
    }
}

public sealed class BatteryReportTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="utf-8"?>
        <BatteryReport xmlns="http://schemas.microsoft.com/battery/2012">
          <ReportInformation><ScanTime>2026-12-02T16:46:20Z</ScanTime></ReportInformation>
          <Batteries>
            <Battery>
              <Id>LNV-5B11E24665</Id><Manufacturer>LGES</Manufacturer><Chemistry>LiP</Chemistry>
              <DesignCapacity>57000</DesignCapacity><FullChargeCapacity>56420</FullChargeCapacity><CycleCount>193</CycleCount>
            </Battery>
          </Batteries>
          <History>
            <HistoryEntry StartDate="2026-05-30T19:00:00Z" LocalStartDate="2026-05-31T00:00:00" DesignCapacity="57000" FullChargeCapacity="57000" CycleCount="150" />
            <HistoryEntry StartDate="2026-11-25T19:00:00Z" LocalStartDate="2026-11-26T00:00:00" DesignCapacity="57000" FullChargeCapacity="56500" CycleCount="190" />
            <HistoryEntry StartDate="2026-11-30T19:00:00Z" LocalStartDate="2026-12-01T00:00:00" DesignCapacity="57000" FullChargeCapacity="0" CycleCount="191" />
          </History>
        </BatteryReport>
        """;

    [Fact]
    public void Parses_battery_details_and_history()
    {
        var r = BatteryReportParser.Parse(Xml)!;
        Assert.Equal(("LNV-5B11E24665", "LGES", "Li-polymer"), (r.Model, r.Manufacturer, r.Chemistry));
        Assert.Equal((57000, 56420, 193), (r.DesignMwh, r.FullMwh, r.Cycles));
        Assert.Equal(new DateTime(2026, 12, 2, 16, 46, 20, DateTimeKind.Utc), r.ScanUtc);
        Assert.Equal(2, r.History.Count); // the entry with a zero capacity is dropped
        Assert.Equal(new CapacityEntry("2026-05-31", 57000, 57000, 150), r.History[0]);
        Assert.Equal(new CapacityEntry("2026-11-26", 57000, 56500, 190), r.History[1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<BatteryReport><Batteries></Batteries></BatteryReport>")]
    [InlineData("<BatteryReport><Batteries><Battery><DesignCapacity>0</DesignCapacity></Battery></Batteries></BatteryReport>")]
    public void Returns_null_for_anything_that_is_not_a_report_with_a_battery(string xml) =>
        Assert.Null(BatteryReportParser.Parse(xml));

    [Fact]
    public void Summary_builds_months_change_and_six_month_loss()
    {
        var rows = new List<HealthRow>
        {
            new("2026-05-31", 57000, 57000, 150), new("2026-06-07", 57000, 56800, 152),
            new("2026-11-30", 57000, 56500, 190), new("2026-12-02", 57000, 56420, 193),
        };
        var meta = HealthSummary.SerializeMeta(new HealthSummary.StoredMeta("M1", "LGES", "Li-polymer", new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc)));
        var h = HealthSummary.Build(rows, meta, null);
        Assert.True(h.HasData);
        Assert.Equal(("2026-12-02", 99.0, (int?)193, "M1"), (h.Current!.Day, h.Current.PercentOfDesign, h.Current.Cycles, h.Current.Model));
        Assert.Equal(-1.0, h.Current.LostLast6MonthsPct!.Value, 1);
        Assert.Equal(new[] { "2026-05", "2026-06", "2026-11", "2026-12" }, h.Months.Select(m => m.Month));
        Assert.Null(h.Months[0].ChangePct);
        Assert.Equal(-0.4, h.Months[1].ChangePct!.Value, 1);
        Assert.Equal(56420, h.Months[3].FullMwh);

        var none = HealthSummary.Build([], null, "boom");
        Assert.False(none.HasData);
        Assert.Equal("boom", none.Error);
    }

    [Fact]
    public void Service_stores_today_and_history_once_a_day_and_records_failures()
    {
        using var t = new TempDb();
        var now = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        t.Db.UpsertHealth("2026-05-31", 57000, 111, 1, overwrite: true); // an earlier reading of a history day is kept
        string? xml = Xml;
        var svc = new HealthService(t.Db, null, () => xml, TimeZoneInfo.Utc);

        Assert.True(svc.Due(now));
        Assert.True(svc.Refresh(now));
        Assert.False(svc.Due(now.AddHours(2)));          // read today
        Assert.True(svc.Due(now.AddDays(1)));

        var rows = t.Db.HealthRows();
        Assert.Equal(111, rows.Single(r => r.Day == "2026-05-31").FullMwh);
        Assert.Equal(56420, rows.Single(r => r.Day == "2026-12-02").FullMwh);
        Assert.Contains(rows, r => r.Day == "2026-11-26" && r.FullMwh == 56500);
        var dto = HealthSummary.Build(rows, t.Db.GetMeta(HealthSummary.MetaKey), t.Db.GetMeta(HealthSummary.ErrorKey));
        Assert.Equal("LNV-5B11E24665", dto.Current!.Model);

        xml = null;
        var next = now.AddDays(1);
        Assert.False(svc.Refresh(next));
        Assert.NotNull(t.Db.GetMeta(HealthSummary.ErrorKey));
        Assert.False(svc.Due(next.AddMinutes(30)));      // wait an hour before retrying
        Assert.True(svc.Due(next.AddMinutes(61)));
    }
}

public sealed class ChargingTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime D(int day, int h, int m) => new(2026, day < 0 ? 11 : 12, day < 0 ? 30 : day, h, m, 0, DateTimeKind.Utc);

    /// <summary>Two sessions on 30 Nov: 08:00-10:00 draining to 8%, then charging; later a laptop asleep on the charger.</summary>
    private static List<ChargeRow> Rows()
    {
        var rows = new List<ChargeRow>();
        // On battery 60% -> 8%, every 5 minutes from 08:00 to 10:00 (the last rows are under 10%).
        for (int i = 0; i <= 24; i++) rows.Add(new(D(-1, 8, 0).AddMinutes(5 * i), i == 23 ? 9 : 60 - 52 * i / 24, false, -9000));
        rows[^1] = new(D(-1, 10, 0), 8, true, 40000); // plugged in at 8%
        rows.Add(new(D(-1, 10, 5), 50, true, 40000));
        rows.Add(new(D(-1, 10, 10), 90, true, 5000));
        rows.Add(new(D(-1, 10, 15), 95, true, 5000));
        for (var t = D(-1, 10, 20); t <= D(-1, 15, 0); t = t.AddMinutes(5)) rows.Add(new(t, 100, true, 0));
        rows.Add(new(D(-1, 15, 5), 99, false, -9000)); // unplugged
        // Second session: plugged at 100%, the laptop sleeps for 3 hours, then unplugs.
        rows.Add(new(D(-1, 20, 0), 100, true, 0));
        rows.Add(new(D(-1, 20, 5), 100, true, 0));
        rows.Add(new(D(-1, 23, 5), 100, true, 0));
        rows.Add(new(D(-1, 23, 10), 100, true, 0));
        rows.Add(new(D(-1, 23, 15), 99, false, -9000));
        return rows;
    }

    [Fact]
    public void Sessions_hours_at_95_deep_drains_charging_speed_and_histogram()
    {
        var d = ChargingAnalyzer.Analyze(Rows(), [], Now, 7);

        Assert.Equal(2, d.SessionCount);
        var s2 = d.Sessions[0]; var s1 = d.Sessions[1]; // newest first
        Assert.Equal((D(-1, 10, 0), 8, 100, 300.0, 290.0), (s1.PluggedInUtc, s1.FromPct, s1.ToPct, s1.MinutesOnCharger, s1.MinutesAt95));
        Assert.Equal((D(-1, 20, 0), 100, 100, 190.0, 195.0), (s2.PluggedInUtc, s2.FromPct, s2.ToPct, s2.MinutesOnCharger, s2.MinutesAt95));

        Assert.Equal((290 + 195) / 60.0, d.HoursAt95, 2);
        Assert.Equal(1, d.DeepDrains);
        Assert.Equal(40000, d.AvgChargeMw!.Value);   // only the rows under 90%
        Assert.Equal(10.0, d.MinutesTo90!.Value, 1); // plugged 10:00, 90% at 10:10; the second session started at 100%
        Assert.Null(d.ApproxBeforeUtc);

        Assert.Equal(10, d.Histogram.Count);
        Assert.Equal(d.DataHours, d.Histogram.Sum(), 1);
        Assert.True(d.Histogram[0] > 0);             // time under 10%
        Assert.True(d.Histogram[9] >= d.HoursAt95 - 0.01);
        Assert.InRange(d.UsualLowPct!.Value, 8, 60);
        Assert.InRange(d.UsualHighPct!.Value, d.UsualLowPct.Value, 100);

        // The week view scales to the days of data there are: 2 days and 4 h of data.
        double spanDays = (Now - D(-1, 8, 0)).TotalDays;
        Assert.Equal(d.HoursAt95 / spanDays * 7, d.HoursAt95PerWeek, 1);
        Assert.True(d.Recommend);
    }

    [Fact]
    public void Hourly_rollups_fill_in_before_the_raw_rows()
    {
        var raw = Rows();
        var first = raw[0].Utc;
        HourRollup Hr(DateTime h, int min, int max, double ac, double bat) =>
            new(h, 0, bat, ac, 0, 0, null, max, min, max, min);
        var rolls = new List<HourRollup>
        {
            Hr(first.AddDays(-2).AddHours(-3), 100, 100, 60, 0),   // an hour pinned at 100% on AC
            Hr(first.AddDays(-2).AddHours(-2), 5, 8, 0, 50),       // two contiguous deep-drain hours: one episode
            Hr(first.AddDays(-2).AddHours(-1), 4, 7, 0, 50),
            Hr(first.AddMinutes(-30), 5, 5, 0, 50),                // runs into the raw rows: ignored
        };
        var withRolls = ChargingAnalyzer.Analyze(raw, rolls, Now, 7);
        var without = ChargingAnalyzer.Analyze(raw, [], Now, 7);
        Assert.Equal(without.HoursAt95 + 1, withRolls.HoursAt95, 2);
        Assert.Equal(without.DeepDrains + 1, withRolls.DeepDrains);
        Assert.Equal(without.SessionCount, withRolls.SessionCount); // sessions come from raw rows only
        Assert.Equal(raw[0].Utc, withRolls.ApproxBeforeUtc);
    }

    [Fact]
    public void Weekly_reminder_needs_10_hours_and_fires_once_a_week()
    {
        var rows = new List<ChargeRow>
        {
            new(D(1, 0, 0), 100, true, 0), new(D(1, 11, 0), 100, true, 0), // 11 h pinned at 100% while asleep
            new(D(1, 11, 5), 100, true, 0),
        };
        var week = ChargingAnalyzer.Analyze(rows, [], Now, 7);
        Assert.True(week.HoursAt95 >= 10);

        var meta = new FakeMeta();
        var a = ChargingAnalyzer.Reminder(week, Now, meta)!;
        Assert.Equal("charging_habit", a.Kind);
        Assert.Contains("Conservation Mode", a.Message);
        Assert.Equal("Charging habit", TrayText.AlertTitle(a));
        Assert.Null(ChargingAnalyzer.Reminder(week, Now.AddDays(6), meta));
        Assert.NotNull(ChargingAnalyzer.Reminder(week, Now.AddDays(8), meta));

        var light = ChargingAnalyzer.Analyze(Rows(), [], Now, 7); // 7.9 h
        Assert.Null(ChargingAnalyzer.Reminder(light, Now, new FakeMeta()));
    }

    [Fact]
    public void Empty_input_gives_an_empty_result()
    {
        var d = ChargingAnalyzer.Analyze([], [], Now, 30);
        Assert.Equal((0, 0, 0.0), (d.SessionCount, d.DeepDrains, d.HoursAt95));
        Assert.Null(d.UsualLowPct);
        Assert.False(d.Recommend);
        Assert.Equal(new double[10], d.Histogram);
    }

    [Fact]
    public void Db_rows_feed_the_analyzer()
    {
        using var t = new TempDb();
        foreach (var r in Rows()) t.Db.InsertBattery(new BatterySample(r.Utc, r.Pct, r.OnAc, r.RateMw, null, null), 0);
        var d = ChargingAnalyzer.Analyze(t.Db.ChargeRows(Now.AddDays(-7), Now), t.Db.Hours(Now.AddDays(-7)), Now, 7);
        Assert.Equal(2, d.SessionCount);
    }
}

public sealed class ScreenTests
{
    private static DateTime At(int h, int m, int s = 0) => new(2026, 12, 2, h, m, s, DateTimeKind.Utc);

    [Fact]
    public void Splits_time_and_energy_by_screen_state_and_counts_sleep()
    {
        using var t = new TempDb();
        var db = t.Db;
        for (int m = 0; m <= 60; m++)
            db.InsertBattery(new BatterySample(At(10, 0).AddMinutes(m), 80, false, -9000, 30000, 50000), 30); // 100 mWh drawn per row
        db.InsertEvent(new PowerEvent(At(9, 55), "screen_on", 80, null));
        db.InsertEvent(new PowerEvent(At(10, 30), "screen_off", 80, null));
        db.InsertEvent(new PowerEvent(At(10, 50), "screen_on", 80, null));
        db.InsertEvent(new PowerEvent(At(11, 10), "sleep", 50, null));
        db.InsertEvent(new PowerEvent(At(11, 40), "resume", 48, null));

        var s = db.ScreenSplit(At(10, 0), At(12, 0));
        Assert.True(s.Known);
        Assert.Equal(40 * 60, s.OnSeconds, 3);    // 10:00-10:30 and 10:50-11:00 (by pair midpoint)
        Assert.Equal(40 * 100, s.OnMwh, 3);
        Assert.Equal(20 * 60, s.OffAwakeSeconds, 3);
        Assert.Equal(20 * 100, s.OffAwakeMwh, 3);
        Assert.Equal(30 * 60, s.AsleepSeconds, 3);
        Assert.Equal(0.02 * 50000, s.AsleepMwh, 3); // 2% of the full capacity

        // The daily summary reads the screen-on time from the same query.
        var sum = new DbSummarySource(db).Summarize(At(10, 0), At(12, 0));
        Assert.Equal(40 / 60.0, sum.ScreenOnHours!.Value, 3);
    }

    [Fact]
    public void Unknown_without_events_and_repeated_states_are_not_stored_twice()
    {
        using var t = new TempDb();
        Assert.False(t.Db.ScreenSplit(At(0, 0), At(12, 0)).Known);
        Assert.True(t.Db.RecordScreen(At(9, 0), true, 80));
        Assert.False(t.Db.RecordScreen(At(9, 1), true, 80));
        Assert.True(t.Db.RecordScreen(At(9, 2), false, 80));
        Assert.Equal(2, t.Db.Count("power_events"));
        Assert.True(t.Db.ScreenSplit(At(0, 0), At(12, 0)).Known);
    }

    [Fact]
    public void Pipe_ops_record_and_report_the_screen_and_serve_health_and_charging()
    {
        using var t = new TempDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = "x" + Guid.NewGuid().ToString("N") }).Build();
        using var server = new PipeServer(new LiveState(), t.Db, config, NullLogger<PipeServer>.Instance);

        var on = JsonSerializer.Deserialize<ActionResultDto>(server.Handle("""{"op":"screen_state","screenOn":true}"""), PipeProtocol.Json)!;
        Assert.True(on.Ok);
        Assert.True(JsonSerializer.Deserialize<ActionResultDto>(server.Handle("""{"op":"screen_state"}"""), PipeProtocol.Json)!.Ok == false);
        var split = JsonSerializer.Deserialize<ScreenSplitDto>(server.Handle("""{"op":"screen_split"}"""), PipeProtocol.Json)!;
        Assert.True(split.Known);

        var health = JsonSerializer.Deserialize<HealthDto>(server.Handle("""{"op":"health"}"""), PipeProtocol.Json)!;
        Assert.False(health.HasData);
        var charging = JsonSerializer.Deserialize<ChargingDto>(server.Handle("""{"op":"charging","days":30}"""), PipeProtocol.Json)!;
        Assert.Equal(30, charging.Days);
        Assert.Equal(10, charging.Histogram.Count);
        Assert.Equal(7, JsonSerializer.Deserialize<ChargingDto>(server.Handle("""{"op":"charging"}"""), PipeProtocol.Json)!.Days);
    }

    [Fact]
    public void Daily_summary_mentions_screen_on_time_when_known()
    {
        var meta = new FakeMeta();
        var summary = new FakeSummary { Result = new DaySummary(3.5, 11.8, new() { ("Brave", 4100) }, 4.5) };
        var engine = new RulesEngine(new RulesConfig { DailySummaryTime = "21:00" }, TimeSpan.FromSeconds(30),
            new FakePc(), meta, summary, TimeZoneInfo.Utc);
        var t = new DateTime(2026, 12, 2, 21, 5, 0, DateTimeKind.Utc);
        var alerts = engine.Evaluate(t, new BatterySample(t, 60, false, -9000, null, null), []);
        var a = Assert.Single(alerts, x => x.Kind == "summary");
        Assert.Contains("Screen on 4.5 h.", a.Message);

        summary.Result = new DaySummary(3.5, 11.8, new());
        var meta2 = new FakeMeta();
        var e2 = new RulesEngine(new RulesConfig { DailySummaryTime = "21:00" }, TimeSpan.FromSeconds(30), new FakePc(), meta2, summary, TimeZoneInfo.Utc);
        Assert.DoesNotContain("Screen on", Assert.Single(e2.Evaluate(t, new BatterySample(t, 60, false, -9000, null, null), []), x => x.Kind == "summary").Message);
    }
}
