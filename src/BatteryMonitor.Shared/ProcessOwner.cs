using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace BatteryMonitor.Shared;

/// <summary>Who owns a process, and whether the other end of a client pipe is the real Battery Monitor service.</summary>
public static class ProcessOwner
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);

    private const uint QueryLimited = 0x1000;
    private const uint TokenQuery = 0x0008;
    public const string LocalSystemSid = "S-1-5-18";

    /// <summary>Owner SID of a process, or null when it cannot be read.</summary>
    public static string? OwnerSid(int pid)
    {
        IntPtr proc = OpenProcess(QueryLimited, false, pid);
        if (proc == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(proc, TokenQuery, out var token)) return null;
            try
            {
                GetTokenInformation(token, 1 /* TokenUser */, IntPtr.Zero, 0, out int len);
                if (len <= 0) return null;
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(token, 1, buf, len, out _)) return null;
                    return new SecurityIdentifier(Marshal.ReadIntPtr(buf)).Value;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(token); }
        }
        catch { return null; }
        finally { CloseHandle(proc); }
    }

    /// <summary>Mandatory integrity RID of a token (0x2000 medium, 0x3000 high, 0x4000 system), or null.</summary>
    public static int? IntegrityRid(IntPtr token)
    {
        GetTokenInformation(token, 25 /* TokenIntegrityLevel */, IntPtr.Zero, 0, out int len);
        if (len <= 0) return null;
        var buf = Marshal.AllocHGlobal(len);
        try
        {
            if (!GetTokenInformation(token, 25, buf, len, out _)) return null;
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buf));
            var parts = sid.Value.Split('-');
            return int.TryParse(parts[^1], out var rid) ? rid : null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Integrity RID of a process, or null when it cannot be read.</summary>
    public static int? IntegrityOf(int pid)
    {
        IntPtr proc = OpenProcess(QueryLimited, false, pid);
        if (proc == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(proc, TokenQuery, out var token)) return null;
            try { return IntegrityRid(token); }
            finally { CloseHandle(token); }
        }
        catch { return null; }
        finally { CloseHandle(proc); }
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, byte[] buffer, int size, out int needed);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr h);

    /// <summary>Name the installer registers the service under.</summary>
    public const string ServiceName = "BatteryMonitor";

    /// <summary>PID of the running Battery Monitor service from the service manager, or null when it is not running.</summary>
    public static int? ServicePid(string serviceName = ServiceName)
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (scm == IntPtr.Zero) return null;
        try
        {
            IntPtr svc = OpenService(scm, serviceName, 0x0004 /* SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero) return null;
            try
            {
                var buf = new byte[36]; // SERVICE_STATUS_PROCESS
                if (!QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, buf, buf.Length, out _)) return null;
                int pid = BitConverter.ToInt32(buf, 28);
                return pid > 0 ? pid : null;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>
    /// True when the server end of <paramref name="pipe"/> is the process the service manager runs as the Battery Monitor
    /// service (only an administrator can register or change a service), or runs as the same user as this process (a dev
    /// console run, which that user could start anyway). Anything else may be a process that took the pipe name before
    /// the service started, and is not trusted. (A standard user cannot read a LocalSystem process's token, so the
    /// service is recognised by its PID, not its owner.)
    /// </summary>
    public static bool IsTrustedServer(NamedPipeClientStream pipe)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return false;
            if (ServicePid() is int svc && svc == (int)pid) return true;
            var owner = OwnerSid((int)pid);
            if (owner is null) return false;
            using var me = WindowsIdentity.GetCurrent();
            return string.Equals(owner, me.User?.Value, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
