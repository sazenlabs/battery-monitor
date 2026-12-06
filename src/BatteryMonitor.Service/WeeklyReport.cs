using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>Pure parts of the weekly report: when a week is due, its label and file name, and the HTML.</summary>
public static partial class WeeklyReport
{
    public const string MetaKey = "weekly_last_week";
    public static readonly TimeSpan DueAt = TimeSpan.FromHours(9);
    public const string SummaryId = "bm-summary";

    /// <summary>
    /// The Monday of the newest week whose report is due at <paramref name="nowLocal"/>. A week (Monday to Sunday) is due on the
    /// next Monday at 09:00 local; before that the week before is the newest one due.
    /// </summary>
    public static DateTime DueWeekStart(DateTime nowLocal)
    {
        var monday = nowLocal.Date.AddDays(-(((int)nowLocal.DayOfWeek + 6) % 7));
        return nowLocal >= monday + DueAt ? monday.AddDays(-7) : monday.AddDays(-14);
    }

    /// <summary>The week to write now, or null when its report was already made (<paramref name="lastDone"/> is a "yyyy-MM-dd" Monday).</summary>
    public static DateTime? WeekToGenerate(DateTime nowLocal, string? lastDone)
    {
        var week = DueWeekStart(nowLocal);
        return string.Equals(lastDone, Key(week), StringComparison.Ordinal) ? null : week;
    }

    public static string Key(DateTime mondayLocal) => mondayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string FileName(DateTime mondayLocal) => $"week-{Key(mondayLocal)}.html";

    /// <summary>"23 – 29 Nov", or "28 Dec – 3 Jan" across a month end.</summary>
    public static string Label(DateTime mondayLocal)
    {
        var end = mondayLocal.AddDays(6);
        string Mon(DateTime d) => d.ToString("MMM", CultureInfo.InvariantCulture);
        return mondayLocal.Month == end.Month
            ? $"{mondayLocal.Day} – {end.Day} {Mon(end)}"
            : $"{mondayLocal.Day} {Mon(mondayLocal)} – {end.Day} {Mon(end)}";
    }


