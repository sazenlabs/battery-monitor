using System.Text.Json;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

public sealed class Stage3DbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-s3-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        SqliteCleanup();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static void SqliteCleanup() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    private Db NewDb() => new(Path.Combine(_dir, "data.db"));

    // ---- battery_series ----

    [Fact]
    public void Series_returns_all_rows_when_under_the_limit_and_respects_the_span()
    {
        using var db = NewDb();
        for (int i = 0; i < 10; i++)
            db.InsertBattery(new BatterySample(T0.AddMinutes(i), 80 - i, false, -9000, 40000, 50000), 0);

        var all = db.BatterySeries(T0, T0.AddHours(1), 100);
        Assert.Equal(10, all.Count);
        Assert.Equal(80, all[0].Percent);

        var some = db.BatterySeries(T0.AddMinutes(3), T0.AddMinutes(6), 100);
        Assert.Equal(new[] { 77, 76, 75 }, some.Select(p => p.Percent).ToArray());
    }

    [Fact]
    public void Series_downsamples_keeps_ends_stays_ordered_and_keeps_ac_changes()
    {
        using var db = NewDb();
        for (int i = 0; i < 500; i++)
        {
            bool ac = i >= 200 && i < 260;
            db.InsertBattery(new BatterySample(T0.AddSeconds(30 * i), 50 + i % 7, ac, ac ? 20000 : -9000, null, null), 0);
        }

        var pts = db.BatterySeries(T0, T0.AddDays(1), 60);
        Assert.InRange(pts.Count, 50, 60);
        Assert.Equal(T0, pts[0].Utc);
        Assert.Equal(T0.AddSeconds(30 * 499), pts[^1].Utc);
        for (int i = 1; i < pts.Count; i++) Assert.True(pts[i].Utc > pts[i - 1].Utc);

        // Both edges of the charging stretch survive.
        Assert.Contains(pts, p => p.Utc == T0.AddSeconds(30 * 200) && p.OnAc);
        Assert.Contains(pts, p => p.Utc == T0.AddSeconds(30 * 259) && p.OnAc);
        Assert.Contains(pts, p => p.Utc == T0.AddSeconds(30 * 260) && !p.OnAc);
    }

    // ---- statement ----

    /// <summary>One interval: measured energy E is split by CPU time exactly as the collector does.</summary>
    private static void Interval(Db db, DateTime utc, double energyMwh, params ProcessSample[] procs)
    {
        db.InsertBattery(new BatterySample(utc, 70, false, -9000, 40000, 50000), EnergyAttribution.BaselineMwh(energyMwh));
        db.InsertProcesses(EnergyAttribution.Attribute(procs, energyMwh));
    }

    private static ProcessSample P(DateTime utc, int pid, string name, long cpuMs, string? path = null, string? svc = null) =>
        new(utc, pid, 1, name, path, 0, cpuMs, 1024, svc, 0);

    [Fact]
    public void Statement_groups_by_exe_and_reconciles()
    {
        using var db = NewDb();
        for (int i = 0; i < 6; i++)
        {
            var t = T0.AddSeconds(30 * i);
            Interval(db, t, 100,
                P(t, 100, "java.exe", 3000, @"C:\j\java.exe"),
                P(t, 101, "Java.EXE", 1000, @"C:\j\java.exe"), // same app, different case and PID
                P(t, 200, "brave.exe", 2000, @"C:\b\brave.exe"),
                P(t, 300, "svchost.exe", 500, null, "Dhcp,Dnscache"),
                P(t, 400, "idle.exe", 0));
        }

        var st = db.Statement(T0, T0.AddHours(1),
            (path, exe) => path is null ? exe : "App:" + Path.GetFileNameWithoutExtension(path));

        // idle.exe used nothing and is left out; java merges into one app with two PIDs.
        Assert.Equal(new[] { "java.exe", "brave.exe", "svchost.exe" }, st.Apps.Select(a => a.Key).ToArray());
        var java = st.Apps[0];
        Assert.Equal("App:java", java.Name);
        Assert.Equal(2, java.Children.Count);
        Assert.Equal(new[] { 100, 101 }, java.Children.Select(c => c.Pid).OrderBy(x => x).ToArray());
        Assert.Equal("svchost.exe", st.Apps[2].Name);
        Assert.Equal("Dhcp,Dnscache", st.Apps[2].Children[0].ServiceNames);

        // Children sum to the app, for energy and CPU time.
        foreach (var a in st.Apps)
        {
            Assert.Equal(a.EnergyMwh, a.Children.Sum(c => c.EnergyMwh), 9);
            Assert.Equal(a.CpuSeconds, a.Children.Sum(c => c.CpuSeconds), 9);
        }
        Assert.Equal(6 * 4.0, java.CpuSeconds, 6);          // 4000 ms per interval
        Assert.Equal(150.0, java.RuntimeSeconds, 6);         // first to last sample

        // Apps plus baseline equal the measured total.
        Assert.Equal(600.0, st.DrainedMwh, 6);
        Assert.Equal(st.DrainedMwh, st.Apps.Sum(a => a.EnergyMwh) + st.BaselineMwh, 6);
        Assert.Equal(0.0, st.UnattributedMwh, 6);
        Assert.Equal(180.0, st.BaselineMwh, 6);
        // java has 4000 of 6500 ms CPU.
        Assert.Equal(600 * 0.7 * 4000 / 6500.0, java.EnergyMwh, 6);
    }

    [Fact]
    public void Statement_puts_unmatched_energy_in_unattributed_and_respects_the_span()
    {
        using var db = NewDb();
        // Interval 1: nobody used CPU, so only the 30% baseline is recorded.
        Interval(db, T0, 100, P(T0, 1, "a.exe", 0));
        // Interval 2: attributed normally.
        var t = T0.AddSeconds(30);
        Interval(db, t, 100, P(t, 1, "a.exe", 1000));
        // Outside the span.
        var late = T0.AddHours(3);
        Interval(db, late, 100, P(late, 1, "a.exe", 1000));

        var st = db.Statement(T0, T0.AddHours(1));
        Assert.Equal(200.0, st.DrainedMwh, 6);
        Assert.Equal(70.0, st.Apps.Single().EnergyMwh, 6);
        Assert.Equal(70.0, st.UnattributedMwh, 6); // 200 - 60 baseline - 70 app
        Assert.Equal(st.DrainedMwh, st.Apps.Sum(a => a.EnergyMwh) + st.BaselineMwh + st.UnattributedMwh, 6);
    }

    [Fact]
    public void Statement_counts_a_sleep_that_began_before_the_period_prorated()
    {
        using var db = NewDb();
        db.InsertBattery(new BatterySample(T0, 80, false, -10000, 40000, 50000), 0);
        // Asleep 4 h from T0+1h, losing 16 %. The period starts 3 h into it, so a quarter of the sleep falls inside.
        db.InsertEvent(new PowerEvent(T0.AddHours(1), "sleep", 80, null));
        db.InsertEvent(new PowerEvent(T0.AddHours(5), "resume", 64, null));

        var st = db.Statement(T0.AddHours(4), T0.AddHours(6));
        Assert.Equal(0.16 * 50000 / 4, st.SleptMwh, 6);
        Assert.True(st.RecordedSeconds >= 3600 - 1); // the hour asleep inside the period counts as covered
    }

    [Fact]
    public void Statement_counts_charged_and_slept_energy()
    {
        using var db = NewDb();
        // 30 s at +20 W twice: 2 x 20000 mW x 30 s = 333.3 mWh. The last row has no successor.
        db.InsertBattery(new BatterySample(T0, 50, true, 20000, 25000, 50000), 0);
        db.InsertBattery(new BatterySample(T0.AddSeconds(30), 51, true, 20000, 25200, 50000), 0);
        db.InsertBattery(new BatterySample(T0.AddSeconds(60), 52, true, 20000, 25400, 50000), 0);
        // A gap of an hour is not counted.
        db.InsertBattery(new BatterySample(T0.AddHours(1), 90, true, 20000, 45000, 50000), 0);
        db.InsertEvent(new PowerEvent(T0.AddMinutes(10), "sleep", 60, null));
        db.InsertEvent(new PowerEvent(T0.AddMinutes(40), "resume", 56, "4% lost"));

        var st = db.Statement(T0, T0.AddHours(2));
        Assert.Equal(2 * 20000 * 30 / 3600.0, st.ChargedMwh, 6);
        Assert.Equal(0.04 * 50000, st.SleptMwh, 6);
        Assert.Empty(st.Apps);
        Assert.Equal(0.0, st.DrainedMwh);
    }

    // ---- sleep sessions ----

    [Fact]
    public void Sleep_sessions_pair_events_and_ignore_orphans()
    {
        using var db = NewDb();
        db.InsertEvent(new PowerEvent(T0.AddMinutes(-5), "resume", 70, "orphan resume"));
        db.InsertEvent(new PowerEvent(T0, "sleep", 80, null));
        db.InsertEvent(new PowerEvent(T0.AddHours(2), "resume", 77, "3% lost"));
        db.InsertEvent(new PowerEvent(T0.AddHours(3), "ac_on", 77, null));
        db.InsertEvent(new PowerEvent(T0.AddHours(4), "sleep", 60, null));
        db.InsertEvent(new PowerEvent(T0.AddHours(5), "sleep", 59, null)); // replaces the unclosed one
        db.InsertEvent(new PowerEvent(T0.AddHours(6), "resume", 58, "1% lost"));
        db.InsertEvent(new PowerEvent(T0.AddHours(8), "sleep", 40, null)); // still asleep: ignored

        var all = db.SleepSessions(T0.AddHours(-1), T0.AddDays(1));
        Assert.Equal(2, all.Count);
        Assert.Equal(T0, all[0].SleepUtc);
        Assert.Equal(T0.AddHours(2), all[0].ResumeUtc);
        Assert.Equal(7200, all[0].DurationSeconds, 6);
        Assert.Equal(3, all[0].PercentLost);
        Assert.Equal("3% lost", all[0].Detail);
        Assert.Equal(T0.AddHours(5), all[1].SleepUtc);
        Assert.Equal(1, all[1].PercentLost);

        // The span filters on the sleep time.
        var firstOnly = db.SleepSessions(T0.AddHours(-1), T0.AddHours(1));
        Assert.Single(firstOnly);
        Assert.Single(db.SleepSessions(T0.AddHours(4), T0.AddDays(1)));
    }
}

