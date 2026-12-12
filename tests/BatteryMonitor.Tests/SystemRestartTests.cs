using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class SystemRestartTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-restart-" + Guid.NewGuid().ToString("N"));
    // 2026-12-12 overnight, in UTC: Windows Update restarted at 01:00:21 and 01:03:31, booted 01:02:29 and 01:04:06.
    private static readonly DateTime R1 = new(2026, 12, 12, 1, 0, 21, DateTimeKind.Utc);
    private static readonly DateTime Now = R1.AddMinutes(10);
    private const string Sys = @"NT AUTHORITY\SYSTEM";

    private static readonly RestartEvent[] UpdateNight =
    [
        new(R1, @"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (PC)", Sys, "Operating System: Service pack (Planned)", "restart"),
        new(R1.AddSeconds(128), null, "", "", ""),
        new(R1.AddSeconds(190), @"C:\WINDOWS\servicing\TrustedInstaller.exe (PC)", Sys, "Operating System: Upgrade (Planned)", "restart"),
        new(R1.AddSeconds(225), null, "", "", ""),
    ];

    public SystemRestartTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private Db MakeDb()
    {
        var db = new Db(Path.Combine(_dir, "t.db"));
        db.InsertBattery(new BatterySample(R1.AddSeconds(91), 89, true, 0, 50000, 56000), 0);
        return db;
    }

    private static Func<DateTime, IReadOnlyList<RestartEvent>> From(IEnumerable<RestartEvent> evs) =>
        since => evs.Where(e => e.Utc > since).ToList();

    [Fact]
    public void Windows_Update_night_is_one_alert_reported_once()
    {
        using var db = MakeDb();
        var a = Assert.Single(SystemRestartCheck.Run(db, From(UpdateNight), Now, TimeZoneInfo.Utc));
        Assert.Equal("system_restart", a.Kind);
        Assert.Equal("Windows Update", a.Name);
        Assert.Contains("Windows Update restarted the laptop at 01:00 (2 times) to install updates", a.Message);
        Assert.Contains("Last reading 01:01 at 89% on the charger", a.Message);
        Assert.Contains("Back up at 01:04", a.Message);
        Assert.Contains("Active hours", a.Message);
        Assert.Empty(SystemRestartCheck.Run(db, From(UpdateNight), Now.AddMinutes(5), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Users_own_shutdown_is_not_reported()
    {
        using var db = MakeDb();
        var evs = new RestartEvent[]
        {
            new(R1, "Explorer.EXE", @"PC\me", "Other (Unplanned)", "power off"),
            new(R1.AddSeconds(7), @"C:\WINDOWS\system32\winlogon.exe (PC)", Sys, "No title for this reason could be found", "power off"),
        };
        Assert.Empty(SystemRestartCheck.Run(db, From(evs), Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void First_run_ignores_old_restarts()
    {
        using var db = MakeDb();
        var old = UpdateNight.Select(e => e with { Utc = e.Utc.AddDays(-5) });
        Assert.Empty(SystemRestartCheck.Run(db, From(old), Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Other_system_restart_names_the_program()
    {
        using var db = MakeDb();
        var evs = new RestartEvent[] { new(R1, @"C:\Program Files\Vendor\agent.exe (PC)", Sys, "Application: Installation (Planned)", "restart") };
        var a = Assert.Single(SystemRestartCheck.Run(db, From(evs), Now, TimeZoneInfo.Utc));
        Assert.Equal("agent.exe", a.Name);
        Assert.StartsWith("agent.exe restarted the laptop at 01:00 (Application: Installation (Planned))", a.Message);
        Assert.Equal("Windows restarted the laptop", TrayText.AlertTitle(a));
    }

    [Fact]
    public void Tray_text_knows_the_kind()
    {
        Assert.Equal("Windows Update restarted the laptop", TrayText.AlertTitle(new AlertDto(Now, "system_restart", 0, "Windows Update", "x")));
        Assert.True(TrayText.IsWarning("system_restart"));
    }
}
