using System.Diagnostics;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

public sealed class TimeLeftTests
{
    [Fact]
    public void Discharging_is_remaining_over_rate_times_60()
    {
        // 30,000 mWh at 10 W (10,000 mW) = 3 h = 180 min.
        Assert.Equal(180.0, PipeProtocol.TimeLeftMinutes(false, -10_000, 30_000)!.Value, 6);
        Assert.Equal(60.0, PipeProtocol.TimeLeftMinutes(false, -45_000, 45_000)!.Value, 6);
    }

    [Theory]
    [InlineData(true, -10_000, 30_000)]   // on AC
    [InlineData(false, 5_000, 30_000)]    // charging rate
    [InlineData(false, 0, 30_000)]        // no draw
    [InlineData(false, null, 30_000)]     // unknown rate
    [InlineData(false, -10_000, null)]    // unknown capacity
    public void Otherwise_null(bool onAc, int? rate, int? remaining) =>
        Assert.Null(PipeProtocol.TimeLeftMinutes(onAc, rate, remaining));

    [Fact]
    public void Tooltip_format_and_length()
    {
        var s = new StatusDto(53, false, -9400, 27_500, 56_420, 175.5, DateTime.UtcNow);
        var text = TrayText.Tooltip(s);
        Assert.Equal("53% \u00B7 \u22129.4 W \u00B7 ~2 h 56 m", text);
        Assert.True(text.Length <= TrayText.MaxTooltip);
        Assert.Equal("Battery Monitor: service not running", TrayText.Tooltip(null));
    }
}

public sealed class ProtectedListTests
{
    [Fact]
    public void Pid_4_is_refused() => Assert.False(ProcessControl.Kill(4).Ok);

    [Theory]
    [InlineData("explorer")]
    [InlineData("SVCHOST")]
    [InlineData("claude")]
    [InlineData("BatteryMonitor.Service")]
    public void Protected_names_are_refused(string name) =>
        Assert.NotNull(ProcessControl.ProtectedReason(1234, name));

    [Fact]
    public void Ordinary_name_is_allowed() => Assert.Null(ProcessControl.ProtectedReason(1234, "notepad"));

    [Fact]
    public void Real_explorer_or_svchost_is_refused_without_being_touched()
    {
        // Some svchost instances start and stop on demand (busy at app or build start), so one can end during the test.
        // Try every instance; a run counts only when the process is still there afterwards, and at least one must count.
        bool Alive(string name, int pid) => Process.GetProcessesByName(name).Any(x => x.Id == pid);
        foreach (var name in new[] { "explorer", "svchost" })
        {
            var all = Process.GetProcessesByName(name);
            if (all.Length == 0) continue;
            int checkedOne = 0;
            foreach (var p in all)
            {
                var r = ProcessControl.Kill(p.Id);
                Assert.False(r.Ok); // never stopped, whatever happened to it
                if (!Alive(name, p.Id)) continue; // ended on its own meanwhile: inconclusive, try the next
                Assert.Contains("protected", r.Message);
                checkedOne++;
                if (checkedOne >= 3) break;
            }
            Assert.True(checkedOne > 0, $"no {name} stayed running long enough to check");
        }
    }
}

