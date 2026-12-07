namespace BatteryMonitor.Service;

/// <summary>What the pipe server learned about the client on the other end.</summary>
/// <param name="IsLocal">False for a network client (never allowed anything).</param>
/// <param name="Sid">The client's user SID, or null when it could not be determined.</param>
/// <param name="IsConsoleUser">Same SID and same session as the user signed in at the active console.</param>
/// <param name="IsElevatedAdmin">The client token has the Administrators group enabled (an elevated admin).</param>
/// <param name="IntegrityRid">Mandatory integrity of the client token (0x2000 medium, 0x3000 high).</param>
public sealed record CallerInfo(bool IsLocal, string? Sid, bool IsConsoleUser, bool IsElevatedAdmin, int IntegrityRid = 0x2000)
{
    /// <summary>In-process caller (unit tests, internal use): fully trusted.</summary>
    public static CallerInfo Internal { get; } = new(true, "internal", true, true, 0x4000);
}

/// <summary>Who may do what over the pipe. Pure logic; the Win32 gathering is in <see cref="CallerGather"/>.</summary>
public static class PipeAuthorization
{
    public const string OwnProcessesOnly =
        "Only processes you own can be stopped here. Run Battery Monitor as administrator for system processes.";

    public const string HigherIntegrity =
        "That process runs as administrator. Run Battery Monitor as administrator to stop or suspend it.";

    public static readonly IReadOnlySet<string> ReadOnlyOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "status", "battery_series", "sleep_sessions", "rules_get",
        "health", "charging", "screen_split", "reports_list", "report_get",
        "export_battery", "sensors", "sensor_series", "storage", "storage_series",
    };

    /// <summary>
    /// Read-only, but they show every user's process names and paths (or cost a full machine scan), so only the
    /// signed-in user or an administrator.
    /// </summary>
    public static readonly IReadOnlySet<string> PrivateReadOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "top", "alerts", "statement", "processes_now", "export_apps", "startup_list",
        "startup_changes", // names of the signed-in user's own startup items
    };

    /// <summary>Process actions: mutating, and the target must be owned by the caller unless an elevated admin.</summary>
    public static readonly IReadOnlySet<string> ProcessOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "kill", "suspend", "resume",
    };

    public static readonly IReadOnlySet<string> MutatingOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "kill", "suspend", "resume", "rules_set", "startup_set", "startup_record", "screen_state",
        // Not changes, but they show file names from every user's folders, so only the signed-in user or an admin.
        "disk_live", "space_get", "space_scan", "storage_statement",
    };

    public static IEnumerable<string> AllOps => ReadOnlyOps.Concat(PrivateReadOps).Concat(MutatingOps);

    public static bool IsKnown(string? op) =>
        op is not null && (ReadOnlyOps.Contains(op) || PrivateReadOps.Contains(op) || MutatingOps.Contains(op));

    /// <param name="targetOwnerSid">For kill/suspend/resume: owner SID of the target process, null if unknown.</param>
    /// <param name="targetIntegrity">For kill/suspend/resume: integrity RID of the target, null if unknown.</param>
    public static (bool Ok, string? Error) Decide(string? op, CallerInfo caller, string? targetOwnerSid = null, int? targetIntegrity = null)
    {
        if (!IsKnown(op)) return (false, $"Unknown op {op}.");
        if (!caller.IsLocal) return (false, "Remote clients are not allowed.");
        if (ReadOnlyOps.Contains(op!)) return (true, null);

        if (!caller.IsConsoleUser && !caller.IsElevatedAdmin)
            return (false, "Only the signed-in user or an administrator can change things.");

        if (ProcessOps.Contains(op!) && !caller.IsElevatedAdmin)
        {
            bool owns = caller.Sid is not null && targetOwnerSid is not null &&
                        string.Equals(caller.Sid, targetOwnerSid, StringComparison.OrdinalIgnoreCase);
            if (!owns) return (false, OwnProcessesOnly);
            // The same user's elevated process: the service must not do for a medium-integrity caller what UAC stops it doing.
            if (targetIntegrity is null || targetIntegrity > caller.IntegrityRid) return (false, HigherIntegrity);
        }
        return (true, null);
    }
}
