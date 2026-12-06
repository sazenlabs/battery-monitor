using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace BatteryMonitor.Service;

/// <summary>Thin Win32 layer: finds out who is on the other end of the pipe and who owns a process.</summary>
internal static class CallerGather
{
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint session, out IntPtr token);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private const uint NoSession = 0xFFFFFFFF;

    /// <summary>Never throws. On any failure the caller gets the least privilege (no SID, not console, not admin).</summary>
    public static CallerInfo Of(NamedPipeServerStream pipe)
    {
        try
        {
            string? sid = null; bool admin = false, remote = false; int integrity = 0x1000;
            pipe.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent();
                sid = id.User?.Value;
                var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
                remote = id.Groups?.Contains(network) == true;
                admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                integrity = BatteryMonitor.Shared.ProcessOwner.IntegrityRid(id.Token) ?? 0x1000; // unknown: treat as low
            });
            if (remote || sid is null) return new CallerInfo(!remote, sid, false, false, integrity);

            uint console = WTSGetActiveConsoleSessionId();
            bool consoleUser = false;
            if (console != NoSession && GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var clientPid)
                && ProcessIdToSessionId(clientPid, out var clientSession) && clientSession == console)
            {
                var consoleSid = ConsoleUserSid(console);
                consoleUser = consoleSid is not null && string.Equals(consoleSid, sid, StringComparison.OrdinalIgnoreCase);
            }
            return new CallerInfo(true, sid, consoleUser, admin, integrity);
        }
        catch { return new CallerInfo(true, null, false, false); }
    }

    /// <summary>SID of the user signed in at the active console, or null.</summary>
    public static string? ConsoleUserSid()
    {
        uint console = WTSGetActiveConsoleSessionId();
        return console == NoSession ? null : ConsoleUserSid(console);
    }

    /// <summary>SID of the user signed in at the console, or null.</summary>
    private static string? ConsoleUserSid(uint console)
    {
        if (WTSQueryUserToken(console, out var token))
        {
            try { using var id = new WindowsIdentity(token); return id.User?.Value; }
            finally { CloseHandle(token); }
        }
        // Console (dev) run as the user: no SeTcb privilege, but the process itself is the console user's.
        if (!WindowsServiceHelpers.IsWindowsService() && ProcessIdToSessionId((uint)Environment.ProcessId, out var mine) && mine == console)
            return WindowsIdentity.GetCurrent().User?.Value;
        return null;
    }

    /// <summary>Owner SID of a process, or null when it cannot be read.</summary>
    public static string? OwnerSid(int pid) => BatteryMonitor.Shared.ProcessOwner.OwnerSid(pid);
}
