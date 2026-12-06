namespace BatteryMonitor.Shared;

/// <summary>If this process were closed, the battery would last GainMinutes longer. Watts is an ESTIMATE.</summary>
public sealed record WhatIfDto(string Name, int Pid, double Watts, double GainMinutes);

public sealed record HealthCurrentDto(string Day, int DesignMwh, int FullMwh, int? Cycles, double PercentOfDesign,
    double? LostLast6MonthsPct, string? Model, string? Manufacturer, string? Chemistry);

/// <summary>The last reading of one calendar month. ChangePct is the change in percent-of-design since the month before.</summary>
public sealed record HealthMonthDto(string Month, int DesignMwh, int FullMwh, int? Cycles, double PercentOfDesign, double? ChangePct);

public sealed record HealthDto(bool HasData, HealthCurrentDto? Current, List<HealthMonthDto> Months, DateTime? LastReportUtc, string? Error)
{
    /// <summary>Capacity worked out from the app's own discharge readings; null until there is enough.</summary>
    public MeasuredHealthDto? Measured { get; init; }
    /// <summary>Set when the battery's own full-charge figure has not changed for months of use.</summary>
    public StaleGaugeDto? StaleGauge { get; init; }
}

public sealed record ChargeSessionDto(DateTime PluggedInUtc, int FromPct, int ToPct, double MinutesOnCharger, double MinutesAt95);

/// <summary>
/// Charging habits over Days days. Histogram holds hours per 10% band (0-9, 10-19, ... 90-100). When the period reaches
/// back past the raw samples, ApproxBeforeUtc says where the hourly summaries take over (sessions are not listed before it).
/// AvgDischargeMw is the average draw while awake on battery; ChargeLimitPct the level where charging stops on the charger
/// (see ChargeSpeed.LearnLimit); HoursHeld the time spent paused there. All three come from raw samples only.
/// </summary>
public sealed record ChargingDto(int Days, DateTime FromUtc, DateTime ToUtc, double DataHours, double HoursAt95,
    double HoursAt95PerWeek, int DeepDrains, int SessionCount, List<ChargeSessionDto> Sessions,
    int? UsualLowPct, int? UsualHighPct, double? AvgChargeMw, double? MinutesTo90, List<double> Histogram,
    bool Recommend, DateTime? ApproxBeforeUtc, double? AvgDischargeMw = null, int? ChargeLimitPct = null, double HoursHeld = 0);

/// <summary>Screen on, screen off while awake, and asleep. Known is false until screen events have been recorded.</summary>
public sealed record ScreenSplitDto(bool Known, double OnSeconds, double OnMwh, double OffAwakeSeconds, double OffAwakeMwh,
    double AsleepSeconds, double AsleepMwh);

/// <summary>One hour of history, kept for a year. HourUtc is the start of the hour; How is the local hour of week (Monday 00:00 = 0).</summary>
public sealed record HourRollup(DateTime HourUtc, int How, double BatteryMinutes, double AcMinutes, double PctDropOnBattery,
    double EnergyMwh, double? PctPerHour, int StartPct, int EndPct, int MaxPct, int MinPct);

public sealed record AppHourEnergy(DateTime HourUtc, string App, double EnergyMwh);

/// <summary>Where the unusual-drain rule reads its baseline from (the database in production, a fake in tests).</summary>
public interface IRollupSource
{
    List<HourRollup> Hours(DateTime fromUtc);
    List<AppHourEnergy> AppEnergy(DateTime fromUtc);
}

/// <summary>One raw battery row for charging analysis.</summary>
public sealed record ChargeRow(DateTime Utc, int Pct, bool OnAc, int? RateMw);

// ---- Stage 5b: weekly report and export ----

public sealed record WeekLine(string Name, double SharePct);
public sealed record WeekDay(string Label, double Wh);

/// <summary>
/// Everything one weekly report shows. WeekStart is the local Monday ("yyyy-MM-dd"), Label reads like "23 – 29 Nov".
/// Lines are shares of the energy drawn from the battery (the baseline first, then the top apps); all of it is an ESTIMATE.
/// </summary>
public sealed record WeekData(string WeekStart, string Label, double DrawnWh, double? AvgDrainPctPerHour, double SleepLostPct,
    int SleepCount, int UnusualCount, double? HealthPct, double? HealthChangePct, List<WeekLine> Lines, List<WeekDay> Days,
    DateTime GeneratedUtc);

public sealed record ReportEntryDto(string WeekStart, string Label, string Path, long Bytes);
public sealed record ReportsListDto(List<ReportEntryDto> Reports, WeekData? Latest, string Dir);
public sealed record ReportGetDto(bool Ok, string Message, ReportEntryDto? Entry, WeekData? Summary);

/// <summary>Rows for the CSV the tray writes. Each row is an array of values in column order.</summary>
public sealed record ExportDto(List<string> Columns, List<object?[]> Rows);
