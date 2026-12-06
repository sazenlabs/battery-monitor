using System.Text.Json;
using System.Text.RegularExpressions;
using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

public class Stage6Tests
{
    private const string Me = "S-1-5-21-1-2-3-1001";
    private const string Other = "S-1-5-21-1-2-3-1002";

    private static readonly CallerInfo Stranger = new(true, Other, false, false);
    private static readonly CallerInfo Console1 = new(true, Me, true, false);
    private static readonly CallerInfo Admin = new(true, Other, false, true);
    private static readonly CallerInfo Remote = new(false, Me, true, true);

    [Theory]
    [MemberData(nameof(ReadOnly))]
    public void ReadOnlyOps_AllowedForAnyLocalUser(string op)
    {
        Assert.True(PipeAuthorization.Decide(op, Stranger).Ok);
        Assert.True(PipeAuthorization.Decide(op, Console1).Ok);
        Assert.False(PipeAuthorization.Decide(op, Remote).Ok);
    }

    [Theory]
    [MemberData(nameof(Mutating))]
    public void MutatingOps_OnlyConsoleUserOrElevatedAdmin(string op)
    {
        bool process = PipeAuthorization.ProcessOps.Contains(op);
        Assert.False(PipeAuthorization.Decide(op, Stranger, Other).Ok);
        Assert.False(PipeAuthorization.Decide(op, Remote, Me).Ok);
        Assert.True(PipeAuthorization.Decide(op, Console1, Me, Medium).Ok);
        Assert.True(PipeAuthorization.Decide(op, Admin, process ? Me : null).Ok);
    }

    private const int Medium = 0x2000, High = 0x3000;

    [Theory]
    [InlineData("kill")]
    [InlineData("suspend")]
    [InlineData("resume")]
    public void ProcessOps_RefuseTheSameUsersElevatedProcess(string op)
    {
        var (ok, err) = PipeAuthorization.Decide(op, Console1, Me, High);
        Assert.False(ok);
        Assert.Equal(PipeAuthorization.HigherIntegrity, err);
        Assert.False(PipeAuthorization.Decide(op, Console1, Me, null).Ok); // integrity unknown: refused
        Assert.True(PipeAuthorization.Decide(op, Admin, Me, High).Ok);     // an elevated admin may
        Assert.True(PipeAuthorization.Decide(op, Console1 with { IntegrityRid = High }, Me, High).Ok);
    }

    [Theory]
    [MemberData(nameof(PrivateRead))]
    public void PrivateReadOps_OnlyConsoleUserOrAdmin(string op)
    {
        Assert.False(PipeAuthorization.Decide(op, Stranger).Ok);
        Assert.True(PipeAuthorization.Decide(op, Console1).Ok);
        Assert.True(PipeAuthorization.Decide(op, Admin).Ok);
        Assert.False(PipeAuthorization.Decide(op, Remote).Ok);
    }

