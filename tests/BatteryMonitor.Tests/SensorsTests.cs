using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public class SensorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-sensors-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // As LibreHardwareMonitor 0.9.6 reports them on the Ryzen 5 5625U, with admin rights.
    private static List<RawSensor> Ryzen() =>
    [
        new("Power", "Package", 15.9f),
        new("Clock", "Cores (Average)", 3511f),
        new("Clock", "Cores (Average Effective)", 1123f),
        new("Clock", "Core #1", 3354f), new("Clock", "Core #1 (Effective)", 1436f), new("Power", "Core #1 (SMU)", 2.64f),
        new("Clock", "Core #2", 4217f), new("Clock", "Core #2 (Effective)", 1558.5f), new("Power", "Core #2 (SMU)", 2.75f),
        new("Temperature", "Core (Tctl/Tdie)", 84.375f),
        new("Load", "CPU Total", 38f),
    ];

    [Fact]
    public void Map_reads_temperature_power_clocks_and_cores()
    {
        var d = Sensors.Map("AMD Ryzen 5 5625U", Ryzen(), T0);
        Assert.Equal("ok", d.State);
        Assert.Equal(84.38, d.TempC);
        Assert.Equal(15.9, d.PackageW!.Value, 1);
        Assert.Equal(3511, d.AvgClockMhz);
        Assert.Equal(1123, d.AvgEffectiveMhz);
        Assert.Equal(2, d.Cores.Count);
        Assert.Equal(new CoreSensorDto(2, 4217, 1558.5, 2.75), d.Cores[1] with { PowerW = Math.Round(d.Cores[1].PowerW!.Value, 2) });
    }

    [Fact]
    public void Map_all_zero_means_no_access()
    {
        // Without admin rights the driver answers with zeros (seen in a non-elevated run).
        var zero = Ryzen().Select(s => s with { Value = s.Type == "Load" ? s.Value : 0f }).ToList();
        var d = Sensors.Map("AMD", zero, T0);
        Assert.Equal("no_access", d.State);
        Assert.Null(d.TempC);
    }

    [Fact]
    public void Map_intel_names()
    {
        var d = Sensors.Map("Intel", [new("Temperature", "CPU Package", 70f), new("Power", "CPU Package", 9f), new("Power", "Core #1", 0f)], T0);
        Assert.Equal("ok", d.State);
        Assert.Equal(70, d.TempC);
        Assert.Equal(9, d.PackageW);
        Assert.Single(d.Cores);
    }

    [Fact]
    public void Map_no_sensors_is_unsupported()
    {
        Assert.Equal("unsupported", Sensors.Map(null, [], T0).State);
    }

    [Fact]
    public void Downsample_keeps_the_hottest_reading_per_bucket()
    {
        var pts = Enumerable.Range(0, 100).Select(i => new SensorPoint(T0.AddSeconds(30 * i), i == 37 ? 99 : 60, 10)).ToList();
        var d = Sensors.Downsample(pts, T0, T0.AddSeconds(3000), 10);
        Assert.Equal(10, d.Count);
        Assert.Contains(d, p => p.TempC == 99 && p.Utc == T0.AddSeconds(30 * 37));
    }

    [Fact]
    public void Db_saves_reads_and_purges_sensor_rows()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        db.InsertSensor(T0, 84.4, 15.9);
        db.InsertSensor(T0.AddSeconds(30), null, 12);
        db.InsertSensor(T0.AddDays(-20), 50, 5);
        var s = db.SensorSeries(T0.AddMinutes(-1), T0.AddMinutes(1), 600);
        Assert.Equal(2, s.Count);
        Assert.Equal(84.4, s[0].TempC);
        Assert.Null(s[1].TempC);
        db.PurgeOlderThan(T0);
        Assert.Equal(2, db.Count("sensor_samples"));
    }
}
