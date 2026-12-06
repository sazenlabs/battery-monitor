using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class PolishTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    // ---- 2: display names ----

    [Theory]
    [InlineData("Zulu Platform x64 Architecture", "java.exe")]
    [InlineData("OpenJDK Platform binary", "javaw.exe")]
    [InlineData("Eclipse Temurin", "java.exe")]
    [InlineData("Java(TM) Platform SE binary", "java.exe")]
    public void Java_vendor_descriptions_show_as_Java(string description, string exe) =>
        Assert.Equal("Java", DisplayNames.Friendly(description, @"C:\jdk\bin\" + exe, exe));

    [Fact]
    public void Emulator_qemu_shows_as_Android_Emulator_but_other_qemu_does_not()
    {
        Assert.Equal("Android Emulator", DisplayNames.Friendly("QEMU", @"C:\Android\Sdk\emulator\qemu\windows-x86_64\qemu-system-x86_64.exe", "qemu-system-x86_64.exe"));
        Assert.Equal("QEMU", DisplayNames.Friendly("QEMU", @"C:\tools\qemu-system-x86_64.exe", "qemu-system-x86_64.exe"));
        Assert.Equal("Brave", DisplayNames.Friendly("Brave", @"C:\b\brave.exe", "brave.exe"));
    }

    // ---- 3: hidden tags ----

    [Fact]
    public void Windows_binaries_and_app_groups_are_never_hidden()
    {
        var sys = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        ProcessNowDto Row(int pid, int ppid, string name, string? path) =>
            new(pid, ppid, name, name, path, 0, 0, 0, null, false, true, false, false, false);
        var dto = new ProcessesNowDto(new()
        {
            Row(1, 0, "dwm.exe", sys + @"\System32\dwm.exe"),
            Row(2, 0, "claude.exe", @"C:\a\claude.exe"),          // owns the window
            Row(3, 99, "claude.exe", @"C:\a\claude.exe"),         // same app, windowless, parent has no window
            Row(4, 99, "stray.exe", @"C:\x\stray.exe"),           // nothing on screen leads to it
        }, Now);

        var r = ProcessTags.Apply(dto, new HashSet<int> { 2 }).Processes;
        Assert.False(r[0].Hidden);
        Assert.True(r[1].App); Assert.False(r[1].Hidden);
        Assert.False(r[2].Hidden); Assert.False(r[2].App);
        Assert.True(r[3].Hidden);
        Assert.True(ProcessTags.IsWindowsBinary(sys + @"\System32\svchost.exe"));
        Assert.False(ProcessTags.IsWindowsBinary(@"C:\Program Files\x.exe"));
    }

    // ---- 4: statement coverage ----

    [Fact]
    public void Statement_records_only_gaps_of_90_seconds_or_less()
    {
        using var t = new TempDb();
        var t0 = Now;
        // 10 samples 30 s apart (270 s covered), a 1 h hole, then 4 samples 30 s apart (90 s covered).
        for (int i = 0; i < 10; i++) t.Db.InsertBattery(new BatterySample(t0.AddSeconds(30 * i), 80, false, -5000, 40000, 50000), 1);
        for (int i = 0; i < 4; i++) t.Db.InsertBattery(new BatterySample(t0.AddHours(1).AddSeconds(30 * i), 79, false, -5000, 39000, 50000), 1);

        var st = t.Db.Statement(t0, t0.AddHours(2));
        Assert.Equal(360, st.RecordedSeconds, 1);
        Assert.Equal(7200, st.PeriodSeconds, 1);
        Assert.True(st.RecordedSeconds < 0.9 * st.PeriodSeconds);
    }

    // ---- 6: startup ----

    private static StartupItemRaw Raw(string kind, string name, string? exe, string? label = null) =>
        new(StartupId.Make(kind, "machine", kind, name), name, kind, "src", false, exe, exe, label ?? StartupCommand.ExeStem(exe), true);

    [Fact]
    public void Startup_flag_needs_a_day_of_data_and_half_a_watt_hour()
    {
        var items = new[] { Raw("run", "Tiny", @"C:\a\tiny.exe"), Raw("run", "Heavy", @"C:\a\heavy.exe") };
        var mwh = new Dictionary<string, double> { ["tiny"] = 40, ["heavy"] = 900 };

        Assert.DoesNotContain(StartupEnergy.Build(items, mwh, 3, 10000), i => i.Name == "Tiny" && i.Flagged);
        Assert.Contains(StartupEnergy.Build(items, mwh, 3, 10000), i => i.Name == "Heavy" && i.Flagged);
        // under a day of data nothing is flagged
        Assert.DoesNotContain(StartupEnergy.Build(items, mwh, 0.5, 10000), i => i.Flagged);
        // 2% of everything drawn raises the bar above 0.5 Wh
        Assert.DoesNotContain(StartupEnergy.Build(items, mwh, 3, 100000), i => i.Flagged);
    }

    [Fact]
    public void Tasks_are_named_by_the_task_and_keep_the_exe_description_as_detail()
    {
        Assert.Equal("BMTestDummy", StartupClassifier.TaskName(@"\BMTestDummy"));
        Assert.Equal("Update", StartupClassifier.TaskName(@"\Vendor\Sub\Update"));
        var task = Raw("task", "BMTestDummy", @"C:\Windows\System32\cmd.exe", "Windows Command Processor");
        var dto = StartupEnergy.Build([task], new Dictionary<string, double>(), 1)[0];
        Assert.Equal("BMTestDummy", dto.Name);
        Assert.Equal("Windows Command Processor", dto.Detail);
    }

    [Fact]
    public void Defender_binaries_count_as_windows_items()
    {
        var pd = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        var exe = Path.Combine(pd, "Microsoft", "Windows Defender", "Platform", "9.9", "NoSuchFile.exe");
        Assert.True(StartupClassifier.IsWindowsItem(Raw("service", "WinDefend", exe), @"C:\Windows"));
        Assert.False(StartupClassifier.IsWindowsItem(Raw("service", "Other", @"C:\Other\Windows Defender\x.exe"), @"C:\Windows"));
    }

    [Fact]
    public void Turning_an_item_back_on_marks_the_original_change_undone_instead_of_adding_a_row()
    {
        using var t = new TempDb();
        var reg = new FakeStartupRegistry(); var svc = new FakeServices(); var task = new FakeTasks();
        svc.Types["Vantage"] = "Automatic";
        var id = StartupId.Make("service", "machine", "service", "Vantage");
        var src = new FakeStartupSource();
        src.Machine.Add(new StartupItemRaw(id, "Lenovo Vantage", "service", "Service · automatic", false, null, @"C:\Program Files\Lenovo.exe", null, true, "Automatic"));
        var service = new StartupService(t.Db, src, new StartupManager(reg, svc, task, false, () => Now), false,
            @"C:\Windows", () => true, () => Now, () => Now.AddHours(-3));

        var off = service.Set(new PipeRequest("startup_set", Id: id, Enabled: false, Name: "Vantage"));
        Assert.True(off.Ok);
        var on = service.Set(new PipeRequest("startup_set", Id: id, Enabled: true, Name: "Vantage"));
        Assert.True(on.Ok);

        var rows = t.Db.StartupChanges();
        var only = Assert.Single(rows);
        Assert.Equal(off.Change!.Id, only.Id);
        Assert.NotNull(only.UndoneUtc);
    }

    // ---- 7: what-if ----

    [Fact]
    public void What_if_groups_processes_of_one_app()
    {
        var pts = new List<LivePoint>();
        for (int i = 0; i < 10; i++)
            pts.Add(new LivePoint(Now.AddSeconds(-30 * (10 - i)), 30 / 3600.0, 100, false,
                new List<(int, string, double)> { (1, "brave.exe", 20), (2, "brave.exe", 15), (3, "code.exe", 5) }));

        var (min, list) = TimeLeftCalc.Compute(pts, Now, 30000, 5, n => n == "brave.exe" ? "Brave" : n);
        Assert.NotNull(min);
        Assert.Single(list, w => w.Name == "Brave");
        Assert.Equal(2, list.Count);
        Assert.Equal("Brave", list[0].Name);
    }
}
