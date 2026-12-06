using System.Diagnostics;
using System.Globalization;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// Reads Windows' battery report once a day (and on start when there is none for today) and stores the capacity
/// readings. The report's own history rows are imported too, so the chart has months of data on day one.
/// </summary>
public sealed class HealthService
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly Db _db;
    private readonly ILogger? _log;
    private readonly Func<string?> _runReport;
    private readonly TimeZoneInfo _tz;
    private DateTime _lastAttemptUtc = DateTime.MinValue;

    /// <param name="runReport">Returns the report XML or null. Defaults to running powercfg.</param>
    public HealthService(Db db, ILogger? log = null, Func<string?>? runReport = null, TimeZoneInfo? tz = null)
    {
        _db = db;
        _log = log;
        _runReport = runReport ?? RunPowercfg;
        _tz = tz ?? TimeZoneInfo.Local;
    }

    private string LocalDay(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _tz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>True when there is no reading for today and the last attempt was over an hour ago.</summary>
    public bool Due(DateTime nowUtc) =>
        nowUtc - _lastAttemptUtc >= RetryAfter && _db.GetMeta(HealthSummary.LastDayKey) != LocalDay(nowUtc);

    /// <summary>Runs the report and stores it. Blocks for up to 30 seconds; call it off the sampling thread.</summary>
    public bool Refresh(DateTime nowUtc)
    {
        _lastAttemptUtc = nowUtc;
        try
        {
            var xml = _runReport();
            if (xml is null) return Fail("Windows did not produce a battery report.");
            return Ingest(xml, nowUtc);
        }
        catch (Exception ex)
        {
            return Fail("The battery report failed: " + ex.Message);
        }
    }

    /// <summary>Parses a report and stores today's reading, the history rows and the battery details.</summary>
    public bool Ingest(string xml, DateTime nowUtc)
    {
        var report = BatteryReportParser.Parse(xml);
        if (report is null) return Fail("The battery report listed no battery.");

        foreach (var h in report.History)
            _db.UpsertHealth(h.Day, h.DesignMwh, h.FullMwh, h.Cycles, overwrite: false);
        var today = LocalDay(nowUtc);
        _db.UpsertHealth(today, report.DesignMwh, report.FullMwh, report.Cycles, overwrite: true);
        _db.SetMeta(HealthSummary.MetaKey, HealthSummary.SerializeMeta(
            new HealthSummary.StoredMeta(report.Model, report.Manufacturer, report.Chemistry, report.ScanUtc ?? nowUtc)));
        _db.SetMeta(HealthSummary.LastDayKey, today);
        _db.SetMeta(HealthSummary.ErrorKey, null);
        _log?.LogInformation("Battery report read: {Full} of {Design} mWh, {Cycles} cycles, {Rows} history rows",
            report.FullMwh, report.DesignMwh, report.Cycles, report.History.Count);
        return true;
    }

    private bool Fail(string message)
    {
        _db.SetMeta(HealthSummary.ErrorKey, message);
        _log?.LogWarning("{Message}", message);
        return false;
    }

    /// <summary>Runs <c>powercfg /batteryreport /xml</c> into the data folder (30 second limit) and returns the file text.</summary>
    internal static string? RunPowercfg()
    {
        var path = Path.Combine(Paths.DataDir, "batteryreport.xml");
        Directory.CreateDirectory(Paths.DataDir);
        // A report left from an earlier run must never be read as today's.
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var psi = new ProcessStartInfo("powercfg.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "/batteryreport", "/xml", "/output", path }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return null;
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)Timeout.TotalMilliseconds))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return null;
        }
        return p.ExitCode == 0 && File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
