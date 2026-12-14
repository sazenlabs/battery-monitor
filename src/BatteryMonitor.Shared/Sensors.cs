namespace BatteryMonitor.Shared;

/// <summary>One CPU core: its clock, its effective clock (averaged over sleep states) and its power.</summary>
public sealed record CoreSensorDto(int N, double? ClockMhz, double? EffectiveMhz, double? PowerW);

/// <summary>
/// CPU temperature, power and clocks, read by the service through LibreHardwareMonitorLib and the PawnIO driver.
/// State: ok; no_driver (PawnIO is not installed or not running); no_access (the reader is not elevated, e.g. a dev
/// run); unsupported (no CPU sensors found); error.
/// </summary>
public sealed record SensorsDto(string State, string? Note, string? CpuName, double? TempC, double? PackageW,
    double? AvgClockMhz, double? AvgEffectiveMhz, IReadOnlyList<CoreSensorDto> Cores, DateTime Utc)
{
    /// <summary>Fan speed from the ThinkPad's embedded controller; 0 when the fan is off, null when not available.</summary>
    public int? FanRpm { get; init; }
}

/// <summary>Saved CPU temperature and package power, one row per collector sample.</summary>
public sealed record SensorPoint(DateTime Utc, double? TempC, double? PackageW);

/// <summary>Points as [utcIso, tempC, packageW]; each point is the hottest reading in its bucket.</summary>
public sealed record SensorSeriesDto(IReadOnlyList<object?[]> Points);

/// <summary>A sensor reading as LibreHardwareMonitor names it, decoupled from its types so the mapping can be tested.</summary>
public sealed record RawSensor(string Type, string Name, float? Value);

public static class Sensors
{
    /// <summary>The official PawnIO site, where its signed installer is published.</summary>
    public const string PawnIoUrl = "https://pawnio.eu/";

    /// <summary>
    /// Builds the DTO from the CPU's raw sensors. LibreHardwareMonitor names them "Core (Tctl/Tdie)" (AMD),
    /// "CPU Package" / "Core Max" (Intel) for temperature, "Package" / "CPU Package" for power,
    /// "Core #N" / "Core #N (Effective)" for clocks and "Core #N (SMU)" / "Core #N" for power per core.
    /// Readings that are 0 or missing count as not available (without admin rights the driver returns zeros).
    /// </summary>
    public static SensorsDto Map(string? cpuName, IEnumerable<RawSensor> raw, DateTime utc)
    {
        var list = raw.ToList();
        double? Val(RawSensor? s) => s?.Value is float v && v > 0 && !float.IsNaN(v) ? Math.Round(v, 2) : null;
        RawSensor? Find(string type, params string[] names) =>
            names.Select(n => list.FirstOrDefault(s => s.Type == type && s.Name == n)).FirstOrDefault(s => s is not null);

        var temp = Val(Find("Temperature", "Core (Tctl/Tdie)", "Core (Tctl)", "CPU Package", "Core Max", "Core Average"));
        var pkg = Val(Find("Power", "Package", "CPU Package"));
        var avg = Val(Find("Clock", "Cores (Average)"));
        var avgEff = Val(Find("Clock", "Cores (Average Effective)"));

        var cores = new List<CoreSensorDto>();
        for (var n = 1; n <= 256; n++)
        {
            var clock = Find("Clock", $"Core #{n}");
            var eff = Find("Clock", $"Core #{n} (Effective)");
            var pw = Find("Power", $"Core #{n} (SMU)", $"Core #{n}");
            if (clock is null && eff is null && pw is null) break;
            cores.Add(new CoreSensorDto(n, Val(clock), Val(eff), Val(pw)));
        }

        if (list.Count == 0)
            return new SensorsDto("unsupported", "No CPU sensors were found on this computer.", cpuName, null, null, null, null, cores, utc);
        if (temp is null && pkg is null && avg is null)
            return new SensorsDto("no_access", "The sensors read as zero. Reading them needs administrator rights, which the installed service has.",
                cpuName, null, null, null, null, cores, utc);
        return new SensorsDto("ok", null, cpuName, temp, pkg, avg, avgEff, cores, utc);
    }

    /// <summary>
    /// Reduces saved points to at most <paramref name="maxPoints"/> buckets over [from, to); each bucket keeps its
    /// highest temperature and highest power, so short heat spikes stay visible when zoomed out.
    /// </summary>
    public static IReadOnlyList<SensorPoint> Downsample(IReadOnlyList<SensorPoint> pts, DateTime from, DateTime to, int maxPoints)
    {
        if (maxPoints < 2 || pts.Count <= maxPoints || to <= from) return pts;
        var span = (to - from).Ticks / (double)maxPoints;
        var outp = new List<SensorPoint>(maxPoints);
        foreach (var g in pts.GroupBy(p => (long)Math.Floor((p.Utc - from).Ticks / span)))
        {
            var temp = g.Max(p => p.TempC);
            var pw = g.Max(p => p.PackageW);
            var at = g.FirstOrDefault(p => p.TempC == temp)?.Utc ?? g.First().Utc;
            outp.Add(new SensorPoint(at, temp, pw));
        }
        return outp;
    }
}