public sealed class ProcessTagTests
{
    [Fact]
    public void Tags_follow_the_documented_rules()
    {
        // A window makes an app, never background or hidden.
        var app = ProcessTags.Compute(true, false, null, false);
        Assert.True(app.App); Assert.False(app.Background); Assert.False(app.Hidden);

        // Service hosts are not background.
        var svc = ProcessTags.Compute(false, false, "Dhcp", true);
        Assert.True(svc.Service); Assert.False(svc.Background); Assert.True(svc.Elevated); Assert.False(svc.Hidden);

        // Windowless user process under a windowless parent is hidden.
        var hid = ProcessTags.Compute(false, false, null, false);
        Assert.True(hid.Background); Assert.True(hid.Hidden);

        // ... but not when its parent owns a window, or when it is elevated.
        Assert.False(ProcessTags.Compute(false, true, null, false).Hidden);
        Assert.False(ProcessTags.Compute(false, false, null, true).Hidden);
    }

    [Fact]
    public void Apply_uses_window_pids_for_the_process_and_its_parent()
    {
        ProcessNowDto Row(int pid, int ppid, string? svc = null, bool elev = false) =>
            new(pid, ppid, $"x{pid}.exe", "x", null, 0, 0, 0, svc, false, true, svc != null, elev, false);
        var dto = new ProcessesNowDto(new() { Row(10, 1), Row(11, 10), Row(12, 11) }, DateTime.UtcNow);

        var r = ProcessTags.Apply(dto, new HashSet<int> { 10 }).Processes;
        Assert.True(r[0].App);
        Assert.False(r[1].Hidden);   // parent 10 has a window
        Assert.True(r[2].Hidden);    // parent 11 has none
        Assert.True(r[2].Background);
    }
}

