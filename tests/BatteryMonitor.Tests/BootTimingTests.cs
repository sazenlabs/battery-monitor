using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

/// <summary>"Ready after" on Startup → Last boot (from the System log).</summary>
public sealed class BootTimingTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc);
    // This laptop's real boot on 2026-12-02: kernel 03:02:32.011, EventLog 6005 at 03:02:46.749, Winlogon 7001 at 03:02:57.189 (local).
    private static readonly DateTime Kernel = new(2026, 12, 1, 22, 2, 32, 11, DateTimeKind.Utc);

    [Fact]
    public void Offsets_are_seconds_after_the_kernel_start()
    {
        var t = BootTiming.Compute(Kernel, Kernel.AddMilliseconds(14738), Kernel.AddMilliseconds(25178))!;
        Assert.Equal(14.7, t.ServicesSeconds);
        Assert.Equal(25.2, t.SignInSeconds);
    }

    [Fact]
    public void Missing_or_earlier_events_give_null()
    {
        Assert.Null(BootTiming.Compute(Kernel, null, null));
        Assert.Null(BootTiming.Compute(Kernel, Kernel.AddSeconds(-5), null));
        var t = BootTiming.Compute(Kernel, Kernel.AddSeconds(15), null)!;
        Assert.Null(t.SignInSeconds);
    }

    private static StartupService Service(TempDb t, Func<DateTime, BootTimingDto?> timing) =>
        new(t.Db, new FakeStartupSource(), new StartupManager(new FakeStartupRegistry(), new FakeServices(), new FakeTasks(), false), false,
            @"C:\Windows", () => false, () => Now, () => Now.AddHours(-3), timing);

    [Fact]
    public void Last_boot_carries_the_timing_even_without_energy_data_and_reads_it_once()
    {
        using var t = new TempDb();
        int calls = 0;
        var s = Service(t, _ => { calls++; return new BootTimingDto(14.7, 25.2); });

        var b = s.LastBoot(Now);
        Assert.Equal("no_data", b.State);
        Assert.Equal(25.2, b.Timing!.SignInSeconds);
        s.LastBoot(Now);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Timing_without_a_sign_in_yet_is_read_again()
    {
        using var t = new TempDb();
        int calls = 0;
        var s = Service(t, _ => { calls++; return calls == 1 ? new BootTimingDto(14.7, null) : new BootTimingDto(14.7, 25.2); });

        Assert.Null(s.LastBoot(Now).Timing!.SignInSeconds);
        Assert.Equal(25.2, s.LastBoot(Now).Timing!.SignInSeconds);
        s.LastBoot(Now);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Reading_the_real_log_does_not_throw()
    {
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var r = BootTiming.Read(boot);
        if (r?.SignInSeconds is double s) Assert.InRange(s, 0, 1800);
    }
}
