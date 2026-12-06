using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

public class StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-storage-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    public StorageTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static ProcessSample P(int pid, long cpuMs) => new(T0, pid, 1, $"p{pid}.exe", null, 0, cpuMs, 0, null, 0);

    [Fact]
    public void Chip_energy_is_split_by_share_of_cpu_capacity()
    {
        // 30 s on 12 logical processors = 360,000 ms of capacity; 100 mWh measured at the chip.
        var r = EnergyAttribution.AttributeChip([P(10, 36_000), P(11, 18_000), P(12, 0)], 100, 30_000, 12);
        Assert.Equal(10, r[0].ChipMwh, 6);  // a tenth of the capacity
        Assert.Equal(5, r[1].ChipMwh, 6);
        Assert.Equal(0, r[2].ChipMwh);
    }

    [Fact]
    public void Chip_energy_never_exceeds_the_measured_total()
    {
        var r = EnergyAttribution.AttributeChip([P(10, 400_000), P(11, 400_000)], 100, 30_000, 12); // counters overshoot
        Assert.Equal(100, r.Sum(p => p.ChipMwh), 6);
        Assert.Equal(0, EnergyAttribution.AttributeChip([P(10, 1000)], 0, 30_000, 12)[0].ChipMwh);
    }

    [Fact]
    public void Smart_mapping_for_the_micron_nvme()
    {
        // As LibreHardwareMonitor 0.9.6 reports the Micron MTFDKCD512TFK (elevated run, 2026-12-06).
        var d = StorageMap.Map("Micron MTFDKCD512TFK",
        [
            new("Temperature", "Composite Temperature", 32), new("Temperature", "Temperature #1", 31.85f),
            new("Temperature", "Warning Temperature", 82), new("Temperature", "Critical Temperature", 84),
            new("Level", "Life", 92), new("Data", "Data Read", 23840), new("Data", "Data Written", 36982),
            new("Factor", "Power On Count", 3725), new("Factor", "Power On Hours", 6126),
            new("Load", "Used Space", 85.53f), new("Data", "Total Space", 512.11f),
            new("Level", "Available Spare", 100), new("Level", "Percentage Used", 8), new("Throughput", "Read Rate", null),
        ]);
        Assert.Equal(32, d.TempC);
        Assert.Equal(82, d.WarnTempC);
        Assert.Equal(92, d.LifePct);
        Assert.Equal(36982, d.WrittenGb);
        Assert.Equal(6126, d.PowerOnHours);
        Assert.Equal(100, d.SparePct);
    }

    [Fact]
    public void Smart_life_falls_back_to_percentage_used()
    {
        var d = StorageMap.Map("x", [new("Level", "Percentage Used", 13)]);
        Assert.Equal(87, d.LifePct);
        Assert.Null(d.TempC);
    }

    [Fact]
    public void Online_only_files_take_no_space()
    {
        Assert.True(StorageMap.TakesNoSpace((FileAttributes)0x400000));
        Assert.True(StorageMap.TakesNoSpace(FileAttributes.Offline));
        Assert.False(StorageMap.TakesNoSpace(FileAttributes.Archive | FileAttributes.ReparsePoint));
    }

    [Fact]
    public void Space_scan_sums_folders_keeps_big_ones_and_largest_files()
    {
        var root = Path.Combine(_dir, "root");
        Directory.CreateDirectory(Path.Combine(root, "a", "deep"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        File.WriteAllBytes(Path.Combine(root, "a", "deep", "big.bin"), new byte[300_000]);
        File.WriteAllBytes(Path.Combine(root, "a", "small.txt"), new byte[1_000]);
        File.WriteAllBytes(Path.Combine(root, "b", "c.bin"), new byte[50_000]);

        var s = new SpaceScanner(NullLogger<SpaceScanner>.Instance, _dir).ScanNow(root);
        Assert.Equal("done", s.State);
        Assert.Equal(3, s.FilesSeen);
        Assert.Equal(351_000, s.BytesSeen);
        var a = Assert.Single(s.Folders, f => f.Path == Path.Combine(root, "a"));
        Assert.Equal(301_000, a.Bytes);
        Assert.Equal(root, a.Parent);
        Assert.Equal(351_000, s.Folders.Single(f => f.Path == root).Bytes);
        Assert.DoesNotContain(s.Folders, f => f.Path.EndsWith("deep")); // depth 2 and under 100 MB
        Assert.Equal(Path.Combine(root, "a", "deep", "big.bin"), s.LargestFiles[0].Path);

        // kept for next time
        var again = new SpaceScanner(NullLogger<SpaceScanner>.Instance, _dir).Get();
        Assert.Equal(351_000, again.BytesSeen);
    }

    [Fact]
    public void Old_database_gets_the_chip_column_and_statement_sums_it()
    {
        var path = Path.Combine(_dir, "old.db");
        using (var con = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE process_samples (id INTEGER PRIMARY KEY AUTOINCREMENT, utc TEXT NOT NULL, pid INTEGER NOT NULL,
                  parent_pid INTEGER NOT NULL, name TEXT NOT NULL, path TEXT NULL, cpu_percent REAL NOT NULL,
                  cpu_ms_delta INTEGER NOT NULL, working_set_bytes INTEGER NOT NULL, service_names TEXT NULL, energy_mwh REAL NOT NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        using var db = new Db(path);
        db.InsertProcesses([P(10, 5000) with { ChipMwh = 2.5 }, P(10, 5000) with { Utc = T0.AddSeconds(30), ChipMwh = 1.5 }]);
        var st = db.Statement(T0.AddMinutes(-1), T0.AddMinutes(5), (_, n) => n);
        var app = Assert.Single(st.Apps);
        Assert.Equal(4, app.ChipMwh, 6);
        Assert.Equal(4, app.Children[0].ChipMwh, 6);
    }
}
