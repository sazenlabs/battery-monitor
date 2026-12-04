using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BatteryMonitor.Shared;

/// <summary>Kill, suspend and resume a process by PID. Never throws; refuses protected processes.</summary>
public static class ProcessControl
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "svchost", "dwm", "explorer", "fontdrvhost", "MsMpEng"
    };

    private static volatile HashSet<string> _extraProtected = new(StringComparer.OrdinalIgnoreCase);

    private const uint ProcessSuspendResume = 0x0800;

    /// <summary>
    /// The built-in protected names (no ".exe"), sorted: Windows itself. These can never be removed. Apps the user wants
    /// kept safe (claude, rclone by default) are in rules.json's ExtraProtected, which the user can change.
    /// </summary>
    public static IReadOnlyList<string> BuiltInProtected { get; } =
        ProtectedNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Replaces the user's extra protected names (from rules.json). Additive only.</summary>
    public static void SetExtraProtected(IEnumerable<string>? names) =>
        _extraProtected = new HashSet<string>((names ?? []).Select(NormalizeName).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Trims the name and drops a trailing ".exe", so "Explorer.exe" and "explorer" compare equal.</summary>
    public static string NormalizeName(string? name)
    {
        var n = (name ?? "").Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    /// <summary>Refusal reason for a process name alone (built-in list, Battery Monitor itself, extras), or null.</summary>
    public static string? NameProtectedReason(string? name, IEnumerable<string>? extra = null)
    {
        var n = NormalizeName(name);
        if (n.Length == 0) return null;
        if (ProtectedNames.Contains(n)) return $"{n} is a protected process and will not be touched.";
        if (n.StartsWith("BatteryMonitor", StringComparison.OrdinalIgnoreCase))
            return $"{n} is part of Battery Monitor and is protected.";
        bool isExtra = extra is null
            ? _extraProtected.Contains(n)
            : extra.Any(e => string.Equals(NormalizeName(e), n, StringComparison.OrdinalIgnoreCase));
        return isExtra ? $"{n} is on your protected list and will not be touched." : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr handle);

    /// <summary>Returns a refusal reason, or null when the process may be touched.</summary>
    public static string? ProtectedReason(int pid, string? name)
    {
        if (pid <= 4) return $"PID {pid} is a system process and is protected.";
        if (pid == Environment.ProcessId) return "That is Battery Monitor itself and is protected.";
        return string.IsNullOrEmpty(name) ? null : NameProtectedReason(name);
    }

    /// <summary>Process name for a PID (no ".exe"), or null when it is gone.</summary>
    public static string? NameOf(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return null; }
    }

    public static ActionResultDto Kill(int pid) => Run(pid, "stopped", p =>
    {
        p.Kill(entireProcessTree: false);
        p.WaitForExit(2000);
    });

    public static ActionResultDto Suspend(int pid) => Run(pid, "suspended", p => Nt(p.Id, NtSuspendProcess));

    public static ActionResultDto Resume(int pid) => Run(pid, "resumed", p => Nt(p.Id, NtResumeProcess));

    private static void Nt(int pid, Func<IntPtr, int> op)
    {
        var h = OpenProcess(ProcessSuspendResume, false, pid);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int status = op(h);
            if (status < 0) throw new InvalidOperationException($"NTSTATUS 0x{status:X8}");
        }
        finally { CloseHandle(h); }
    }

    private static ActionResultDto Run(int pid, string verb, Action<Process> action)
    {
        try
        {
            if (ProtectedReason(pid, null) is { } early && pid <= 4)
                return new ActionResultDto(false, early);

            Process p;
            string name;
            try
            {
                p = Process.GetProcessById(pid);
                name = p.ProcessName;
            }
            catch (ArgumentException)
            {
                return new ActionResultDto(false, $"No process with PID {pid}.");
            }

            using (p)
            {
                if (ProtectedReason(pid, name) is { } reason) return new ActionResultDto(false, reason);
                action(p);
                return new ActionResultDto(true, $"{name} (PID {pid}) {verb}.");
            }
        }
        catch (Win32Exception ex)
        {
            return new ActionResultDto(false, $"Windows refused: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new ActionResultDto(false, $"Could not complete the action: {ex.Message}");
        }
    }
}

/// <summary>The process actions the rules need, as an interface so tests can fake them.</summary>
public interface IProcessControl
{
    string? ProtectedReason(int pid, string? name);
    ActionResultDto Kill(int pid);
    ActionResultDto Suspend(int pid);
    ActionResultDto Resume(int pid);
    /// <summary>Current process name for a PID, or null when it no longer exists.</summary>
    string? NameOf(int pid);
}

/// <summary>The real thing: forwards to <see cref="ProcessControl"/>.</summary>
public sealed class SystemProcessControl : IProcessControl
{
    public string? ProtectedReason(int pid, string? name) => ProcessControl.ProtectedReason(pid, name);
    public ActionResultDto Kill(int pid) => ProcessControl.Kill(pid);
    public ActionResultDto Suspend(int pid) => ProcessControl.Suspend(pid);
    public ActionResultDto Resume(int pid) => ProcessControl.Resume(pid);
    public string? NameOf(int pid) => ProcessControl.NameOf(pid);
}
