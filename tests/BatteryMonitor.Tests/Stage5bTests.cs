using System.Globalization;
using System.Text.Json;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

internal sealed class FakeStartupRegistry : IStartupRegistry
{
    public readonly Dictionary<ApprovedRef, byte[]> Values = new();
    public bool Deny;
    public byte[]? ReadApproved(ApprovedRef r) => Values.GetValueOrDefault(r);
    public void WriteApproved(ApprovedRef r, byte[] data)
    {
        if (Deny) throw new UnauthorizedAccessException();
        Values[r] = data;
    }
}

internal sealed class FakeServices : IServiceConfig
{
    public readonly Dictionary<string, string> Types = new();
    public string? GetStartType(string name) => Types.GetValueOrDefault(name);
    public string? SetStartType(string name, string startType) { Types[name] = startType; return null; }
}

internal sealed class FakeTasks : ITaskConfig
{
    public readonly Dictionary<string, bool> Enabled = new();
    public bool? GetEnabled(string path) => Enabled.TryGetValue(path, out var b) ? b : null;
    public string? SetEnabled(string path, bool enabled) { Enabled[path] = enabled; return null; }
}

internal sealed class FakeStartupSource : IStartupSource
{
    public List<StartupItemRaw> User = new(), Machine = new();
    public List<StartupItemRaw> EnumerateUser() => User;
    public List<StartupItemRaw> EnumerateMachine() => Machine;
}

