using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace BatteryMonitor.Shared;

/// <summary>One capacity reading from the report history. Day is the local start date, yyyy-MM-dd.</summary>
public sealed record CapacityEntry(string Day, int DesignMwh, int FullMwh, int? Cycles);

public sealed record BatteryReport(string? Model, string? Manufacturer, string? Chemistry, int DesignMwh, int FullMwh,
    int? Cycles, DateTime? ScanUtc, List<CapacityEntry> History);

/// <summary>Parses the XML written by <c>powercfg /batteryreport /xml</c>. Pure, no I/O.</summary>
public static class BatteryReportParser
{
    /// <summary>Returns null when the text is not a battery report or no battery with a design capacity is listed.</summary>
    public static BatteryReport? Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (XmlException) { return null; }

        static string? Text(XElement? e, string name) =>
            e?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } v ? v : null;
        static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

        var battery = doc.Descendants().Where(e => e.Name.LocalName == "Battery")
            .FirstOrDefault(b => Int(Text(b, "DesignCapacity")) > 0);
        if (battery is null) return null;
        int design = Int(Text(battery, "DesignCapacity")) ?? 0;
        int full = Int(Text(battery, "FullChargeCapacity")) ?? 0;
        if (full <= 0) return null;

        DateTime? scan = null;
        var scanText = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ScanTime")?.Value.Trim();
        if (DateTime.TryParse(scanText, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var st)) scan = st;

        var history = new List<CapacityEntry>();
        foreach (var h in doc.Descendants().Where(e => e.Name.LocalName == "HistoryEntry"))
        {
            string? start = (string?)h.Attribute("LocalStartDate") ?? (string?)h.Attribute("StartDate");
            int? d = Int((string?)h.Attribute("DesignCapacity")), f = Int((string?)h.Attribute("FullChargeCapacity"));
            if (start is null || start.Length < 10 || d is not > 0 || f is not > 0) continue;
            history.Add(new CapacityEntry(start[..10], d.Value, f.Value, Int((string?)h.Attribute("CycleCount"))));
        }

        return new BatteryReport(Text(battery, "Id"), Text(battery, "Manufacturer"), Chemistry(Text(battery, "Chemistry")),
            design, full, Int(Text(battery, "CycleCount")), scan, history);
    }

    private static string? Chemistry(string? c) => c?.ToUpperInvariant() switch
    {
        "LIP" => "Li-polymer",
        "LION" => "Li-ion",
        "NIMH" => "NiMH",
        "PBAC" => "Lead acid",
        null => null,
        _ => c,
    };
}

/// <summary>A stored capacity reading.</summary>
public sealed record HealthRow(string Day, int DesignMwh, int FullMwh, int? Cycles);

/// <summary>Builds the health reply from stored readings. Pure.</summary>
public static class HealthSummary
{
    public const string MetaKey = "health_meta";
    public const string ErrorKey = "health_error";
    public const string LastDayKey = "health_last_day";

    public sealed record StoredMeta(string? Model, string? Manufacturer, string? Chemistry, DateTime? ReportUtc);

    public static string SerializeMeta(StoredMeta m) => JsonSerializer.Serialize(m, PipeProtocol.Json);

    public static HealthDto Build(IReadOnlyList<HealthRow> rows, string? metaJson, string? error)
    {
        StoredMeta? meta = null;
        if (!string.IsNullOrEmpty(metaJson))
            try { meta = JsonSerializer.Deserialize<StoredMeta>(metaJson, PipeProtocol.Json); } catch (JsonException) { }

        if (rows.Count == 0) return new HealthDto(false, null, new List<HealthMonthDto>(), meta?.ReportUtc, error);

        var sorted = rows.OrderBy(r => r.Day, StringComparer.Ordinal).ToList();
        var last = sorted[^1];
        double Pct(HealthRow r) => Math.Round(100.0 * r.FullMwh / r.DesignMwh, 1);

        double? lost = null;
        if (DateTime.TryParseExact(last.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastDay))
        {
            string cutoff = lastDay.AddDays(-183).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var old = sorted.LastOrDefault(r => string.CompareOrdinal(r.Day, cutoff) <= 0);
            if (old is not null) lost = Math.Round(Pct(last) - Pct(old), 1);
        }

        var months = new List<HealthMonthDto>();
        foreach (var g in sorted.GroupBy(r => r.Day[..7]).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var r = g.Last();
            double? change = months.Count > 0 ? Math.Round(Pct(r) - months[^1].PercentOfDesign, 1) : null;
            months.Add(new HealthMonthDto(g.Key, r.DesignMwh, r.FullMwh, r.Cycles, Pct(r), change));
        }

        var cur = new HealthCurrentDto(last.Day, last.DesignMwh, last.FullMwh, last.Cycles, Pct(last), lost,
            meta?.Model, meta?.Manufacturer, meta?.Chemistry);
        return new HealthDto(true, cur, months, meta?.ReportUtc, error);
    }
}
