namespace BatteryMonitor.Shared;

/// <summary>One live reading for the speed window.</summary>
public sealed record SpeedPoint(DateTime Utc, int Pct, bool OnAc, int? RateMw, int? RemainingMwh);

/// <summary>
/// Live charge or discharge speed. State is one of:
/// charging, held (on the charger, battery paused below full: the charge limit), full, weak_charger (on the charger
/// but the battery still goes down), discharging, unknown.
/// SpeedMw is signed (negative = going down). PctPerHour is SpeedMw as a share of the full capacity.
/// TargetPct and MinutesToTarget are set while charging: the charge limit (or 100) and the time to reach it.
/// </summary>
public sealed record LiveSpeedDto(string State, int? SpeedMw, double? PctPerHour, int? LimitPct, int? TargetPct, double? MinutesToTarget);

/// <summary>Charge and discharge speed, and the charge limit learned from history. Pure.</summary>
public static class ChargeSpeed
{
    /// <summary>Speeds are averaged over this much of the latest unbroken run on the same power source.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    /// <summary>Below this the battery counts as idle (the battery reports exactly 0 when the charge limit holds it).</summary>
    public const int IdleMw = 300;
    /// <summary>A pause on the charger counts toward the limit only when it lasts this long.</summary>
    public static readonly TimeSpan HeldMin = TimeSpan.FromMinutes(10);

    public static LiveSpeedDto Live(IReadOnlyList<SpeedPoint> points, int? fullMwh, int? limitPct)
    {
        if (points.Count == 0) return new LiveSpeedDto("unknown", null, null, limitPct, null, null);
        var last = points[^1];

        // Energy change over the run on the same power source, at most Window long; the reported rate until 2 minutes exist.
        SpeedPoint first = last;
        for (int i = points.Count - 2; i >= 0; i--)
        {
            var p = points[i];
            if (p.OnAc != last.OnAc || p.Utc < last.Utc - Window || p.RemainingMwh is null) break;
            first = p;
        }
        int? speed = last.RateMw;
        double hours = (last.Utc - first.Utc).TotalHours;
        if (hours * 60 >= 2 && first.RemainingMwh is int r0 && last.RemainingMwh is int r1)
        {
            var measured = (int)Math.Round((r1 - r0) / hours);
            // A battery paused at the limit reports 0 and may tick a few mWh: keep the reported 0.
            speed = last.RateMw == 0 && Math.Abs(measured) < IdleMw * 3 ? 0 : measured;
        }

        string state;
        if (!last.OnAc) state = speed is null ? "unknown" : "discharging";
        else if (speed is not int s) state = "unknown";
        else if (s > IdleMw) state = "charging";
        else if (s < -IdleMw) state = "weak_charger";
        else state = last.Pct >= 99 ? "full" : "held";

        double? pctH = speed is int sp && fullMwh is int f && f > 0 ? Math.Round(sp * 100.0 / f, 1) : null;

        int? target = null; double? minutes = null;
        if (state == "charging")
        {
            target = limitPct is int l && l > last.Pct ? l : 100;
            if (fullMwh is int f2 && f2 > 0 && last.RemainingMwh is int rem && speed is int sp2 && sp2 > 0)
            {
                double need = target.Value / 100.0 * f2 - rem;
                minutes = need > 0 ? Math.Round(need / sp2 * 60.0, 1) : 0;
            }
        }
        return new LiveSpeedDto(state, speed, pctH, limitPct, target, minutes);
    }

    /// <summary>
    /// The charge limit: the level at which charging stopped on the charger and stayed paused for 10 minutes or more,
    /// below 99 %. The most common such level wins; a tie goes to the most recent. Null when it never happened.
    /// </summary>
    public static int? LearnLimit(IReadOnlyList<ChargeRow> rows)
    {
        var stops = new List<(DateTime Utc, int Pct)>();
        for (int i = 1; i < rows.Count; i++)
        {
            var prev = rows[i - 1]; var cur = rows[i];
            // Charging that stopped: rising before, idle now, still on the charger.
            if (!(prev.OnAc && cur.OnAc && prev.RateMw > IdleMw && cur.RateMw is int r && Math.Abs(r) <= IdleMw)) continue;
            if (cur.Pct < 50 || cur.Pct >= 99) continue;
            int j = i;
            while (j + 1 < rows.Count && rows[j + 1].OnAc && rows[j + 1].RateMw is int rj && Math.Abs(rj) <= IdleMw
                   && rows[j + 1].Utc - rows[j].Utc <= TimeSpan.FromMinutes(10)) j++;
            if (rows[j].Utc - cur.Utc < HeldMin) continue;
            stops.Add((cur.Utc, Math.Max(prev.Pct, cur.Pct)));
        }
        if (stops.Count == 0) return null;
        return stops.GroupBy(s => s.Pct)
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(s => s.Utc))
            .First().Key;
    }

    /// <summary>Average discharge in mW while awake on battery (gaps over 10 minutes, such as sleep, are left out). Null with under 15 minutes.</summary>
    public static double? AvgDischargeMw(IReadOnlyList<ChargeRow> rows)
    {
        double mwh = 0, h = 0;
        for (int i = 1; i < rows.Count; i++)
        {
            var a = rows[i - 1]; var b = rows[i];
            var dt = b.Utc - a.Utc;
            if (a.OnAc || b.OnAc || dt <= TimeSpan.Zero || dt > TimeSpan.FromMinutes(10)) continue;
            if (a.RateMw is not int r || r >= 0) continue;
            mwh += -r * dt.TotalHours; h += dt.TotalHours;
        }
        return h * 60 >= 15 ? Math.Round(mwh / h, 0) : null;
    }

    /// <summary>Hours spent on the charger with the battery paused below 99 % (held at the charge limit).</summary>
    public static double HoursHeld(IReadOnlyList<ChargeRow> rows)
    {
        double h = 0;
        for (int i = 1; i < rows.Count; i++)
        {
            var a = rows[i - 1]; var b = rows[i];
            var dt = b.Utc - a.Utc;
            if (!a.OnAc || !b.OnAc || dt <= TimeSpan.Zero || dt > TimeSpan.FromMinutes(10)) continue;
            if (a.RateMw is int r && Math.Abs(r) <= IdleMw && a.Pct is >= 50 and < 99) h += dt.TotalHours;
        }
        return Math.Round(h, 2);
    }
}
