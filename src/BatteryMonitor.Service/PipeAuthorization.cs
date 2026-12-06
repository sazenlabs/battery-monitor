namespace BatteryMonitor.Service;

/// <summary>What the pipe server learned about the client on the other end.</summary>
/// <param name="IsLocal">False for a network client (never allowed anything).</param>
/// <param name="Sid">The client's user SID, or null when it could not be determined.</param>
/// <param name="IsConsoleUser">Same SID and same session as the user signed in at the active console.</param>
/// <param name="IsElevatedAdmin">The client token has the Administrators group enabled (an elevated admin).</param>
public sealed record CallerInfo(bool IsLocal, string? Sid, bool IsConsoleUser, bool IsElevatedAdmin)
{
    /// <summary>In-process caller (unit tests, internal use): fully trusted.</summary>
    public static CallerInfo Internal { get; } = new(true, "internal", true, true);
}

/// <summary>Who may do what over the pipe. Pure logic; the Win32 gathering is in <see cref="CallerGather"/>.</summary>
public static class PipeAuthorization
{
    public const string OwnProcessesOnly =
        "Only processes you own can be stopped here. Run Battery Monitor as administrator for system processes.";

    public static readonly IReadOnlySet<string> ReadOnlyOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "status", "top", "alerts", "battery_series", "statement", "processes_now", "sleep_sessions", "rules_get",
        "health", "charging", "screen_split", "startup_list", "startup_changes", "reports_list", "report_get",
        "export_battery", "export_apps", "sensors", "sensor_series", "storage", "storage_series",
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

    public static IEnumerable<string> AllOps => ReadOnlyOps.Concat(MutatingOps);

    public static bool IsKnown(string? op) => op is not null && (ReadOnlyOps.Contains(op) || MutatingOps.Contains(op));

    /// <param name="targetOwnerSid">For kill/suspend/resume: owner SID of the target process, null if unknown.</param>
    public static (bool Ok, string? Error) Decide(string? op, CallerInfo caller, string? targetOwnerSid = null)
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
        }
        return (true, null);
    }
}
