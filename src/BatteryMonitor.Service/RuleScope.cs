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

    public RuleScope(Func<int, string?> ownerOf, Func<string?> consoleSid)
    {
        _ownerOf = ownerOf;
        _consoleSid = consoleSid;
    }

    public static RuleScope System() => new(CallerGather.OwnerSid, CallerGather.ConsoleUserSid);

    /// <summary>True when the rules in <paramref name="cfg"/> may act on <paramref name="pid"/>.</summary>
    public bool Allows(RulesConfig cfg, int pid)
    {
        if (cfg.ActsForAnyone) return true;
        var sid = cfg.ActsForSid ?? _consoleSid();
        if (string.IsNullOrEmpty(sid)) return false;
        var owner = _ownerOf(pid);
        return owner is not null && string.Equals(owner, sid, StringComparison.OrdinalIgnoreCase);
    }
}
