using System.Globalization;

namespace BatteryMonitor.Shared;

/// <summary>One stored battery reading, as the measured-health estimate needs it.</summary>
public sealed record DischargeSample(DateTime Utc, int Percent, bool OnAc, int? RateMw);

/// <summary>
/// Full-charge capacity worked out from the app's own readings, independent of the battery's fuel gauge:
/// energy drawn (measured rate × time) divided by the percent it took off the gauge.
/// FullMwh is that energy scaled to 100 %. Runs is the number of discharges used, PercentUsed their total drop.
/// LowPct/HighPct: the lowest and highest percent-of-design any single discharge gave on its own, so the spread is shown
/// instead of a fixed error margin.
/// </summary>
public sealed record MeasuredHealthDto(double FullMwh, double PercentOfDesign, int PercentUsed, double EnergyMwh, int Runs,
    DateTime FromUtc, double LowPct, double HighPct);

/// <summary>Why the battery's own capacity figure may be out of date. Since: the day it last changed.</summary>
public sealed record StaleGaugeDto(string Since, int Days, int? CyclesThen, int? CyclesNow);

public static class MeasuredHealth
{
    /// <summary>Samples further apart than this end a discharge (sleep, service stopped).</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(90);
    /// <summary>A discharge must take at least this many percent off to count (the gauge moves in whole percent).</summary>
    public const int MinRunPercent = 5;
    /// <summary>All counted discharges together must cover at least this many percent before an estimate is given.</summary>
    public const int MinTotalPercent = 30;

    /// <summary>Pure. Null when there is not enough discharge yet.</summary>
    public static MeasuredHealthDto? Estimate(IReadOnlyList<DischargeSample> samples, int designMwh)
    {
        if (designMwh <= 0 || samples.Count < 2) return null;
        double energy = 0; int pct = 0, runs = 0;
        double low = double.MaxValue, high = double.MinValue;
        DateTime? from = null;

        // The gauge moves in whole percent, so a run is measured from its first percent step to its last one: energy
        // before the first step or after the last belongs to a percent that was only partly used.
        double cum = 0;                       // energy since the run began
        double firstStepE = -1, lastStepE = -1;
        int firstStepPct = -1, lastStepPct = -1;
        DateTime runFrom = default;
        bool inRun = false;
        void Close()
        {
            if (firstStepPct >= 0 && firstStepPct - lastStepPct >= MinRunPercent && lastStepE > firstStepE)
            {
                double e = lastStepE - firstStepE; int p = firstStepPct - lastStepPct;
                energy += e; pct += p; runs++;
                double one = 100.0 * (e / p * 100) / designMwh;
                low = Math.Min(low, one); high = Math.Max(high, one);
                if (from is null || runFrom < from) from = runFrom;
            }
            cum = 0; firstStepE = lastStepE = -1; firstStepPct = lastStepPct = -1; inRun = false;
        }

        for (int i = 1; i < samples.Count; i++)
        {
            var a = samples[i - 1]; var b = samples[i];
            var dt = b.Utc - a.Utc;
            bool ok = !a.OnAc && !b.OnAc && dt > TimeSpan.Zero && dt <= MaxGap
                      && a.RateMw is < 0 && b.RateMw is < 0 && b.Percent <= a.Percent;
            if (!ok) { Close(); continue; }
            if (!inRun) { inRun = true; runFrom = a.Utc; }
            // trapezoid of the two measured draws over the interval
            cum += (-a.RateMw!.Value - b.RateMw!.Value) / 2.0 * dt.TotalHours;
            if (b.Percent < a.Percent)
            {
                if (firstStepPct < 0) { firstStepPct = b.Percent; firstStepE = cum; }
                lastStepPct = b.Percent; lastStepE = cum;
            }
        }
        Close();

        if (pct < MinTotalPercent || energy <= 0) return null;
        double full = energy / pct * 100;
        return new MeasuredHealthDto(Math.Round(full), Math.Round(100 * full / designMwh, 1), pct, Math.Round(energy), runs,
            from!.Value, Math.Round(low, 1), Math.Round(high, 1));
    }

    /// <summary>
    /// Pure. When the gauge's full-charge figure has not moved for at least <paramref name="minDays"/> days while the
    /// battery did at least <paramref name="minCycles"/> cycles, the figure is stale: real batteries lose capacity.
    /// </summary>
    public static StaleGaugeDto? Stale(IReadOnlyList<HealthRow> rows, int minDays = 90, int minCycles = 30)
    {
        if (rows.Count < 2) return null;
        var sorted = rows.OrderBy(r => r.Day, StringComparer.Ordinal).ToList();
        var last = sorted[^1];
        int i = sorted.Count - 1;
        while (i > 0 && sorted[i - 1].FullMwh == last.FullMwh) i--;
        var since = sorted[i];
        if (!DateTime.TryParseExact(since.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d0) ||
            !DateTime.TryParseExact(last.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d1))
            return null;
        int days = (int)(d1 - d0).TotalDays;
        int? cycles = since.Cycles is int c0 && last.Cycles is int c1 ? c1 - c0 : null;
        if (days < minDays || cycles is null || cycles < minCycles) return null;
        return new StaleGaugeDto(since.Day, days, since.Cycles, last.Cycles);
    }
}