    [Fact]
    public void Handle_KillWithAnotherName_IsRefused_PidWasReused()
    {
        var server = Server(out _);
        server.OwnerOf = _ => Me;
        server.IntegrityOfPid = _ => Medium;
        server.NameOfPid = _ => "otherapp";
        var r = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"kill","pid":999999,"name":"someapp.exe"}""", Console1), PipeProtocol.Json)!;
        Assert.False(r.Ok);
        Assert.Contains("different program", r.Message);
    }

    [Fact]
    public void ReadLine_RefusesAnOverlongRequest()
    {
        var big = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('x', 5000) + "\n"));
        Assert.Null(PipeServer.ReadLineAsync(big, 4096, CancellationToken.None).GetAwaiter().GetResult());
        var ok = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"status\"}\r\nrest"));
        Assert.Equal("{\"op\":\"status\"}", PipeServer.ReadLineAsync(ok, 4096, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public void RulesSet_RecordsWhoSavedThem_NotWhatTheClientSent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var rules = new RulesStore(Path.Combine(dir, "rules.json"));
        var server = new PipeServer(new LiveState(), new Db(Path.Combine(dir, "t.db")), new ConfigurationBuilder().Build(),
            NullLogger<PipeServer>.Instance, rules);
        server.Handle("""{"op":"rules_set","rules":{"actsForAnyone":true,"actsForSid":"S-1-5-18"}}""", Console1);
        Assert.False(rules.Get().ActsForAnyone);
        Assert.Equal(Me, rules.Get().ActsForSid);
        server.Handle("""{"op":"rules_set","rules":{}}""", Admin);
        Assert.True(rules.Get().ActsForAnyone);
        Assert.Null(rules.Get().ActsForSid);
    }

    [Fact]
    public void RuleScope_ActsOnlyOnTheSaversProcesses()
    {
        var owners = new Dictionary<int, string?> { [1] = Me, [2] = Other, [3] = null };
        var scope = new RuleScope(pid => owners[pid], () => Other);
        var mine = new RulesConfig { ActsForSid = Me };
        Assert.True(scope.Allows(mine, 1));
        Assert.False(scope.Allows(mine, 2));
        Assert.False(scope.Allows(mine, 3));
        Assert.True(scope.Allows(new RulesConfig { ActsForAnyone = true }, 2));
        Assert.True(scope.Allows(new RulesConfig(), 2));  // older file: the console user's (Other) processes only
        Assert.False(scope.Allows(new RulesConfig(), 1));
        Assert.False(new RuleScope(_ => Me, () => null).Allows(new RulesConfig(), 1)); // nobody at the console: nothing
    }

    [Fact]
    public void PathPrivacy_HidesOtherProfilesOnly()
    {
        var p = new PathPrivacy(@"C:\Users", @"C:\Users\me");
        Assert.True(p.Shows(@"C:\Users"));
        Assert.True(p.Shows(@"C:\Users\me\Downloads\a.iso"));
        Assert.True(p.Shows(@"C:\Users\Public\x"));
        Assert.True(p.Shows(@"D:\Games\x"));
        Assert.False(p.Shows(@"C:\Users\admin\secret.txt"));
        Assert.False(p.Shows(@"C:\Users\meanwhile\x")); // a name starting like the own one is not the own profile
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("suspend")]
    [InlineData("resume")]
    public void ProcessOps_NeedOwnershipUnlessElevatedAdmin(string op)
    {
        var (ok, err) = PipeAuthorization.Decide(op, Console1, Other);
        Assert.False(ok);
        Assert.Equal(PipeAuthorization.OwnProcessesOnly, err);
        Assert.False(PipeAuthorization.Decide(op, Console1, null).Ok);   // unknown owner
        Assert.True(PipeAuthorization.Decide(op, Console1, Me.ToLowerInvariant(), 0x2000).Ok);
        Assert.True(PipeAuthorization.Decide(op, Admin, Me).Ok);          // elevated admin: any owner
        Assert.True(PipeAuthorization.Decide(op, Admin, null).Ok);
        // An admin in another session who is not elevated is just a stranger.
        Assert.False(PipeAuthorization.Decide(op, new CallerInfo(true, Other, false, false), Other).Ok);
    }

    [Fact]
    public void UnknownOp_IsDenied()
    {
        Assert.False(PipeAuthorization.Decide("format_disk", Admin).Ok);
        Assert.False(PipeAuthorization.Decide(null, Admin).Ok);
    }

    [Fact]
    public void Classification_HasNoOverlap_AndMutatingProcessOpsAreMutating()
    {
        Assert.Empty(PipeAuthorization.ReadOnlyOps.Intersect(PipeAuthorization.MutatingOps));
        Assert.Empty(PipeAuthorization.PrivateReadOps.Intersect(PipeAuthorization.MutatingOps));
        Assert.Empty(PipeAuthorization.PrivateReadOps.Intersect(PipeAuthorization.ReadOnlyOps));
        Assert.All(PipeAuthorization.ProcessOps, o => Assert.Contains(o, PipeAuthorization.MutatingOps));
    }

    private static PipeServer Server(out Db db)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        db = new Db(Path.Combine(dir, "t.db"));
        var cfg = new ConfigurationBuilder().Build();
        return new PipeServer(new LiveState(), db, cfg, NullLogger<PipeServer>.Instance);
    }

    [Theory]
    [MemberData(nameof(AllOps))]
    public void EveryClassifiedOp_IsHandledByTheServer(string op)
    {
        var server = Server(out _);
        var reply = server.Handle($"{{\"op\":\"{op}\"}}", Admin);
        Assert.DoesNotContain("Unknown op", reply);
    }

    [Fact]
    public void EveryOpTheServerHandles_IsClassified()
    {
        // Scan PipeServer.cs for its switch cases so a new op cannot skip classification.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "BatteryMonitor.Service", "PipeServer.cs")))
            dir = dir.Parent;
        if (dir is null) return; // sources not available (e.g. tests run elsewhere)
        var text = File.ReadAllText(Path.Combine(dir.FullName, "src", "BatteryMonitor.Service", "PipeServer.cs"));
        var ops = Regex.Matches(text, "case \"([a-z_]+)\":").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(ops);
        Assert.All(ops, o => Assert.True(PipeAuthorization.IsKnown(o), $"op '{o}' is not classified"));
    }

    [Fact]
    public void Handle_DeniesMutatingOpForStranger_AndRemote()
    {
        var server = Server(out _);
        var denied = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"screen_state","screenOn":true}""", Stranger), PipeProtocol.Json)!;
        Assert.False(denied.Ok);
        var remote = JsonSerializer.Deserialize<ActionResultDto>(server.Handle("""{"op":"status"}""", Remote), PipeProtocol.Json)!;
        Assert.False(remote.Ok);
        var allowed = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"screen_state","screenOn":true}""", Console1), PipeProtocol.Json)!;
        Assert.True(allowed.Ok);
    }

    [Fact]
    public void Handle_KillOfSomeoneElsesProcess_IsDenied_WithTheDocumentedMessage()
    {
        var server = Server(out _);
        server.OwnerOf = _ => Other;
        server.NameOfPid = _ => "someapp"; // pretend the PID is running and unprotected
        var r = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"kill","pid":999999}""", Console1), PipeProtocol.Json)!;
        Assert.False(r.Ok);
        Assert.Equal(PipeAuthorization.OwnProcessesOnly, r.Message);
    }

    [Fact]
    public void Handle_KillOfEndedProcess_SaysItEnded_NotNotYours()
    {
        var server = Server(out _);
        server.OwnerOf = _ => null; // the owner of an ended process can't be read
        server.NameOfPid = _ => null;
        var r = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"kill","pid":999999}""", Console1), PipeProtocol.Json)!;
        Assert.False(r.Ok);
        Assert.Equal("PID 999999 has already ended.", r.Message);
    }

    [Fact]
    public void Handle_ProtectedStillRefused_EvenForElevatedAdmin()
    {
        var server = Server(out _);
        var r = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle("""{"op":"kill","pid":4}""", Admin), PipeProtocol.Json)!;
        Assert.False(r.Ok);
        Assert.Contains("protected", r.Message);
        var self = JsonSerializer.Deserialize<ActionResultDto>(
            server.Handle($"{{\"op\":\"suspend\",\"pid\":{Environment.ProcessId}}}", Admin), PipeProtocol.Json)!;
        Assert.False(self.Ok);
    }

    [Fact]
    public void Handle_RulesSetDenied_ReturnsRulesSetShape()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new Db(Path.Combine(dir, "t.db"));
        var rules = new RulesStore(Path.Combine(dir, "rules.json"));
        var server = new PipeServer(new LiveState(), db, new ConfigurationBuilder().Build(), NullLogger<PipeServer>.Instance, rules);
        var r = JsonSerializer.Deserialize<RulesSetDto>(server.Handle("""{"op":"rules_set"}""", Stranger), PipeProtocol.Json)!;
        Assert.False(r.Ok);
        Assert.NotEmpty(r.Errors);
    }

    public static IEnumerable<object[]> ReadOnly() => PipeAuthorization.ReadOnlyOps.Select(o => new object[] { o });
    public static IEnumerable<object[]> PrivateRead() => PipeAuthorization.PrivateReadOps.Select(o => new object[] { o });
    public static IEnumerable<object[]> Mutating() => PipeAuthorization.MutatingOps.Select(o => new object[] { o });
    public static IEnumerable<object[]> AllOps() => PipeAuthorization.AllOps.Select(o => new object[] { o });
}

public class StartupAllowListTests
{
    [Fact]
    public void Set_refuses_an_item_that_is_not_on_the_startup_list()
    {
        using var t = new TempDb();
        var svc = new FakeServices();
        svc.Types["WinDefend"] = "Automatic";
        var service = new StartupService(t.Db, new FakeStartupSource(),
            new StartupManager(new FakeStartupRegistry(), svc, new FakeTasks(), false), false, @"C:\Windows", () => true);
        var r = service.Set(new PipeRequest("startup_set", Id: StartupId.Make("service", "machine", "service", "WinDefend"), Enabled: false));
        Assert.False(r.Ok);
        Assert.Equal("Automatic", svc.Types["WinDefend"]);
    }

    [Fact]
    public void Record_refuses_to_mark_a_machine_change_undone()
    {
        using var t = new TempDb();
        var service = new StartupService(t.Db, new FakeStartupSource(),
            new StartupManager(new FakeStartupRegistry(), new FakeServices(), new FakeTasks(), false), false, @"C:\Windows", () => true);
        long id = t.Db.InsertStartupChange(new StartupChangeDto(0, DateTime.UtcNow, "service|machine|service|X", "X", "service", "Automatic", "Manual", null, null));
        Assert.False(service.Record(new PipeRequest("startup_record", ChangeId: id)).Ok);
        Assert.Null(t.Db.StartupChange(id)!.UndoneUtc);
    }
}
