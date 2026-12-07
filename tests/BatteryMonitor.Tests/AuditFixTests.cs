using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BatteryMonitor.Tests;

/// <summary>Regression tests for the leads of security audit run 1 (2026-12-07).</summary>
public class AuditFixTests
{
    private const string Me = "S-1-5-21-1-2-3-1001";
    private const int Medium = 0x2000, High = 0x3000;

    [Theory]
    [InlineData(@"\\attacker\share\a.exe")]
    [InlineData(@"\\?\UNC\attacker\share\a.exe")]
    [InlineData(@"\\?\C:\x.exe")]
    [InlineData(@"\Device\HarddiskVolume3\x.exe")]
    [InlineData(@"C:x.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void LocalPath_RefusesNonDrivePaths(string? path) => Assert.False(LocalPath.IsLocal(path, _ => DriveType.Fixed));

    [Fact]
    public void LocalPath_AcceptsOnlyLocalDriveTypes()
    {
        Assert.True(LocalPath.IsLocal(@"C:\Windows\a.exe", _ => DriveType.Fixed));
        Assert.True(LocalPath.IsLocal(@"E:\x.exe", _ => DriveType.Removable));
        Assert.False(LocalPath.IsLocal(@"Z:\x.exe", _ => DriveType.Network));
        Assert.False(LocalPath.IsLocal(@"Q:\x.exe", _ => DriveType.NoRootDirectory));
        Assert.False(LocalPath.IsLocal(@"Q:\x.exe", _ => throw new IOException()));
    }

    [Fact]
    public void DisplayNames_DoesNotOpenANetworkPath()
    {
        // The file does not exist: the name comes from the exe name, and no network open is attempted for the UNC form.
        Assert.Equal("evil.exe", DisplayNames.Resolve(@"\\203.0.113.1\share\evil.exe", "evil.exe"));
    }

    /// <summary>A pipe end whose client never reads or closes: reads wait until cancelled.</summary>
    private sealed class SilentClient : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => 0; public override void SetLength(long v) { }
        public override void Write(byte[] b, int o, int c) { }
    }

    [Fact]
    public async Task Drain_EndsAtTheLimit_WhenTheClientNeverReads()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await PipeServer.DrainAsync(new SilentClient(), TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.InRange(sw.ElapsedMilliseconds, 150, 3000);
    }

    [Fact]
    public async Task Drain_EndsAtOnce_WhenTheClientCloses()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await PipeServer.DrainAsync(new MemoryStream(), TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public void RuleScope_NeverActsAboveTheSaversIntegrity()
    {
        var level = new Dictionary<int, int?> { [1] = Medium, [2] = High, [3] = null };
        var scope = new RuleScope(_ => Me, () => Me, pid => level[pid]);
        var medium = new RulesConfig { ActsForSid = Me, ActsForIntegrity = Medium };
        Assert.True(scope.Allows(medium, 1));
        Assert.False(scope.Allows(medium, 2)); // the same user's elevated program
        Assert.False(scope.Allows(medium, 3)); // unknown: refused
        Assert.False(scope.Allows(new RulesConfig { ActsForSid = Me }, 2)); // older file: medium
        Assert.True(scope.Allows(new RulesConfig { ActsForSid = Me, ActsForIntegrity = High }, 2));
        Assert.True(scope.Allows(new RulesConfig { ActsForAnyone = true }, 2));
    }

    [Fact]
    public void RulesSet_RecordsTheSaversIntegrity_NotTheClients()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var rules = new RulesStore(Path.Combine(dir, "rules.json"));
        var server = new PipeServer(new LiveState(), new Db(Path.Combine(dir, "t.db")), new ConfigurationBuilder().Build(),
            NullLogger<PipeServer>.Instance, rules);
        server.Handle("""{"op":"rules_set","rules":{"actsForIntegrity":16384}}""", new CallerInfo(true, Me, true, false));
        Assert.Equal(Medium, rules.Get().ActsForIntegrity);
        server.Handle("""{"op":"rules_set","rules":{}}""", new CallerInfo(true, Me, false, true));
        Assert.Null(rules.Get().ActsForIntegrity);
    }

    [Fact]
    public void StartupChanges_IsPrivate()
    {
        Assert.Contains("startup_changes", PipeAuthorization.PrivateReadOps);
        Assert.False(PipeAuthorization.Decide("startup_changes", new CallerInfo(true, "S-1-5-21-9", false, false)).Ok);
        Assert.True(PipeAuthorization.Decide("startup_changes", new CallerInfo(true, Me, true, false)).Ok);
    }

    [Theory]
    [InlineData(@"\Device\HarddiskVolume3\Users\bob\secret.txt")]
    [InlineData(@"\\?\Volume{0b7c2a1e-0000-0000-0000-100000000000}\Users\bob\x")]
    [InlineData(@"\\server\share\x")]
    public void PathPrivacy_HidesPathsItCannotPlace(string path) =>
        Assert.False(new PathPrivacy(@"C:\Users", @"C:\Users\me").Shows(path));

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "'=HYPERLINK(\"\"http://x\"\")")]
    [InlineData("+1", "'+1")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("chrome.exe", "chrome.exe")]
    public void Csv_TextThatLooksLikeAFormula_IsKeptAsText(string cell, string expected)
    {
        var field = Csv.Row([cell]);
        Assert.Equal(expected.Contains('"') ? "\"" + expected + "\"" : expected, field);
    }

    [Fact]
    public void Csv_NegativeNumbers_StayNumbers() => Assert.Equal("-5,2.5", Csv.Row([-5, 2.5]));

    [Fact]
    public void Undo_RefusesAMachineChangeForAnItemNotOnTheList()
    {
        using var t = new TempDb();
        var svc = new FakeServices();
        svc.Types["WinDefend"] = "Manual";
        var service = new StartupService(t.Db, new FakeStartupSource(),
            new StartupManager(new FakeStartupRegistry(), svc, new FakeTasks(), false), false, @"C:\Windows", () => true);
        // A row that did not come from startup_set (for example from an imported data.db).
        long id = t.Db.InsertStartupChange(new StartupChangeDto(0, DateTime.UtcNow,
            StartupId.Make("service", "machine", "service", "WinDefend"), "WinDefend", "service", "Automatic", "Manual", null, null));
        var r = service.Set(new PipeRequest("startup_set", ChangeId: id));
        Assert.False(r.Ok);
        Assert.Equal("Manual", svc.Types["WinDefend"]);
    }
}