    [GeneratedRegex(@"<script type=""application/json"" id=""bm-summary"">(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex SummaryPattern();

    /// <summary>The summary figures stored inside a report's HTML, or null.</summary>
    public static WeekData? ParseSummary(string? html)
    {
        var m = SummaryPattern().Match(html ?? "");
        if (!m.Success) return null;
        try { return JsonSerializer.Deserialize<WeekData>(m.Groups[1].Value, PipeProtocol.Json); }
        catch (JsonException) { return null; }
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string N(double v, int d = 1) => v.ToString("F" + d, CultureInfo.InvariantCulture);
    private static string Signed(double v) => (v < 0 ? "−" : v > 0 ? "+" : "") + Math.Abs(v).ToString("F1", CultureInfo.InvariantCulture) + "%";

    /// <summary>A self-contained HTML report. No scripts run; the summary is embedded as JSON so the dashboard can show it.</summary>
    public static string Build(WeekData w)
    {
        var sb = new StringBuilder(8192);
        sb.Append("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark">
            """);
        sb.Append("<title>Battery report, ").Append(H(w.Label)).Append("</title>\n<style>\n");
        sb.Append("""
            :root{--paper:#f6f4ef;--sheet:#fbfaf6;--ink:#1c1d21;--ink-2:#4d4e55;--ink-3:#616268;--hair:#ddd8cc;--credit:#2d6a4f;--debit:#c8553d;--debit-ink:#a63e28}
            @media (prefers-color-scheme:dark){:root{--paper:#18191c;--sheet:#1c1d21;--ink:#ece8df;--ink-2:#bdb8ad;--ink-3:#9a968c;--hair:#2f302f;--credit:#6fbf95;--debit:#e98a72;--debit-ink:#f0a08a}}
            *{box-sizing:border-box;margin:0;padding:0}
            body{font-family:"Archivo","Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;font-size:14px;line-height:1.45;color:var(--ink);background:var(--paper);font-variant-numeric:tabular-nums;padding:32px 16px}
            main{max-width:860px;margin:0 auto;border:1px solid var(--ink);background:var(--sheet);padding:32px}
            h1{font-size:28px;font-weight:700;letter-spacing:-.01em}
            h2{font-size:12px;font-weight:600;letter-spacing:.08em;text-transform:uppercase;color:var(--ink-3);margin-bottom:8px}
            .muted{color:var(--ink-3);font-size:13px;margin-top:4px}
            .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(300px,1fr));gap:32px;margin-top:24px}
            .row{display:flex;justify-content:space-between;gap:16px;padding:7px 0;border-bottom:1px dotted var(--hair)}
            .row .v{font-weight:600;white-space:nowrap}
            .row .db{color:var(--debit-ink)}
            .bar{height:6px;background:var(--hair);margin:-3px 0 6px}.bar i{display:block;height:100%;background:var(--ink)}
            svg{display:block;width:100%;height:auto;margin-top:8px}
            .note{font-size:12px;color:var(--ink-3);margin-top:24px}
            """);
        sb.Append("</style></head><body><main>\n");
        sb.Append("<h1>Week of ").Append(H(w.Label)).Append("</h1>\n");
        sb.Append("<p class=\"muted\">Battery Monitor weekly statement · made ")
          .Append(H(w.GeneratedUtc.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture))).Append("</p>\n");

        sb.Append("<div class=\"grid\"><div>\n");
        Row(sb, "Drawn from battery", N(w.DrawnWh) + " Wh");
        Row(sb, "Average drain on battery", w.AvgDrainPctPerHour is double d ? N(d) + "%/h" : "–");
        Row(sb, "Lost while asleep", w.SleepCount == 0 ? "no sleeps recorded" : $"{N(w.SleepLostPct, 0)}% over {w.SleepCount} sleep{(w.SleepCount == 1 ? "" : "s")}");
        Row(sb, "Unusual drain events", w.UnusualCount.ToString(CultureInfo.InvariantCulture), w.UnusualCount > 0 ? "db" : "");
        Row(sb, "Health", w.HealthPct is double hp ? N(hp, 0) + "%" + (w.HealthChangePct is double hc ? $" ({Signed(hc)})" : "") : "no reading");
        sb.Append("</div><div><h2>Top lines</h2>\n");
        if (w.Lines.Count == 0) sb.Append("<p class=\"muted\">No energy was attributed this week.</p>\n");
        foreach (var l in w.Lines)
        {
            sb.Append("<div class=\"row\"><span>").Append(H(l.Name)).Append("</span><span class=\"v\">").Append(N(l.SharePct, 0)).Append("%</span></div>");
            sb.Append("<div class=\"bar\"><i style=\"width:").Append(N(Math.Clamp(l.SharePct, 0, 100), 0)).Append("%\"></i></div>\n");
        }
        sb.Append("</div></div>\n");

        sb.Append("<h2 style=\"margin-top:32px\">Energy drawn per day, Wh</h2>\n").Append(Chart(w.Days)).Append('\n');
        sb.Append("<p class=\"note\">Energy is measured at the battery. How it is split between apps is an estimate. The baseline is the share of the screen and idle that no single process owns.</p>\n");
        var json = JsonSerializer.Serialize(w, PipeProtocol.Json).Replace("</", "<\\/", StringComparison.Ordinal);
        sb.Append("<script type=\"application/json\" id=\"").Append(SummaryId).Append("\">").Append(json).Append("</script>\n");
        sb.Append("</main></body></html>\n");
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, string k, string v, string cls = "") =>
        sb.Append("<div class=\"row\"><span>").Append(H(k)).Append("</span><span class=\"v ").Append(cls).Append("\">").Append(H(v)).Append("</span></div>\n");

    /// <summary>A small hatched bar chart, one bar per day, as inline SVG.</summary>
    private static string Chart(List<WeekDay> days)
    {
        const int W = 520, Ht = 170, x0 = 12, bw = 56, gap = 18, baseY = 135, top = 24;
        var sb = new StringBuilder();
        sb.Append($"<svg viewBox=\"0 0 {W} {Ht}\" role=\"img\" aria-label=\"Energy drawn from the battery on each day of the week\">");
        sb.Append("<defs><pattern id=\"hh\" width=\"6\" height=\"6\" patternUnits=\"userSpaceOnUse\" patternTransform=\"rotate(45)\"><line x1=\"0\" y1=\"0\" x2=\"0\" y2=\"6\" stroke=\"currentColor\" stroke-width=\"1\" opacity=\".4\"/></pattern></defs>");
        sb.Append($"<g style=\"color:var(--ink)\"><line x1=\"0\" x2=\"{W}\" y1=\"{baseY}\" y2=\"{baseY}\" stroke=\"currentColor\"/>");
        double max = Math.Max(0.1, days.Count == 0 ? 0 : days.Max(d => d.Wh));
        for (int i = 0; i < days.Count; i++)
        {
            double h = days[i].Wh / max * (baseY - top);
            int x = x0 + i * (bw + gap);
            if (h > 0.5)
                sb.Append($"<rect x=\"{x}\" y=\"{N(baseY - h)}\" width=\"{bw}\" height=\"{N(h)}\" fill=\"url(#hh)\" stroke=\"currentColor\"/>");
            sb.Append($"<text x=\"{x + bw / 2}\" y=\"{N(baseY - h - 6)}\" text-anchor=\"middle\" font-size=\"11\" font-weight=\"600\" fill=\"currentColor\">{N(days[i].Wh)}</text>");
            sb.Append($"<text x=\"{x + bw / 2}\" y=\"{baseY + 16}\" text-anchor=\"middle\" font-size=\"11\" fill=\"var(--ink-3)\">{H(days[i].Label)}</text>");
        }
        sb.Append("</g></svg>");
        return sb.ToString();
    }
}

/// <summary>Gathers a week's numbers from the database and writes the report files.</summary>
public sealed class WeeklyReportService
{
    private readonly Db _db;
    private readonly string _dir;
    private readonly TimeZoneInfo _tz;

    public WeeklyReportService(Db db, string reportsDir, TimeZoneInfo? tz = null)
    {
        _db = db;
        _dir = reportsDir;
        _tz = tz ?? TimeZoneInfo.Local;
    }

    public string Dir => _dir;

    /// <summary>Local wall time to UTC. A time skipped by a DST change (midnight in some zones) is moved an hour on.</summary>
    private DateTime ToUtc(DateTime localUnspecified)
    {
        var t = DateTime.SpecifyKind(localUnspecified, DateTimeKind.Unspecified);
        if (_tz.IsInvalidTime(t)) t = t.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(t, _tz);
    }

    /// <summary>
    /// Writes the report that is due now, once per week (tracked in meta). Called once an hour and on start. Returns the
    /// "weekly" alert, or null when nothing was written (already done, or no data for that week).
    /// </summary>
    public AlertDto? Tick(DateTime nowUtc)
    {
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), _tz);
        if (WeeklyReport.WeekToGenerate(nowLocal, _db.GetMeta(WeeklyReport.MetaKey)) is not DateTime week) return null;
        string key = WeeklyReport.Key(week);
        string path = Path.Combine(_dir, WeeklyReport.FileName(week));
        if (File.Exists(path)) { _db.SetMeta(WeeklyReport.MetaKey, key); return null; }

        _db.SetMeta(WeeklyReport.MetaKey, key); // first, so a failure below cannot repeat every hour
        var data = Gather(week, nowUtc);
        if (data is null) return null;

        Directory.CreateDirectory(_dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, WeeklyReport.Build(data), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return new AlertDto(nowUtc, "weekly", 0, "Battery",
            $"Your battery report for {data.Label} is ready. File: {path}");
    }

    /// <summary>The numbers for the week starting on <paramref name="mondayLocal"/>, or null when the service recorded no battery time in it.</summary>
    public WeekData? Gather(DateTime mondayLocal, DateTime nowUtc)
    {
        var from = ToUtc(mondayLocal);
        var to = ToUtc(mondayLocal.AddDays(7));
        var hours = _db.Hours(from).Where(h => h.HourUtc < to).ToList();
        double batMin = hours.Sum(h => h.BatteryMinutes);
        if (hours.Count == 0 || batMin <= 0) return null;

        double drainedMwh = hours.Sum(h => h.EnergyMwh);
        double? avg = batMin >= 10 ? hours.Sum(h => h.PctDropOnBattery) / (batMin / 60.0) : null;

        var sleeps = _db.SleepSessions(from, to);
        double lost = sleeps.Sum(s => Math.Max(0, s.PercentLost));

        var lines = new List<WeekLine>();
        if (drainedMwh > 0)
        {
            lines.Add(new WeekLine("Screen & system (fixed 30%)", (1 - EnergyAttribution.ProcessShare) * 100));
            lines.AddRange(_db.AppEnergy(from).Where(a => a.HourUtc < to)
                .GroupBy(a => a.App, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Mwh: g.Sum(a => a.EnergyMwh)))
                .OrderByDescending(x => x.Mwh).Take(5)
                .Select(x => new WeekLine(x.Name, x.Mwh / drainedMwh * 100)));
        }

        var days = Enumerable.Range(0, 7).Select(i =>
        {
            var d0 = mondayLocal.AddDays(i);
            var a = ToUtc(d0); var b = ToUtc(d0.AddDays(1));
            double mwh = hours.Where(h => h.HourUtc >= a && h.HourUtc < b).Sum(h => h.EnergyMwh);
            return new WeekDay(d0.ToString("ddd", CultureInfo.InvariantCulture), mwh / 1000.0);
        }).ToList();

        var health = _db.HealthRows();
        string endDay = WeeklyReport.Key(mondayLocal.AddDays(6)), startDay = WeeklyReport.Key(mondayLocal);
        double Pct(HealthRow r) => r.DesignMwh > 0 ? 100.0 * r.FullMwh / r.DesignMwh : 0;
        var last = health.LastOrDefault(r => string.CompareOrdinal(r.Day, endDay) <= 0);
        var before = health.LastOrDefault(r => string.CompareOrdinal(r.Day, startDay) < 0);
        double? healthPct = last is null ? null : Pct(last);
        double? change = last is not null && before is not null ? Pct(last) - Pct(before) : null;

        return new WeekData(startDay, WeeklyReport.Label(mondayLocal), drainedMwh / 1000.0, avg, lost, sleeps.Count,
            _db.AlertCount("unusual", from, to), healthPct, change, lines, days, nowUtc);
    }

    /// <summary>Report files, newest week first.</summary>
    public List<ReportEntryDto> List()
    {
        var list = new List<ReportEntryDto>();
        if (!Directory.Exists(_dir)) return list;
        foreach (var f in Directory.EnumerateFiles(_dir, "week-*.html"))
        {
            if (!ReportPaths.IsValid(_dir, f)) continue;
            var key = Path.GetFileNameWithoutExtension(f)["week-".Length..];
            if (!DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var monday)) continue;
            list.Add(new ReportEntryDto(key, WeeklyReport.Label(monday), f, new FileInfo(f).Length));
        }
        return list.OrderByDescending(r => r.WeekStart, StringComparer.Ordinal).ToList();
    }

    public ReportsListDto ListWithLatest()
    {
        var reports = List();
        WeekData? latest = null;
        if (reports.Count > 0)
        {
            try { latest = WeeklyReport.ParseSummary(File.ReadAllText(reports[0].Path)); }
            catch (IOException) { }
        }
        return new ReportsListDto(reports, latest, _dir);
    }

    /// <summary>The summary of one report. The path must be a report file inside the reports folder; anything else is refused.</summary>
    public ReportGetDto Get(string? path)
    {
        if (!ReportPaths.IsValid(_dir, path)) return new(false, "That is not a report file.", null, null);
        var full = Path.GetFullPath(path!);
        if (!File.Exists(full)) return new(false, "That report no longer exists.", null, null);
        var entry = List().FirstOrDefault(r => string.Equals(Path.GetFullPath(r.Path), full, StringComparison.OrdinalIgnoreCase));
        try { return new(true, "", entry, WeeklyReport.ParseSummary(File.ReadAllText(full))); }
        catch (IOException ex) { return new(false, "Could not read the report: " + ex.Message, entry, null); }
    }
}
