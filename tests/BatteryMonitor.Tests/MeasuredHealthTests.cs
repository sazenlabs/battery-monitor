using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class MeasuredHealthTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);

    /// <summary>A steady discharge: every 30 s at <paramref name="mw"/>, losing 1 % every <paramref name="perPctSec"/> s.</summary>
    private static List<DischargeSample> Run(DateTime start, int fromPct, int toPct, int mw, int perPctSec, bool ac = false)
    {
        var list = new List<DischargeSample>();
        for (int s = 0; ; s += 30)
        {
            int pct = fromPct - s / perPctSec;
            if (pct < toPct) break;
            list.Add(new DischargeSample(start.AddSeconds(s), pct, ac, ac ? 0 : -mw));
        }
        return list;
    }

    [Fact]
    public void Energy_per_percent_gives_full_capacity()
    {
        // 20 W, 1 % per 90 s: 20,000 mW × 90 s = 500 mWh per percent → 50,000 mWh full (87.7 % of 57,000).
        var s = Run(T0, 80, 40, 20000, 90);
        var m = MeasuredHealth.Estimate(s, 57000)!;
        Assert.InRange(m.FullMwh, 49000, 51000);
        Assert.InRange(m.PercentOfDesign, 86, 89.5);
        Assert.Equal(1, m.Runs);
        Assert.True(m.PercentUsed >= 39);
    }

    [Fact]
    public void Too_little_discharge_gives_no_estimate()
    {
        Assert.Null(MeasuredHealth.Estimate(Run(T0, 80, 60, 20000, 90), 57000)); // 20 % < 30 %
    }

    [Fact]
    public void Gaps_and_charging_split_runs_and_short_runs_are_dropped()
    {
        var s = new List<DischargeSample>();
        s.AddRange(Run(T0, 90, 70, 20000, 90));                  // 20 %
        s.AddRange(Run(T0.AddHours(2), 70, 67, 20000, 90));       // 3 %: after a gap, too short, dropped
        s.AddRange(Run(T0.AddHours(3), 67, 67, 0, 90, ac: true)); // on AC
        s.AddRange(Run(T0.AddHours(4), 67, 50, 20000, 90));       // 17 %
        var m = MeasuredHealth.Estimate(s, 57000)!;
        Assert.Equal(2, m.Runs);
        Assert.InRange(m.PercentUsed, 35, 37);
        Assert.InRange(m.FullMwh, 49000, 51500);
        Assert.True(m.LowPct <= m.PercentOfDesign && m.PercentOfDesign <= m.HighPct);
    }

    [Fact]
    public void Range_shows_the_spread_between_discharges()
    {
        var s = new List<DischargeSample>();
        s.AddRange(Run(T0, 90, 70, 20000, 90));            // 500 mWh per % → 50,000 (87.7 %)
        s.AddRange(Run(T0.AddHours(2), 70, 50, 20000, 81)); // 450 mWh per % → 45,000 (78.9 %)
        var m = MeasuredHealth.Estimate(s, 57000)!;
        Assert.InRange(m.LowPct, 77, 81);
        Assert.InRange(m.HighPct, 86, 89.5);
        Assert.InRange(m.PercentOfDesign, m.LowPct, m.HighPct);
    }

    [Fact]
    public void Stale_when_the_figure_has_not_moved_for_months_of_cycles()
    {
        // This laptop: 56,420 since 2024-12-02 at cycle 10, still 56,420 at cycle 194.
        var rows = new List<HealthRow>
        {
            new("2024-09-30", 57000, 57000, 2),
            new("2024-11-25", 57000, 56967, 8),
            new("2024-12-02", 57000, 56420, 10),
            new("2025-06-01", 57000, 56420, 100),
            new("2026-12-04", 57000, 56420, 194),
        };
        var st = MeasuredHealth.Stale(rows)!;
        Assert.Equal("2024-12-02", st.Since);
        Assert.Equal(10, st.CyclesThen);
        Assert.Equal(194, st.CyclesNow);
        Assert.True(st.Days > 700);
    }

    [Fact]
    public void Not_stale_when_the_figure_keeps_changing_or_cycles_are_few()
    {
        Assert.Null(MeasuredHealth.Stale(new List<HealthRow>
        {
            new("2026-01-01", 57000, 56000, 50), new("2026-06-01", 57000, 54000, 120), new("2026-12-01", 57000, 53000, 190),
        }));
        Assert.Null(MeasuredHealth.Stale(new List<HealthRow>
        {
            new("2026-01-01", 57000, 56420, 50), new("2026-12-01", 57000, 56420, 60), // only 10 cycles
        }));
    }
}