public sealed class StartupAuditTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static StartupItemRaw Item(string kind, string scope, string key, string name, string? exe, bool enabled = true,
        string? label = null, string? startType = null) =>
        new(StartupId.Make(kind, scope, key, name), name, kind, "src", scope is "HKCU" or "user", exe, exe, label ?? StartupCommand.ExeStem(exe), enabled, startType);

    // ---- StartupApproved bytes ----

    [Fact]
    public void Approved_bytes_are_read_like_task_manager()
    {
        Assert.True(StartupApproved.IsEnabled(null));
        Assert.True(StartupApproved.IsEnabled([]));
        Assert.True(StartupApproved.IsEnabled([0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.True(StartupApproved.IsEnabled([0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.False(StartupApproved.IsEnabled([0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void Approved_bytes_are_written_as_03_plus_filetime_or_02_plus_zeros()
    {
        var off = StartupApproved.Build(false, Now);
        Assert.Equal(12, off.Length);
        Assert.Equal(3, off[0]);
        Assert.False(StartupApproved.IsEnabled(off));
        Assert.Equal(Now.ToFileTimeUtc(), BitConverter.ToInt64(off, 4));
        Assert.Equal(Now, StartupApproved.DisabledAt(off));

        var on = StartupApproved.Build(true, Now);
        Assert.Equal(12, on.Length);
        Assert.Equal(2, on[0]);
        Assert.All(on.Skip(1), b => Assert.Equal(0, b));
        Assert.True(StartupApproved.IsEnabled(on));
        Assert.Null(StartupApproved.DisabledAt(on));
    }

    [Fact]
    public void Item_ids_map_to_the_right_approved_key_and_scope()
    {
        var hkcu = StartupId.Approved(StartupId.Make("run", "HKCU", "Run", "OneDrive"))!;
        Assert.Equal(new ApprovedRef(false, "Run", "OneDrive"), hkcu);
        Assert.Equal(new ApprovedRef(true, "Run32", "X"), StartupId.Approved(StartupId.Make("run", "HKLM", "Run32", "X")));
        Assert.Equal(new ApprovedRef(true, "StartupFolder", "a.lnk"), StartupId.Approved(StartupId.Make("folder", "common", "StartupFolder", "a.lnk")));
        Assert.Equal(new ApprovedRef(false, "StartupFolder", "a.lnk"), StartupId.Approved(StartupId.Make("folder", "user", "StartupFolder", "a.lnk")));
        Assert.Null(StartupId.Approved(StartupId.Make("task", "machine", "task", @"\Foo")));
        Assert.True(StartupId.IsUserScope(StartupId.Make("run", "HKCU", "Run", "a")));
        Assert.False(StartupId.IsUserScope(StartupId.Make("run", "HKLM", "Run", "a")));
        Assert.False(StartupId.TryParse("garbage", out _, out _, out _, out _));
        Assert.True(StartupId.TryParse("run|HKCU|Run|a|b", out _, out _, out _, out var name));
        Assert.Equal("a|b", name);
    }

    [Fact]
    public void Exe_is_taken_from_run_commands()
    {
        Assert.Equal(@"C:\Program Files\Foo\foo.exe", StartupCommand.ExtractExe("\"C:\\Program Files\\Foo\\foo.exe\" --minimized"));
        Assert.Equal(@"C:\Program Files\Foo Bar\foo.exe", StartupCommand.ExtractExe(@"C:\Program Files\Foo Bar\foo.exe -x"));
        Assert.Equal("Foo", StartupCommand.ExeStem(@"C:\x\Foo.exe"));
        Assert.Null(StartupCommand.ExtractExe("  "));
    }

    // ---- exclusion ----

    [Fact]
    public void Windows_own_items_are_hidden_and_counted_not_listed()
    {
        var items = new[]
        {
            Item("task", "machine", "task", @"\Microsoft\Windows\Defrag\ScheduledDefrag", @"C:\Windows\system32\defrag.exe"),
            Item("task", "machine", "task", @"\Adobe Updater", @"C:\Program Files\Adobe\up.exe"),
            Item("service", "machine", "service", "Spooler", @"C:\Windows\System32\spoolsv.exe", startType: "Automatic"),
            Item("service", "machine", "service", "LenovoVantage", @"C:\Program Files\Lenovo\lv.exe", startType: "Automatic"),
            Item("run", "HKLM", "Run", "SecurityHealth", @"C:\Windows\system32\SecurityHealthSystray.exe"),
            Item("run", "HKCU", "Run", "OneDrive", @"C:\Users\z\AppData\Local\Microsoft\OneDrive\OneDrive.exe"),
        };
        var (visible, win, prot) = StartupClassifier.Classify(items, @"C:\Windows");
        Assert.Equal(3, win);
        Assert.Equal(0, prot);
        Assert.Equal(["Adobe Updater", "LenovoVantage", "OneDrive"], visible.Select(v => StartupId.TryParse(v.Id, out _, out _, out _, out var n) ? n.TrimStart('\\') : "").OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Protected_names_and_battery_monitor_are_hidden_and_duplicates_dropped()
    {
        var items = new[]
        {
            Item("run", "HKCU", "Run", "Claude", @"C:\Users\z\AppData\Local\AnthropicClaude\claude.exe"),
            Item("run", "HKCU", "Run", "BatteryMonitor.Tray", @"C:\Apps\BatteryMonitor.Tray.exe"),
            Item("service", "machine", "service", "BatteryMonitor", @"C:\Apps\BatteryMonitor.Service.exe", startType: "Automatic"),
            Item("run", "HKCU", "Run", "Sync", @"C:\tools\rclone.exe"),
            Item("run", "HKCU", "Run", "Steam", @"C:\Steam\steam.exe"),
            Item("run", "HKCU", "Run", "Steam", @"C:\Steam\steam.exe"), // same id from the tray and a console-run service
        };
        var (visible, win, prot) = StartupClassifier.Classify(items, @"C:\Windows", RulesConfig.DefaultProtected);
        Assert.Equal(0, win);
        Assert.Equal(4, prot);
        Assert.Single(visible);
        Assert.EndsWith("Steam", visible[0].Id);
    }

    // ---- energy ----

    [Fact]
    public void Energy_is_matched_by_label_or_exe_and_the_heaviest_third_that_is_on_is_flagged()
    {
        var items = new[]
        {
            Item("run", "HKCU", "Run", "Teams", @"C:\t\Teams.exe", label: "Microsoft Teams"),
            Item("run", "HKCU", "Run", "Brave", @"C:\b\brave.exe", label: "Brave Browser"),
            Item("run", "HKCU", "Run", "Quiet", @"C:\q\quiet.exe"),
            Item("run", "HKCU", "Run", "Heavy but off", @"C:\h\heavy.exe", enabled: false),
            Item("task", "machine", "task", @"\Nothing", @"C:\n\none.exe"),
            Item("run", "HKCU", "Run", "ByExeStem", @"C:\e\stem.exe", label: "Some Unmatched Label"),
        };
        var apps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Microsoft Teams"] = 4200, ["brave browser"] = 7000, ["Quiet"] = 0, ["heavy"] = 9000, ["stem"] = 100,
        };
        var list = StartupEnergy.Build(items, apps, daysOfData: 7);

        Assert.Equal(["Heavy but off", "Brave", "Teams", "ByExeStem", "Quiet", @"\Nothing"],
            list.Select(l => StartupId.TryParse(l.Id, out _, out _, out _, out var n) ? n : "").ToArray());
        var byName = list.ToDictionary(l => l.Id);
        Assert.Equal(4200, byName[items[0].Id].EnergyMwh);
        Assert.Equal(600, byName[items[0].Id].PerDayMwh);
        Assert.Equal(100, byName[items[5].Id].EnergyMwh);
        Assert.Null(byName[items[4].Id].EnergyMwh);

        // 6 items: the top 2 by energy are Heavy (off, so not flagged) and Brave.
        Assert.Equal([items[1].Id], list.Where(l => l.Flagged).Select(l => l.Id).ToArray());
    }

    [Fact]
    public void Per_day_needs_some_days_of_data_and_the_aside_estimate_divides_by_discharge_power()
    {
        var items = new[] { Item("run", "HKCU", "Run", "A", @"C:\a.exe") };
        var apps = new Dictionary<string, double> { ["a"] = 700 };
        Assert.Null(StartupEnergy.Build(items, apps, 0.1)[0].PerDayMwh);
        Assert.Equal(350, StartupEnergy.Build(items, apps, 2)[0].PerDayMwh);
        Assert.Equal(3.6, StartupEnergy.ExtraMinutesPerDay(600, 10)!.Value, 6);   // 0.6 Wh per day at 10 W = 3.6 min
        Assert.Null(StartupEnergy.ExtraMinutesPerDay(600, null));
        Assert.Null(StartupEnergy.ExtraMinutesPerDay(0, 10));
    }

    // ---- change record and undo, fakes behind the interfaces ----

    private static (StartupManager Mgr, FakeStartupRegistry Reg, FakeServices Svc, FakeTasks Task) Manager(bool user)
    {
        var reg = new FakeStartupRegistry(); var svc = new FakeServices(); var task = new FakeTasks();
        return (new StartupManager(reg, svc, task, user, () => Now), reg, svc, task);
    }

    [Fact]
    public void Turning_a_run_item_off_writes_only_the_approved_flag_and_undo_restores_it()
    {
        var (mgr, reg, _, _) = Manager(user: true);
        var id = StartupId.Make("run", "HKCU", "Run", "OneDrive");
        var key = StartupId.Approved(id)!;
        reg.Values[key] = StartupApproved.Build(true, Now); // enabled before

        var (res, change) = mgr.SetEnabled(id, false, "OneDrive", 300);
        Assert.True(res.Ok);
        Assert.False(StartupApproved.IsEnabled(reg.Values[key]));
        Assert.Single(reg.Values);                     // nothing else was written
        Assert.NotNull(change);
        Assert.Equal("enabled", change!.Prev);
        Assert.Equal("disabled", change.New);
        Assert.Equal(id, change.ItemId);
        Assert.Equal(300.0, change.PerDayMwh);

        Assert.True(mgr.Restore(change).Ok);
        Assert.True(StartupApproved.IsEnabled(reg.Values[key]));
        Assert.Equal(2, reg.Values[key][0]);
    }

    [Fact]
    public void A_service_goes_from_automatic_to_manual_and_back_to_its_exact_previous_type()
    {
        var (mgr, _, svc, _) = Manager(user: false);
        var id = StartupId.Make("service", "machine", "service", "Vantage");
        svc.Types["Vantage"] = "AutomaticDelayed";

        var (res, change) = mgr.SetEnabled(id, false);
        Assert.True(res.Ok);
        Assert.Equal("Manual", svc.Types["Vantage"]);
        Assert.Equal("AutomaticDelayed", change!.Prev);
        Assert.Equal("Manual", change.New);

        Assert.True(mgr.Restore(change).Ok);
        Assert.Equal("AutomaticDelayed", svc.Types["Vantage"]);
    }

    [Fact]
    public void A_task_is_disabled_and_enabled_again_and_a_no_op_records_nothing()
    {
        var (mgr, _, _, tasks) = Manager(user: false);
        var id = StartupId.Make("task", "machine", "task", @"\Adobe\Updater");
        tasks.Enabled[@"\Adobe\Updater"] = true;

        var (r1, c1) = mgr.SetEnabled(id, false);
        Assert.True(r1.Ok);
        Assert.False(tasks.Enabled[@"\Adobe\Updater"]);
        var (r2, c2) = mgr.SetEnabled(id, false);
        Assert.True(r2.Ok);
        Assert.Null(c2);                                // already off: no change record
        Assert.True(mgr.Restore(c1!).Ok);
        Assert.True(tasks.Enabled[@"\Adobe\Updater"]);

        var (missing, none) = mgr.SetEnabled(StartupId.Make("task", "machine", "task", @"\Gone"), false);
        Assert.False(missing.Ok);
        Assert.Null(none);
    }

    [Fact]
    public void Items_belong_to_the_tray_or_the_service_and_missing_rights_give_a_clear_error()
    {
        var (service, _, _, _) = Manager(user: false);
        var (tray, reg, _, _) = Manager(user: true);
        var hkcu = StartupId.Make("run", "HKCU", "Run", "A");
        var hklm = StartupId.Make("run", "HKLM", "Run", "B");
        Assert.False(service.SetEnabled(hkcu, false).Result.Ok);
        Assert.Contains("tray", service.SetEnabled(hkcu, false).Result.Message);
        Assert.False(tray.SetEnabled(hklm, false).Result.Ok);

        var (svcMgr, svcReg, _, _) = Manager(user: false);
        svcReg.Deny = true;
        var r = svcMgr.SetEnabled(hklm, false).Result;
        Assert.False(r.Ok);
        Assert.Equal(StartupManager.NeedsAdmin, r.Message);
        Assert.Empty(svcReg.Values);
    }

    [Fact]
    public void Service_stores_changes_and_undo_restores_once()
    {
        using var t = new TempDb();
        var reg = new FakeStartupRegistry(); var svc = new FakeServices(); var task = new FakeTasks();
        svc.Types["Vantage"] = "Automatic";
        var id = StartupId.Make("service", "machine", "service", "Vantage");
        var src = new FakeStartupSource();
        src.Machine.Add(new StartupItemRaw(id, "Lenovo Vantage", "service", "Service · automatic", false, null, @"C:\Program Files\Lenovo.exe", null, true, "Automatic"));
        var service = new StartupService(t.Db, src, new StartupManager(reg, svc, task, false, () => Now), false,
            @"C:\Windows", () => true, () => Now, () => Now.AddHours(-3));

        var set = service.Set(new PipeRequest("startup_set", Id: id, Enabled: false, Name: "Lenovo Vantage", PerDayMwh: 250));
        Assert.True(set.Ok);
        Assert.Equal("Manual", svc.Types["Vantage"]);
        var stored = Assert.Single(service.Changes());
        Assert.Equal("Lenovo Vantage", stored.Name);
        Assert.Equal("Automatic", stored.Prev);
        Assert.Equal("Manual", stored.New);
        Assert.Null(stored.UndoneUtc);

        var undo = service.Set(new PipeRequest("startup_set", ChangeId: stored.Id));
        Assert.True(undo.Ok);
        Assert.Equal("Automatic", svc.Types["Vantage"]);
        Assert.NotNull(Assert.Single(service.Changes()).UndoneUtc);
        Assert.False(service.Set(new PipeRequest("startup_set", ChangeId: stored.Id)).Ok);   // only once
        Assert.False(service.Set(new PipeRequest("startup_set", ChangeId: 999)).Ok);

        // The tray's own changes are recorded through startup_record, and only for user-context items.
        var userChange = new StartupChangeDto(0, Now, StartupId.Make("run", "HKCU", "Run", "OneDrive"), "OneDrive", "run", "enabled", "disabled", null, 80);
        var rec = service.Record(new PipeRequest("startup_record", Change: userChange));
        Assert.True(rec.Ok);
        Assert.False(service.Record(new PipeRequest("startup_record", Change: userChange with { ItemId = id })).Ok);
        Assert.True(service.Record(new PipeRequest("startup_record", ChangeId: rec.Change!.Id)).Ok);
        Assert.Equal(2, service.Changes().Count);
    }

    [Fact]
    public void Startup_list_hides_windows_items_merges_the_trays_items_and_reports_boot_state()
    {
        using var t = new TempDb();
        var src = new FakeStartupSource();
        src.Machine.Add(Item("task", "machine", "task", @"\Microsoft\Windows\X\Y", @"C:\Windows\x.exe"));
        src.Machine.Add(Item("service", "machine", "service", "Foo", @"C:\Foo\foo.exe", startType: "Automatic"));
        var fromTray = new List<StartupItemRaw> { Item("run", "HKCU", "Run", "OneDrive", @"C:\o\OneDrive.exe"), Item("run", "HKLM", "Run", "Smuggled", @"C:\s.exe") };
        var boot = Now.AddMinutes(-30);
        var service = new StartupService(t.Db, src, new StartupManager(new FakeStartupRegistry(), new FakeServices(), new FakeTasks(), false), false,
            @"C:\Windows", () => false, () => Now, () => boot);

        var list = service.List(fromTray);
        Assert.Equal(1, list.WindowsHidden);
        Assert.Equal(2, list.Items.Count);               // Foo and OneDrive; a machine item sent by the tray is ignored
        Assert.False(list.CanChangeMachine);
        Assert.Equal("no_data", list.LastBoot.State);    // no samples after boot: the service was not running

        t.Db.InsertProcesses([
            new ProcessSample(boot.AddMinutes(1), 10, 1, "Teams.exe", null, 5, 500, 1000, null, 3.0),
            new ProcessSample(boot.AddMinutes(1), 11, 1, "slack.exe", null, 5, 500, 1000, null, 1.0),
            new ProcessSample(boot.AddMinutes(20), 12, 1, "late.exe", null, 5, 500, 1000, null, 50.0), // outside the first 10 minutes
        ]);
        var lb = service.LastBoot(Now);
        Assert.Equal("ok", lb.State);
        Assert.Equal(4.0, lb.TotalMwh, 6);
        Assert.Equal(["Teams.exe", "slack.exe"], lb.Apps.Select(a => a.Name).ToArray());
    }

    // ---- pipe ----

    private static PipeServer Server(Db db, StartupService? startup = null, WeeklyReportService? reports = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PipeName"] = "x" + Guid.NewGuid().ToString("N") }).Build();
        return new PipeServer(new LiveState(), db, config, NullLogger<PipeServer>.Instance, startup: startup, reports: reports);
    }

    [Fact]
    public void Pipe_ops_serve_startup_reports_and_exports_and_refuse_foreign_report_paths()
    {
        using var t = new TempDb();
        var dir = Path.Combine(Path.GetTempPath(), "bm5b-" + Guid.NewGuid().ToString("N"), "reports");
        try
        {
            var reports = new WeeklyReportService(t.Db, dir, TimeZoneInfo.Utc);
            var startup = new StartupService(t.Db, new FakeStartupSource(), new StartupManager(new FakeStartupRegistry(), new FakeServices(), new FakeTasks(), false), false,
                @"C:\Windows", () => true, () => Now, () => Now.AddHours(-1));
            using var server = Server(t.Db, startup, reports);

            Assert.Empty(JsonSerializer.Deserialize<List<StartupChangeDto>>(server.Handle("""{"op":"startup_changes"}"""), PipeProtocol.Json)!);
            Assert.True(JsonSerializer.Deserialize<StartupListDto>(server.Handle("""{"op":"startup_list"}"""), PipeProtocol.Json)!.CanChangeMachine);
            Assert.False(JsonSerializer.Deserialize<StartupSetDto>(server.Handle("""{"op":"startup_set","id":"nonsense","enabled":false}"""), PipeProtocol.Json)!.Ok);

            Assert.Empty(JsonSerializer.Deserialize<ReportsListDto>(server.Handle("""{"op":"reports_list"}"""), PipeProtocol.Json)!.Reports);
            var outside = Path.Combine(dir, "..", "secret.txt");
            var req = JsonSerializer.Serialize(new PipeRequest("report_get", Path: outside), PipeProtocol.Json);
            var got = JsonSerializer.Deserialize<ReportGetDto>(server.Handle(req), PipeProtocol.Json)!;
            Assert.False(got.Ok);

            t.Db.InsertBattery(new BatterySample(Now.AddHours(-2), 80, false, -9000, 40000, 50000), 100);
            var exp = JsonSerializer.Deserialize<ExportDto>(server.Handle(JsonSerializer.Serialize(new PipeRequest("export_battery", FromUtc: Now.AddDays(-1), ToUtc: Now.AddDays(1)), PipeProtocol.Json)), PipeProtocol.Json)!;
            Assert.Equal(["utc", "local_time", "percent", "on_ac", "rate_mw", "remaining_mwh", "full_mwh"], exp.Columns);
            Assert.Single(exp.Rows);
            var apps = JsonSerializer.Deserialize<ExportDto>(server.Handle("""{"op":"export_apps"}"""), PipeProtocol.Json)!;
            Assert.Equal(["hour_local", "app", "energy_mwh", "estimate"], apps.Columns);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(dir)!, true); } catch { } }
    }

    // ---- CSV ----

    [Fact]
    public void Csv_quotes_per_rfc_4180_and_uses_the_invariant_culture()
    {
        Assert.Equal("plain", Csv.Field("plain"));
        Assert.Equal("\"a,b\"", Csv.Field("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", Csv.Field("say \"hi\""));
        Assert.Equal("\"line1\r\nline2\"", Csv.Field("line1\r\nline2"));
        Assert.Equal("", Csv.Field(null));

        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1.5,\"Brave, Inc\",,7", Csv.Row([1.5, "Brave, Inc", null, 7]));
            var json = JsonSerializer.Deserialize<object?[]>("""[1.25,"x,y",null,true]""")!;
            Assert.Equal("1.25,\"x,y\",,true", Csv.Row(json));
        }
        finally { CultureInfo.CurrentCulture = old; }

        Assert.Equal("a,b\r\n1,\"2,3\"\r\n", Csv.Build(["a", "b"], [[1, "2,3"]]));
    }
}

public sealed class WeeklyReportTests
{
    private static readonly DateTime Mon = new(2026, 11, 23);

    private static WeekData Sample() => new("2026-11-23", "23 – 29 Nov", 212.4, 11.8, 20, 6, 3, 91, -0.2,
        [new WeekLine("Screen & idle baseline", 30), new WeekLine("Brave <b>", 17.2), new WeekLine("Java", 14)],
        Enumerable.Range(0, 7).Select(i => new WeekDay(((DayOfWeek)((i + 1) % 7)).ToString()[..3], 20 + i * 5)).ToList(),
        new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void A_week_is_due_on_the_next_monday_at_nine_local()
    {
        // Monday 23 Nov: the week of 16 Nov is due at 09:00; before that, the week of 9 Nov is the newest due.
        Assert.Equal(new DateTime(2026, 11, 9), WeeklyReport.DueWeekStart(new DateTime(2026, 11, 23, 8, 59, 59)));
        Assert.Equal(new DateTime(2026, 11, 16), WeeklyReport.DueWeekStart(new DateTime(2026, 11, 23, 9, 0, 0)));
        Assert.Equal(new DateTime(2026, 11, 16), WeeklyReport.DueWeekStart(new DateTime(2026, 11, 25, 13, 0, 0)));   // late start, mid-week
        Assert.Equal(new DateTime(2026, 11, 16), WeeklyReport.DueWeekStart(new DateTime(2026, 11, 29, 23, 59, 0)));  // Sunday
        Assert.Equal(new DateTime(2026, 11, 23), WeeklyReport.DueWeekStart(new DateTime(2026, 11, 30, 9, 0, 1)));
    }

    [Fact]
    public void A_week_is_generated_once()
    {
        var now = new DateTime(2026, 11, 30, 9, 30, 0);
        Assert.Equal(Mon, WeeklyReport.WeekToGenerate(now, null));
        Assert.Equal(Mon, WeeklyReport.WeekToGenerate(now, "2026-11-16"));
        Assert.Null(WeeklyReport.WeekToGenerate(now, "2026-11-23"));
        Assert.Null(WeeklyReport.WeekToGenerate(now.AddDays(3), "2026-11-23"));
        Assert.Equal(new DateTime(2026, 11, 30), WeeklyReport.WeekToGenerate(now.AddDays(7), "2026-11-23"));
    }

    [Fact]
    public void Labels_and_file_names()
    {
        Assert.Equal("23 – 29 Nov", WeeklyReport.Label(Mon));
        Assert.Equal("28 Dec – 3 Jan", WeeklyReport.Label(new DateTime(2026, 12, 28)));
        Assert.Equal("week-2026-11-23.html", WeeklyReport.FileName(Mon));
    }

    [Fact]
    public void Builder_writes_the_figures_lines_chart_and_a_summary_and_escapes_names()
    {
        var html = WeeklyReport.Build(Sample());
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("Week of 23 – 29 Nov", html);
        Assert.Contains("212.4 Wh", html);
        Assert.Contains("11.8%/h", html);
        Assert.Contains("20% over 6 sleeps", html);
        Assert.Contains("91% (−0.2%)", html);
        Assert.Contains("Screen &amp; idle baseline", html);
        Assert.Contains("Brave &lt;b&gt;", html);
        Assert.DoesNotContain("Brave <b>", html);
        Assert.Contains("<svg", html);
        Assert.DoesNotContain("base64", html);
        Assert.DoesNotContain("<script src", html);

        var back = WeeklyReport.ParseSummary(html)!;
        Assert.Equal(212.4, back.DrawnWh);
        Assert.Equal(3, back.Lines.Count);
        Assert.Equal("Brave <b>", back.Lines[1].Name);
        Assert.Equal(7, back.Days.Count);
        Assert.Null(WeeklyReport.ParseSummary("<html></html>"));
    }

    [Fact]
    public void Builder_handles_a_quiet_week()
    {
        var html = WeeklyReport.Build(new WeekData("2026-11-23", "23 – 29 Nov", 0, null, 0, 0, 0, null, null, [], [], DateTime.UtcNow));
        Assert.Contains("no sleeps recorded", html);
        Assert.Contains("no reading", html);
        Assert.Contains("No energy was attributed", html);
    }

    [Fact]
    public void Service_writes_the_due_week_once_with_an_alert_and_skips_weeks_without_data()
    {
        using var t = new TempDb();
        var dir = Path.Combine(Path.GetTempPath(), "bm5b-" + Guid.NewGuid().ToString("N"), "reports");
        try
        {
            var svc = new WeeklyReportService(t.Db, dir, TimeZoneInfo.Utc);
            var wed = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);    // the last full week is 23 - 29 Nov

            // No data: nothing written, and it is not retried every hour.
            Assert.Null(svc.Tick(wed));
            Assert.False(Directory.Exists(dir));
            Assert.Equal("2026-11-23", t.Db.GetMeta(WeeklyReport.MetaKey));

            t.Db.SetMeta(WeeklyReport.MetaKey, null);
            for (int i = 0; i < 6; i++)
                t.Db.InsertBattery(new BatterySample(new DateTime(2026, 11, 24, 10, i * 10, 0, DateTimeKind.Utc), 80 - 2 * i, false, -9000, 30000, 50000), 300);
            t.Db.InsertBattery(new BatterySample(new DateTime(2026, 11, 24, 11, 0, 0, DateTimeKind.Utc), 68, false, -9000, 30000, 50000), 300);
            t.Db.RollupPending(wed, null, TimeZoneInfo.Utc);

            var alert = svc.Tick(wed)!;                                          // late start: still writes the last complete week
            Assert.Equal("weekly", alert.Kind);
            var path = Path.Combine(dir, "week-2026-11-23.html");
            Assert.True(File.Exists(path));
            Assert.Equal(path, ReportPaths.PathFromMessage(alert.Message));
            Assert.Null(svc.Tick(wed.AddHours(1)));                              // once per week

            var list = svc.ListWithLatest();
            Assert.Equal(["2026-11-23"], list.Reports.Select(r => r.WeekStart).ToArray());
            Assert.Equal("23 – 29 Nov", list.Latest!.Label);
            Assert.True(list.Latest.DrawnWh > 0);
            Assert.Equal(7, list.Latest.Days.Count);
            Assert.True(svc.Get(path).Ok);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(dir)!, true); } catch { } }
    }

    [Fact]
    public void Report_paths_must_be_week_files_directly_inside_the_reports_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm5b-paths", "reports");
        string In(string name) => Path.Combine(dir, name);
        Assert.True(ReportPaths.IsValid(dir, In("week-2026-11-23.html")));
        Assert.False(ReportPaths.IsValid(dir, Path.Combine(dir, "..", "reports", "week-2026-11-23.html")));   // contains ..
        Assert.False(ReportPaths.IsValid(dir, Path.Combine(dir, "..", "week-2026-11-23.html")));
        Assert.False(ReportPaths.IsValid(dir, Path.Combine(Path.GetTempPath(), "bm5b-paths", "reports-evil", "week-2026-11-23.html")));
        Assert.False(ReportPaths.IsValid(dir, Path.Combine(Path.GetTempPath(), "week-2026-11-23.html")));
        Assert.False(ReportPaths.IsValid(dir, In("notes.html")));
        Assert.False(ReportPaths.IsValid(dir, In("week-2026-11-23.exe")));
        Assert.False(ReportPaths.IsValid(dir, Path.Combine(dir, "sub", "week-2026-11-23.html")));
        Assert.False(ReportPaths.IsValid(dir, @"C:\Windows\System32\cmd.exe"));
        Assert.False(ReportPaths.IsValid(dir, ""));
        Assert.False(ReportPaths.IsValid(dir, null));
    }
}
