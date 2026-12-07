using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// Whose processes the saved rules may stop or suspend. The service runs as LocalSystem, so without this a rule saved by
/// a non-elevated user would act on other users' and system processes, which the manual kill/suspend refuse.
/// Rules saved by an elevated administrator act on any process (the protected list still applies). Rules saved by
/// anyone else act only on processes owned by that user. A rules.json from before this check (no owner recorded) acts
/// only on processes of the user signed in at the console.
/// </summary>
public sealed class RuleScope
{
    private readonly Func<int, string?> _ownerOf;
    private readonly Func<string?> _consoleSid;
    private readonly Func<int, int?> _integrityOf;

    /// <summary>Medium integrity: what a normal (non-elevated) program runs at.</summary>
    public const int MediumIntegrity = 0x2000;

    public RuleScope(Func<int, string?> ownerOf, Func<string?> consoleSid, Func<int, int?>? integrityOf = null)
    {
        _ownerOf = ownerOf;
        _consoleSid = consoleSid;
        _integrityOf = integrityOf ?? (_ => MediumIntegrity);
    }

    public static RuleScope System() => new(CallerGather.OwnerSid, CallerGather.ConsoleUserSid, ProcessOwner.IntegrityOf);

    /// <summary>True when the rules in <paramref name="cfg"/> may act on <paramref name="pid"/>.</summary>
    public bool Allows(RulesConfig cfg, int pid)
    {
        if (cfg.ActsForAnyone) return true;
        var sid = cfg.ActsForSid ?? _consoleSid();
        if (string.IsNullOrEmpty(sid)) return false;
        var owner = _ownerOf(pid);
        if (owner is null || !string.Equals(owner, sid, StringComparison.OrdinalIgnoreCase)) return false;
        // Same rule as the manual kill: never act for a non-elevated saver on a process running above its level
        // (the same user's elevated programs). Unknown integrity is refused.
        var level = _integrityOf(pid);
        return level is not null && level <= (cfg.ActsForIntegrity ?? MediumIntegrity);
    }
}
