using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class DbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Creates_directory_and_tables_with_schema_version()
    {
        var path = Path.Combine(_dir, "nested", "data.db");
        using var db = new Db(path);

        Assert.True(File.Exists(path));
        Assert.Equal(0, db.Count("battery_samples"));
        Assert.Equal(0, db.Count("process_samples"));
        Assert.Equal(0, db.Count("power_events"));
        Assert.Equal(1, db.Count("meta"));
    }

    [Fact]
    public void Insert_and_count_round_trip()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var now = DateTime.UtcNow;

        db.InsertBattery(new BatterySample(now, 80, false, -9000, 40000, 50000), 1.5);
        db.InsertProcesses(new[]
        {
            new ProcessSample(now, 10, 1, "a.exe", @"C:\a.exe", 1.0, 5, 1024, null, 2.0),
            new ProcessSample(now, 11, 1, "svchost.exe", null, 0, 0, 2048, "Dhcp,Dnscache", 0),
        });
        db.InsertEvent(new PowerEvent(now, "ac_on", 80, null));

        Assert.Equal(1, db.Count("battery_samples"));
        Assert.Equal(2, db.Count("process_samples"));
        Assert.Equal(1, db.Count("power_events"));

        var recent = db.RecentBattery(5);
        Assert.Single(recent);
        Assert.Equal(80, recent[0].Percent);
        Assert.Equal(-9000, recent[0].RateMw);
        Assert.Equal(40000, recent[0].RemainingMwh);
    }

    [Fact]
    public void Count_rejects_unknown_table()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        Assert.Throws<ArgumentException>(() => db.Count("sqlite_master; DROP TABLE meta"));
    }

    [Fact]
    public void Purge_removes_rows_older_than_14_days_only()
    {
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var now = DateTime.UtcNow;
        var old = now.AddDays(-20);
        var recent = now.AddDays(-1);

        db.InsertBattery(new BatterySample(old, 50, false, null, null, null), 0);
        db.InsertBattery(new BatterySample(recent, 49, false, null, null, null), 0);
        db.InsertProcesses(new[]
        {
            new ProcessSample(old, 1, 0, "old.exe", null, 0, 0, 0, null, 0),
            new ProcessSample(recent, 2, 0, "new.exe", null, 0, 0, 0, null, 0),
        });

        db.PurgeOlderThan(now);

        Assert.Equal(1, db.Count("battery_samples"));
        Assert.Equal(1, db.Count("process_samples"));
        Assert.Equal(49, db.RecentBattery(10).Single().Percent);
    }
}
