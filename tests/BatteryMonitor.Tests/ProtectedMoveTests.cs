using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

/// <summary>claude and rclone left the built-in protected list for the user's own list (2026-12-04).</summary>
public sealed class ProtectedMoveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-prot-" + Guid.NewGuid().ToString("N"));
    private string RulesPath => Path.Combine(_dir, "rules.json");

    public ProtectedMoveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ProcessControl.SetExtraProtected(null);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Claude_and_rclone_are_not_built_in()
    {
        Assert.DoesNotContain("claude", ProcessControl.BuiltInProtected, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("rclone", ProcessControl.BuiltInProtected, StringComparer.OrdinalIgnoreCase);
        Assert.Null(ProcessControl.NameProtectedReason("claude.exe", extra: []));
        Assert.NotNull(ProcessControl.NameProtectedReason("dwm.exe", extra: []));
    }

    [Fact]
    public void An_old_rules_file_gets_them_in_the_users_list_once()
    {
        File.WriteAllText(RulesPath, """{ "drainAlertPctPerHour": 20, "extraProtected": ["Code.exe"] }""");
        var cfg = new RulesStore(RulesPath).Get();
        Assert.Equal(["claude.exe", "rclone.exe", "Code.exe"], cfg.ExtraProtected);
        Assert.Equal(1, cfg.ProtectedVersion);
        Assert.Equal(20, cfg.DrainAlertPctPerHour);
        Assert.Contains("\"protectedVersion\": 1", File.ReadAllText(RulesPath));
        Assert.NotNull(ProcessControl.NameProtectedReason("claude.exe"));
    }

    [Fact]
    public void Removing_one_sticks_after_a_reload()
    {
        var store = new RulesStore(RulesPath); // no file: defaults
        var cfg = store.Get();
        Assert.Equal(["claude.exe", "rclone.exe"], cfg.ExtraProtected);
        cfg.ExtraProtected.Remove("claude.exe");
        Assert.True(store.Set(cfg).Ok);
        Assert.Null(ProcessControl.NameProtectedReason("claude.exe"));

        var again = new RulesStore(RulesPath).Get();
        Assert.Equal(["rclone.exe"], again.ExtraProtected);
    }

    [Fact]
    public void A_client_that_omits_the_version_does_not_bring_them_back()
    {
        var store = new RulesStore(RulesPath);
        var cfg = store.Get();
        cfg.ExtraProtected.Clear();
        cfg.ProtectedVersion = 0;
        Assert.True(store.Set(cfg).Ok);
        Assert.Empty(new RulesStore(RulesPath).Get().ExtraProtected);
    }
}
