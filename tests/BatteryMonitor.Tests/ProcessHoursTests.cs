using System.Text.Json;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class ProcessHoursTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-ph-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private Db NewDb() => new(Path.Combine(_dir, "data.db"));

    /// <summary>Four hours of samples every 5 minutes; a second program runs only in the second hour.</summary>
    private static void Fill(Db db)
    {
        for (var t = T0; t < T0.AddHours(4); t = t.AddMinutes(5))
        {
            var procs = new List<ProcessSample> { new(t, 1, 0, "a.exe", @"C:\a.exe", 0, 1000, 1024, null, 2) };
            if (t >= T0.AddHours(1) && t < T0.AddHours(2))
                procs.Add(new(t, 2, 0, "b.exe", null, 0, 500, 1024, "Svc", 3));
            db.InsertProcesses(procs);
        }
    }

    private static string Apps(Db db, DateTime from, DateTime to) => JsonSerializer.Serialize(db.Statement(from, to).Apps);

    [Fact]
    public void Statement_is_the_same_with_and_without_summed_hours()
    {
        using var db = NewDb();
        Fill(db);
        var spans = new[]
        {
            (T0, T0.AddHours(4)),
            (T0.AddMinutes(20), T0.AddHours(3).AddMinutes(40)), // part hours at both ends
            (T0.AddMinutes(70), T0.AddMinutes(100)),            // inside one hour
            (T0.AddHours(-5), T0.AddHours(9)),
        };
        var before = spans.Select(s => Apps(db, s.Item1, s.Item2)).ToList();

        Assert.Equal(4, db.SummariseProcessHours(T0.AddHours(4).AddMinutes(5)));

        for (int i = 0; i < spans.Length; i++) Assert.Equal(before[i], Apps(db, spans[i].Item1, spans[i].Item2));
    }

    [Fact]
    public void An_unfinished_hour_waits_and_a_summed_hour_is_not_added_twice()
    {
        using var db = NewDb();
        Fill(db);
        // 11:01 is within two minutes of the end of the third hour, so only two hours are ready.
        Assert.Equal(2, db.SummariseProcessHours(T0.AddHours(3).AddMinutes(1)));
        Assert.Equal(0, db.SummariseProcessHours(T0.AddHours(3).AddMinutes(1)));
        var mixed = Apps(db, T0, T0.AddHours(4));
        Assert.Equal(2, db.SummariseProcessHours(T0.AddHours(5)));
        Assert.Equal(mixed, Apps(db, T0, T0.AddHours(4)));
    }

    [Fact]
    public void Old_summed_hours_are_purged_with_the_raw_samples()
    {
        using var db = NewDb();
        Fill(db);
        db.SummariseProcessHours(T0.AddHours(5));
        db.PurgeOlderThan(T0.AddDays(Db.RetentionDays + 1));
        Assert.Equal(0, db.Count("process_hours"));
        Assert.Empty(db.Statement(T0, T0.AddHours(4)).Apps);
    }
}
