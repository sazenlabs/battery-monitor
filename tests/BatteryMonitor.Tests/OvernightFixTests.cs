using System.Text.Json;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

/// <summary>Fixes from the 2026-12-03 overnight check: hibernate, wake alerts with no source, screen events.</summary>
public sealed class OvernightFixTests
{
    private static readonly DateTime Sleep = new(2026, 12, 3, 1, 44, 3, DateTimeKind.Utc);
    private static readonly DateTime Wake = Sleep.AddMinutes(262);
    // Real powercfg /lastwake output after the hibernate on 2026-12-03.
    private const string NoSource = "Wake History Count - 1\nWake History [0]\n  Wake Source Count - 0\n";

    private static PowerEvents Make(Db db, string? wake, DateTime? hibernated, params int[] percents)
    {
        var q = new Queue<int>(percents);
        return new PowerEvents(db, new RulesStore(Path.Combine(Path.GetDirectoryName(db.FilePath)!, "rules.json")),
            NullLogger<PowerEvents>.Instance,
            () => new BatterySample(DateTime.UtcNow, q.Dequeue(), false, null, null, null), () => wake,
            hibernatedAt: (_, _) => hibernated) { ScreenWait = TimeSpan.Zero };
    }

    private static List<(string Kind, int Pct)> Events(Db db, string where)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.FilePath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT kind, percent FROM power_events WHERE {where} ORDER BY utc, id;";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, int)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1)));
        return list;
    }

    [Fact]
    public void Hibernate_resume_with_no_source_is_recorded_and_not_alerted()
    {
        using var t = new TempDb();
        var pe = Make(t.Db, NoSource, Sleep.AddMinutes(30), 86, 84);
        pe.OnSuspend(Sleep);
        pe.RecordResume(Wake);

        var s = Assert.Single(t.Db.SleepSessions(Sleep.AddMinutes(-1), Wake.AddMinutes(1)));
        Assert.Equal("Hibernated after 30 min. Windows names no wake source after hibernate", s.Detail);
        Assert.Equal(2, s.PercentLost);
        Assert.Empty(t.Db.AlertsSince(Sleep.AddDays(-1)));
    }

    [Fact]
    public void Hibernate_with_a_named_source_keeps_the_source()
    {
        using var t = new TempDb();
        var pe = Make(t.Db, "Wake Source [0]\n Type: Fixed Feature\n Power Button\n", Sleep.AddMinutes(90), 86, 84);
        pe.OnSuspend(Sleep);
        pe.RecordResume(Wake);
        Assert.Equal("Hibernated after 1 h 30 min. Woke by Power Button", t.Db.SleepSessions(Sleep.AddMinutes(-1), Wake).Single().Detail);
    }

    [Fact]
    public void No_source_but_screen_came_on_is_a_user_wake()
    {
        using var t = new TempDb();
        var pe = Make(t.Db, NoSource, null, 86, 84);
        pe.OnSuspend(Sleep);
        t.Db.RecordScreen(Sleep, false, 86);
        t.Db.RecordScreen(Wake.AddSeconds(-9), true, 84);
        pe.RecordResume(Wake);

        Assert.Empty(t.Db.AlertsSince(Sleep.AddDays(-1)));
        Assert.Equal("Woke by an unknown source", t.Db.SleepSessions(Sleep.AddMinutes(-1), Wake).Single().Detail);
    }

    [Fact]
    public void No_source_with_the_screen_left_off_still_alerts()
    {
        using var t = new TempDb();
        var pe = Make(t.Db, NoSource, null, 86, 84);
        pe.OnSuspend(Sleep);
        t.Db.RecordScreen(Sleep, false, 86);
        pe.RecordResume(Wake);

        var a = Assert.Single(t.Db.AlertsSince(Sleep.AddDays(-1)));
        Assert.Equal("unexpected_wake", a.Kind);
    }

    [Fact]
    public void Wake_timer_alerts_even_after_hibernate_and_screen_on()
    {
        using var t = new TempDb();
        var pe = Make(t.Db, "Wake Source [0]\n Type: Wake Timer\n Owner: [SERVICE] x\\svchost.exe (Schedule)\n", Sleep.AddMinutes(30), 86, 84);
        pe.OnSuspend(Sleep);
        t.Db.RecordScreen(Wake, true, 84);
        pe.RecordResume(Wake);
        Assert.Equal("unexpected_wake", Assert.Single(t.Db.AlertsSince(Sleep.AddDays(-1))).Kind);
    }

    [Fact]
    public void Screen_on_reported_twice_at_once_is_stored_once()
    {
        using var t = new TempDb();
        t.Db.RecordScreen(Sleep, false, 86);
        var results = new bool[16];
        Parallel.For(0, results.Length, i => results[i] = t.Db.RecordScreen(Wake, true, 84));

        Assert.Single(results, r => r);
        Assert.Equal(2, Events(t.Db, "kind IN ('screen_on','screen_off')").Count);
    }

    [Fact]
    public void Screen_state_stores_a_fresh_battery_reading_not_the_last_sample()
    {
        using var t = new TempDb();
        var live = new LiveState();
        live.Update(new BatterySample(Sleep, 87, false, null, null, null), [], 30 / 3600.0);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = "x" + Guid.NewGuid().ToString("N") }).Build();
        using var server = new PipeServer(live, t.Db, config, NullLogger<PipeServer>.Instance,
            readBattery: () => new BatterySample(DateTime.UtcNow, 86, false, null, null, null));

        Assert.True(JsonSerializer.Deserialize<ActionResultDto>(server.Handle("""{"op":"screen_state","screenOn":false}"""), PipeProtocol.Json)!.Ok);
        Assert.Equal(("screen_off", 86), Events(t.Db, "kind = 'screen_off'").Single());
    }

    [Fact]
    public void Screen_state_falls_back_to_the_live_reading_when_the_battery_read_fails()
    {
        using var t = new TempDb();
        var live = new LiveState();
        live.Update(new BatterySample(Sleep, 87, false, null, null, null), [], 30 / 3600.0);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = "x" + Guid.NewGuid().ToString("N") }).Build();
        using var server = new PipeServer(live, t.Db, config, NullLogger<PipeServer>.Instance,
            readBattery: () => throw new InvalidOperationException("no battery"));

        server.Handle("""{"op":"screen_state","screenOn":true}""");
        Assert.Equal(("screen_on", 87), Events(t.Db, "kind = 'screen_on'").Single());
    }

    [Theory]
    [InlineData(30, "30 min")]
    [InlineData(60, "1 h")]
    [InlineData(90, "1 h 30 min")]
    public void Duration_text(int minutes, string expected) => Assert.Equal(expected, PowerEvents.Dur(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void Reads_the_real_hibernate_from_the_system_log_without_throwing()
    {
        // This laptop hibernated at 07:14 local (02:14 UTC) on 2026-12-03. On other machines the result may be null.
        var h = PowerEvents.ReadHibernatedAt(Sleep, Wake);
        if (h is { } v) Assert.InRange(v, Sleep, Wake);
    }
}