public sealed class ProcessControlTests
{
    private static Process StartDummy() => Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
    {
        CreateNoWindow = true,
        UseShellExecute = false,
        RedirectStandardOutput = true,
    })!;

    [Fact]
    public void Kill_stops_a_real_process()
    {
        var p = StartDummy();
        try
        {
            var r = ProcessControl.Kill(p.Id);
            Assert.True(r.Ok, r.Message);
            Assert.True(p.WaitForExit(5000));
        }
        finally { try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
    }

    [Fact]
    public void Suspend_then_resume_a_real_process()
    {
        var p = StartDummy();
        try
        {
            var s = ProcessControl.Suspend(p.Id);
            Assert.True(s.Ok, s.Message);
            var r = ProcessControl.Resume(p.Id);
            Assert.True(r.Ok, r.Message);
            Assert.False(p.HasExited);
        }
        finally { try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
    }

    [Fact]
    public void Missing_pid_returns_failure_not_exception() =>
        Assert.False(ProcessControl.Kill(int.MaxValue - 1).Ok);
}

public sealed class StuckRuleTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private static ProcessSample P(int pid, double cpu, string name = "busy.exe") =>
        new(T0, pid, 1, name, null, cpu, 0, 0, null, 0);

    private static StuckRule Rule() => new(15, TimeSpan.FromMinutes(5), Interval);

    [Fact]
    public void Fires_after_five_minutes_and_not_before()
    {
        var rule = Rule();
        for (int s = 0; s < 300; s += 10)
            Assert.Empty(rule.Evaluate(T0.AddSeconds(s), [P(100, 40)]));

        var alerts = rule.Evaluate(T0.AddSeconds(300), [P(100, 40)]);
        var a = Assert.Single(alerts);
        Assert.Equal(100, a.Pid);
        Assert.Equal("stuck", a.Kind);
    }

    [Fact]
    public void Low_cpu_never_fires()
    {
        var rule = Rule();
        for (int s = 0; s <= 900; s += 10)
            Assert.Empty(rule.Evaluate(T0.AddSeconds(s), [P(100, 5)]));
    }

    [Fact]
    public void One_alert_per_pid_per_cooldown()
    {
        var rule = Rule();
        int count = 0;
        for (int s = 0; s < 15 * 60 + 300; s += 10)
            count += rule.Evaluate(T0.AddSeconds(s), [P(100, 40)]).Count;
        Assert.Equal(1, count); // first alert at 300 s; cooldown ends at 1200 s

        for (int s = 15 * 60 + 300; s <= 20 * 60; s += 10)
            count += rule.Evaluate(T0.AddSeconds(s), [P(100, 40)]).Count;
        Assert.Equal(2, count);
    }

    [Fact]
    public void Sparse_coverage_is_ignored()
    {
        var rule = Rule();
        // One sample a minute: only 5 samples (50 s) cover the 300 s window, well under 80%.
        for (int s = 0; s <= 1800; s += 60)
            Assert.Empty(rule.Evaluate(T0.AddSeconds(s), [P(100, 90)]));
    }
}

public sealed class PipeRoundTripTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-pipe-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Status_top_and_protected_kill_round_trip()
    {
        var pipe = "BatteryMonitor.test." + Guid.NewGuid().ToString("N");
        using var db = new Db(Path.Combine(_dir, "data.db"));
        var live = new LiveState();
        var now = DateTime.UtcNow;
        live.Update(new BatterySample(now, 53, false, -9400, 27_500, 56_420),
        [
            new ProcessSample(now, 10, 1, "small.exe", null, 1, 10, 0, null, 1),
            new ProcessSample(now, 11, 1, "big.exe", @"C:\big.exe", 55, 500, 0, "Svc", 10),
        ], intervalHours: 10.0 / 3600);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = pipe }).Build();
        using var server = new PipeServer(live, db, config, NullLogger<PipeServer>.Instance);
        await server.StartAsync(CancellationToken.None);
        try
        {
            var client = new PipeClient(pipe);

            var status = await client.StatusAsync();
            Assert.NotNull(status);
            Assert.Equal(53, status!.Percent);
            Assert.Equal(-9400, status.RateMw);
            Assert.Equal(175.5, status.TimeLeftMinutes!.Value, 1);

            var top = await client.TopAsync(5);
            Assert.NotNull(top);
            Assert.Equal("big.exe", top!.Processes[0].Name);
            Assert.True(top.Processes[0].PowerMw > top.Processes[1].PowerMw);

            var kill = await client.KillAsync(4);
            Assert.False(kill.Ok);

            db.InsertAlert(new AlertDto(now.AddSeconds(1), "stuck", 11, "big.exe", "test"));
            var alerts = await client.AlertsAsync(now);
            Assert.Single(alerts!);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Client_returns_null_or_failure_when_service_is_down()
    {
        var client = new PipeClient("BatteryMonitor.test.absent." + Guid.NewGuid().ToString("N"));
        Assert.Null(await client.StatusAsync());
        Assert.False((await client.KillAsync(1234)).Ok);
    }

    [Fact]
    public void Db_is_migrated_to_schema_2_with_alerts_table()
    {
        using var db = new Db(Path.Combine(_dir, "mig.db"));
        Assert.Equal(0, db.Count("alerts"));
    }
}
