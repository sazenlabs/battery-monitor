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
        Assert.True(PipeAuthorization.Decide(op, Console1, Me).Ok);
        Assert.True(PipeAuthorization.Decide(op, Admin, process ? Me : null).Ok);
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
        Assert.True(PipeAuthorization.Decide(op, Console1, Me.ToLowerInvariant()).Ok);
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
    public static IEnumerable<object[]> Mutating() => PipeAuthorization.MutatingOps.Select(o => new object[] { o });
    public static IEnumerable<object[]> AllOps() => PipeAuthorization.AllOps.Select(o => new object[] { o });
}
