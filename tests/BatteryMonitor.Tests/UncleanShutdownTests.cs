using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class UncleanShutdownTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-unclean-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Boot = new(2026, 12, 7, 13, 53, 52, DateTimeKind.Utc);
    private static readonly DateTime Now = Boot.AddMinutes(3);

    public UncleanShutdownTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private Db MakeDb()
    {
        var db = new Db(Path.Combine(_dir, "t.db"));
        db.InsertBattery(new BatterySample(Boot.AddMinutes(-79), 89, false, -3500, 50000, 56000), 0);
        return db;
    }

    [Fact]
    public void Reports_a_boot_once_with_last_reading_and_sleep_hint()
    {
        using var db = MakeDb();
        var boots = new[] { new UncleanBoot(Boot, 0, 5, false) };
        var first = UncleanShutdownCheck.Run(db, _ => boots, Now, TimeZoneInfo.Utc);
        var a = Assert.Single(first);
        Assert.Equal("unclean_shutdown", a.Kind);
        Assert.Contains("going to or coming back from sleep", a.Message);
        Assert.Contains("Last reading 12:34 at 89% on battery", a.Message);
        Assert.Contains("Back up at 13:53", a.Message);
        Assert.Empty(UncleanShutdownCheck.Run(db, since => boots.Where(b => b.Utc > since).ToList(), Now.AddMinutes(5), TimeZoneInfo.Utc));
        Assert.Single(db.AlertsSince(Now.AddDays(-1)));
    }

    [Fact]
    public void First_run_ignores_old_boots()
    {
        using var db = MakeDb();
        var old = new UncleanBoot(Now.AddDays(-5), 0, 0, false);
        Assert.Empty(UncleanShutdownCheck.Run(db, since => new[] { old }.Where(b => b.Utc > since).ToList(), Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Crash_and_power_button_are_worded_differently()
    {
        using var db = MakeDb();
        Assert.Contains("stop code 0x1A", UncleanShutdownCheck.Describe(db, new UncleanBoot(Boot, 0x1A, 0, false), TimeZoneInfo.Utc));
        Assert.Contains("power button", UncleanShutdownCheck.Describe(db, new UncleanBoot(Boot, 0, 0, true), TimeZoneInfo.Utc));
        Assert.Contains("lost power or froze", UncleanShutdownCheck.Describe(db, new UncleanBoot(Boot, 0, 0, false), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Tray_text_knows_the_kind()
    {
        var a = new AlertDto(Now, "unclean_shutdown", 0, "Laptop", "x");
        Assert.Equal("Laptop shut down without warning", TrayText.AlertTitle(a));
        Assert.True(TrayText.IsWarning("unclean_shutdown"));
    }
}