public sealed class Stage3PipeTests
{
    [Fact]
    public async Task New_ops_round_trip_over_a_real_pipe()
    {
        var pipe = "BatteryMonitor.test." + Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Path.GetTempPath(), "bm-s3p-" + Guid.NewGuid().ToString("N"));
        using var db = new Db(Path.Combine(dir, "data.db"));
        var t0 = DateTime.UtcNow.AddHours(-1);

        for (int i = 0; i < 4; i++)
        {
            var t = t0.AddSeconds(30 * i);
            db.InsertBattery(new BatterySample(t, 60 - i, false, -9000, 30000, 50000), EnergyAttribution.BaselineMwh(100));
            db.InsertProcesses(EnergyAttribution.Attribute(new[]
            {
                new ProcessSample(t, 10, 1, "big.exe", @"C:\big.exe", 50, 900, 0, null, 0),
                new ProcessSample(t, 11, 1, "small.exe", null, 5, 100, 0, "Svc", 0),
            }, 100));
        }
        db.InsertEvent(new PowerEvent(t0.AddMinutes(10), "sleep", 59, null));
        db.InsertEvent(new PowerEvent(t0.AddMinutes(20), "resume", 57, "2% lost"));

        var live = new LiveState();
        live.Update(new BatterySample(DateTime.UtcNow, 57, false, -9000, 30000, 50000),
        [
            new ProcessSample(DateTime.UtcNow, 10, 1, "big.exe", @"C:\big.exe", 55, 500, 4096, null, 10),
            new ProcessSample(DateTime.UtcNow, 11, 1, "svchost.exe", null, 1, 5, 2048, "Svc", 1, Elevated: true),
        ], intervalHours: 10.0 / 3600);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = pipe }).Build();
        using var server = new PipeServer(live, db, config, NullLogger<PipeServer>.Instance);
        await server.StartAsync(CancellationToken.None);
        try
        {
            var client = new PipeClient(pipe);
            var from = t0.AddMinutes(-1);
            var to = DateTime.UtcNow;

            var series = await client.BatterySeriesAsync(from, to, 100);
            Assert.NotNull(series);
            Assert.Equal(4, series!.Points.Count);
            var first = (JsonElement[])series.Points[0].Select(o => (JsonElement)o!).ToArray();
            Assert.Equal(60, first[1].GetInt32());
            Assert.Equal(-9000, first[2].GetInt32());
            Assert.False(first[3].GetBoolean());
            Assert.Equal(DateTimeKind.Utc, first[0].GetDateTime().Kind);

            var small = await client.BatterySeriesAsync(from, to, 2);
            Assert.Equal(2, small!.Points.Count);

            var st = await client.StatementAsync(from, to);
            Assert.NotNull(st);
            Assert.Equal(400.0, st!.DrainedMwh, 6);
            Assert.Equal(2, st.Apps.Count);
            Assert.Equal("big.exe", st.Apps[0].Key);
            Assert.Equal(st.DrainedMwh, st.Apps.Sum(a => a.EnergyMwh) + st.BaselineMwh, 6);

            var now = await client.ProcessesNowAsync();
            Assert.NotNull(now);
            Assert.Equal("big.exe", now!.Processes[0].Name);
            var svc = now.Processes.Single(p => p.Pid == 11);
            Assert.True(svc.Service);
            Assert.True(svc.Elevated);
            Assert.False(svc.Background);
            Assert.False(now.Processes[0].Service);
            Assert.True(now.Processes[0].Hidden); // no window information in the service

            var sleeps = await client.SleepSessionsAsync(from, to);
            Assert.Single(sleeps!);
            Assert.Equal(2, sleeps![0].PercentLost);
            Assert.Equal(600, sleeps[0].DurationSeconds, 3);

            var raw = await client.CallRawAsync(new PipeRequest("sleep_sessions", FromUtc: from, ToUtc: to));
            Assert.StartsWith("[", raw);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }
}
