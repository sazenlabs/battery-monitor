namespace BatteryMonitor.Shared;

/// <summary>Charging habits from raw battery rows (and hourly rollups for the part older than the raw rows). Pure.</summary>
public static class ChargingAnalyzer
{
    public const string ReminderKey = "charging_habit_last";
    public const double RecommendHoursPerWeek = 10;

    private static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(10);
    /// <summary>A laptop asleep on the charger at 95% or more stays there, so a long gap between such rows still counts.</summary>
    private static readonly TimeSpan PinnedGap = TimeSpan.FromHours(12);

    private static int Band(int pct) => Math.Clamp(pct / 10, 0, 9);

    private static bool Counts(ChargeRow a, ChargeRow b)
    {
        var dt = b.Utc - a.Utc;
        if (dt <= TimeSpan.Zero) return false;
        if (dt <= MaxGap) return true;
        return a.OnAc && b.OnAc && a.Pct >= 95 && b.Pct >= 95 && dt <= PinnedGap;
    }

    public static ChargingDto Analyze(IReadOnlyList<ChargeRow> allRows, IReadOnlyList<HourRollup> rollups, DateTime nowUtc, int days)
    {
        days = Math.Clamp(days, 1, 30);
        var from = nowUtc.AddDays(-days);
        var rows = allRows.Where(r => r.Utc >= from && r.Utc <= nowUtc && r.Pct >= 0).OrderBy(r => r.Utc).ToList();
        DateTime? rawStart = rows.Count > 0 ? rows[0].Utc : null;

        var hist = new double[10];
        double hours95 = 0, dataHours = 0;
        var inUse = new List<(int Pct, double Hours)>();

        for (int i = 1; i < rows.Count; i++)
        {
            var a = rows[i - 1]; var b = rows[i];
            if (!Counts(a, b)) continue;
            double h = (b.Utc - a.Utc).TotalHours;
            hist[Band(a.Pct)] += h;
            dataHours += h;
            if (a.OnAc && a.Pct >= 95) hours95 += h;
            if (!a.OnAc) inUse.Add((a.Pct, h));
        }

        // Deep drains: separate stretches below 10% on battery.
        int deep = 0;
        bool wasDeep = false;
        foreach (var r in rows)
        {
            bool d = !r.OnAc && r.Pct < 10;
            if (d && !wasDeep) deep++;
            wasDeep = d;
        }

        // Hourly rollups cover the time before the first raw row.
        DateTime? approx = null;
        DateTime? firstData = rawStart;
        var old = rollups.Where(h => h.HourUtc >= from && (rawStart is null || h.HourUtc.AddHours(1) <= rawStart)).OrderBy(h => h.HourUtc).ToList();
        if (old.Count > 0)
        {
            approx = rawStart ?? nowUtc;
            if (firstData is null || old[0].HourUtc < firstData) firstData = old[0].HourUtc;
            DateTime? prevHour = null; bool prevDeep = false;
            foreach (var h in old)
            {
                double mins = h.BatteryMinutes + h.AcMinutes;
                dataHours += mins / 60.0;
                if (h.MinPct >= 95) hours95 += h.AcMinutes / 60.0;
                int lo = Math.Clamp(Math.Min(h.MinPct, h.MaxPct), 0, 100), hi = Math.Clamp(Math.Max(h.MinPct, h.MaxPct), 0, 100);
                double span = hi - lo + 1;
                for (int p = lo; p <= hi; p++) hist[Band(p)] += mins / 60.0 / span;
                if (h.BatteryMinutes > 0) inUse.Add(((h.StartPct + h.EndPct) / 2, h.BatteryMinutes / 60.0));
                bool d = h.BatteryMinutes > 0 && h.MinPct < 10;
                bool contiguous = prevHour is { } ph && h.HourUtc - ph <= TimeSpan.FromHours(1);
                if (d && !(prevDeep && contiguous)) deep++;
                prevDeep = d; prevHour = h.HourUtc;
            }
        }

        // Sessions (raw rows only).
        var sessions = new List<ChargeSessionDto>();
        double chargeMwhSum = 0, chargeHours = 0;
        var to90 = new List<double>();
        int i0 = 0;
        while (i0 < rows.Count)
        {
            if (!rows[i0].OnAc) { i0++; continue; }
            int j = i0;
            while (j + 1 < rows.Count && rows[j + 1].OnAc) j++;
            var first = rows[i0]; var last = rows[j];
            double at95 = 0;
            double? reach90 = null;
            // The last pair runs to the first row on battery: the laptop was still on the charger until then.
            for (int k = i0; k <= Math.Min(j + 1, rows.Count - 1); k++)
            {
                if (k <= j && first.Pct < 90 && reach90 is null && rows[k].Pct >= 90) reach90 = (rows[k].Utc - first.Utc).TotalMinutes;
                if (k == i0) continue;
                var a = rows[k - 1]; var b = rows[k];
                if (!Counts(a, b)) continue;
                double h = (b.Utc - a.Utc).TotalHours;
                if (a.Pct >= 95) at95 += h * 60;
                if (a.RateMw is int rate && rate > 0 && a.Pct < 90) { chargeMwhSum += rate * h; chargeHours += h; }
            }
            if (reach90 is double r90) to90.Add(r90);
            double onCharger = (last.Utc - first.Utc).TotalMinutes;
            if (onCharger >= 2) sessions.Add(new ChargeSessionDto(first.Utc, first.Pct, last.Pct, Math.Round(onCharger, 1), Math.Round(at95, 1)));
            i0 = j + 1;
        }
        sessions.Reverse(); // newest first

        // Usual range: 10th and 90th percentile of the charge while in use (time weighted).
        int? low = null, high = null;
        double total = inUse.Sum(x => x.Hours);
        if (total >= 0.25)
        {
            double acc = 0; double p10 = 0.1 * total, p90 = 0.9 * total;
            foreach (var (pct, h) in inUse.OrderBy(x => x.Pct))
            {
                if (low is null && acc + h >= p10) low = pct;
                if (high is null && acc + h >= p90) high = pct;
                acc += h;
            }
        }

        double spanDays = firstData is { } fd ? Math.Clamp((nowUtc - fd).TotalDays, 1, days) : days;
        double perWeek = hours95 / spanDays * 7.0;

        return new ChargingDto(days, from, nowUtc, Math.Round(dataHours, 2), Math.Round(hours95, 2), Math.Round(perWeek, 2), deep,
            sessions.Count, sessions.Take(30).ToList(), low, high,
            chargeHours > 0 ? Math.Round(chargeMwhSum / chargeHours, 0) : null,
            to90.Count > 0 ? Math.Round(to90.Average(), 1) : null,
            hist.Select(h => Math.Round(h, 2)).ToList(), perWeek >= RecommendHoursPerWeek, approx,
            ChargeSpeed.AvgDischargeMw(rows), ChargeSpeed.LearnLimit(rows), ChargeSpeed.HoursHeld(rows));
    }

    /// <summary>
    /// The weekly reminder: when the last 7 days held at least 10 h at 95% or more on the charger, at most once per 7 days.
    /// Stores the time in meta when it fires.
    /// </summary>
    public static AlertDto? Reminder(ChargingDto week, DateTime nowUtc, IMetaStore meta)
    {
        if (week.HoursAt95 < RecommendHoursPerWeek) return null;
        if (DateTime.TryParse(meta.GetMeta(ReminderKey), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var last)
            && nowUtc - last < TimeSpan.FromDays(7)) return null;
        meta.SetMeta(ReminderKey, nowUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return new AlertDto(nowUtc, "charging_habit", 0, "Battery",
            $"The laptop sat at 95% or more on the charger for {week.HoursAt95:0} h in the last 7 days. " +
            "Conservation Mode in Lenovo Vantage holds the charge at about 80% while plugged in and slows wear.");
    }
}
