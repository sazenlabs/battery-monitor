using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BatteryMonitor.Shared;

/// <summary>
/// Samples every process on the machine. Keeps the previous CPU totals so each call can
/// report CPU percent and CPU time since the last call. The first call reports 0 CPU.
/// Fields that need access the caller does not have are left at 0 / null.
/// </summary>
public sealed class ProcessSampler
{
    private const uint TH32CS_SNAPPROCESS = 0x2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x4;
    private const int SC_ENUM_PROCESS_INFO = 0;
    private const uint SERVICE_WIN32 = 0x30;
    private const uint SERVICE_ACTIVE = 0x1;
    private const int ERROR_MORE_DATA = 234;
    private const uint TOKEN_QUERY = 0x8;
    private const int TOKEN_ELEVATION_CLASS = 20;

    // (pid, creation time ticks) -> total CPU ms at last sample.
    private Dictionary<(int Pid, long Created), long> _prevCpuMs = new();
    private Dictionary<(int Pid, long Created), (ulong R, ulong W)> _prevIo = new();
    private DateTime? _lastUtc;

    public IReadOnlyList<ProcessSample> Sample(DateTime utc)
    {
        var services = ServiceMap();
        var snapshot = Snapshot();
        double wallMs = _lastUtc is { } last ? (utc - last).TotalMilliseconds : 0;
        var nextPrev = new Dictionary<(int Pid, long Created), long>(snapshot.Count);
        var nextIo = new Dictionary<(int Pid, long Created), (ulong R, ulong W)>(snapshot.Count);
        var cores = Environment.ProcessorCount;
        uint consoleSession = WTSGetActiveConsoleSessionId();
        var result = new List<ProcessSample>(snapshot.Count);

        foreach (var (pid, ppid, name) in snapshot)
        {
            try
            {
                string? path = null;
                double cpuPercent = 0;
                long cpuDelta = 0;
                long workingSet = 0;
                long created = 0;
                long readDelta = 0, writeDelta = 0;
                bool elevated = pid <= 4; // Idle and System

                var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
                if (h != IntPtr.Zero)
                {
                    try
                    {
                        long cpuMs = -1;
                        if (GetProcessTimes(h, out var ct, out _, out var kt, out var ut))
                        {
                            created = FileTimeTicks(ct);
                            cpuMs = (FileTimeTicks(kt) + FileTimeTicks(ut)) / 10_000;
                        }

                        path = QueryPath(h);
                        elevated |= IsElevated(h, pid, consoleSession);
                        workingSet = QueryWorkingSet(h, pid);

                        // Bytes read and written by the process (files and devices) since the last sample.
                        if (created != 0 && GetProcessIoCounters(h, out var io))
                        {
                            var ioKey = (pid, created);
                            nextIo[ioKey] = (io.ReadTransferCount, io.WriteTransferCount);
                            if (_prevIo.TryGetValue(ioKey, out var pio))
                            {
                                readDelta = io.ReadTransferCount >= pio.R ? (long)(io.ReadTransferCount - pio.R) : 0;
                                writeDelta = io.WriteTransferCount >= pio.W ? (long)(io.WriteTransferCount - pio.W) : 0;
                            }
                        }

                        if (cpuMs >= 0)
                        {
                            var key = (pid, created);
                            nextPrev[key] = cpuMs;
                            if (_prevCpuMs.TryGetValue(key, out var prev))
                            {
                                cpuDelta = Math.Max(0, cpuMs - prev);
                                cpuPercent = ComputeCpuPercent(cpuDelta, wallMs, cores);
                            }
                        }
                    }
                    finally
                    {
                        CloseHandle(h);
                    }
                }
                else
                {
                    elevated = true; // Access denied even for limited query rights.
                }

                services.TryGetValue(pid, out var svc);
                result.Add(new ProcessSample(utc, pid, ppid, name, path, cpuPercent, cpuDelta,
                    workingSet, svc, 0, elevated, 0, readDelta, writeDelta));
            }
            catch
            {
                // Skip a process that fails in an unexpected way; never fail the whole sample.
            }
        }

        _prevCpuMs = nextPrev;
        _prevIo = nextIo;
        _lastUtc = utc;
        return result;
    }

    /// <summary>
    /// Elevated heuristic: the process is not in the interactive (console) session, or its token
    /// reports it is elevated. Opening the process at all can fail with access denied, which the
    /// caller also treats as elevated. A non-admin caller cannot read admin tokens, so there the
    /// denied-open rule is what catches elevated processes.
    /// </summary>
    private static bool IsElevated(IntPtr process, int pid, uint consoleSession)
    {
        if (ProcessIdToSessionId((uint)pid, out var sid) && sid != consoleSession) return true;
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return false;
        try
        {
            return GetTokenInformation(token, TOKEN_ELEVATION_CLASS, out int elevated, sizeof(int), out _)
                && elevated != 0;
        }
        finally { CloseHandle(token); }
    }

    /// <summary>CPU percent for one process over one interval. Uses the number of logical cores.</summary>
    internal static double ComputeCpuPercent(long cpuMsDelta, double wallMsDelta, int cores)
    {
        if (cpuMsDelta <= 0 || wallMsDelta <= 0 || cores <= 0) return 0;
        return cpuMsDelta / (wallMsDelta * cores) * 100.0;
    }

    private static List<(int Pid, int Ppid, string Name)> Snapshot()
    {
        var list = new List<(int, int, string)>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == new IntPtr(-1)) return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return list;
            do
            {
                list.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
            } while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
    }

    private static string? QueryPath(IntPtr h)
    {
        var sb = new StringBuilder(1024);
        uint size = (uint)sb.Capacity;
        return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
    }

    private static long QueryWorkingSet(IntPtr h, int pid)
    {
        var pmc = new PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>() };
        if (GetProcessMemoryInfo(h, ref pmc, pmc.cb))
            return (long)pmc.WorkingSetSize;

        // Fallback through the managed API; access may still be denied.
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.WorkingSet64;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Maps PID to comma-separated names of active Win32 services. Needs no admin rights.</summary>
    private static Dictionary<int, string> ServiceMap()
    {
        var byPid = new Dictionary<int, List<string>>();
        var scm = OpenSCManager(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return new Dictionary<int, string>();
        try
        {
            int bufSize = 64 * 1024;
            IntPtr buf = Marshal.AllocHGlobal(bufSize);
            try
            {
                uint resume = 0;
                int entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                while (true)
                {
                    bool ok = EnumServicesStatusEx(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                        buf, (uint)bufSize, out uint needed, out uint returned, ref resume, null);
                    int err = Marshal.GetLastWin32Error();
                    if (!ok && err != ERROR_MORE_DATA) break;

                    for (int i = 0; i < returned; i++)
                    {
                        var s = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(buf + i * entrySize);
                        int pid = (int)s.ServiceStatusProcess.dwProcessId;
                        if (pid <= 0) continue;
                        var name = Marshal.PtrToStringUni(s.lpServiceName);
                        if (string.IsNullOrEmpty(name)) continue;
                        if (!byPid.TryGetValue(pid, out var list)) byPid[pid] = list = new List<string>();
                        list.Add(name);
                    }

                    if (ok) break;
                    if (returned == 0 && needed > bufSize)
                    {
                        // A single entry did not fit: grow the buffer and retry.
                        Marshal.FreeHGlobal(buf);
                        bufSize = (int)needed;
                        buf = Marshal.AllocHGlobal(bufSize);
                    }
                    else if (returned == 0)
                    {
                        break; // No progress possible; avoid spinning.
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        var result = new Dictionary<int, string>(byPid.Count);
        foreach (var kv in byPid) result[kv.Key] = string.Join(",", kv.Value);
        return result;
    }

    private static long FileTimeTicks(FILETIME ft) => (long)(((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime);

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS
    {
        public uint cb;
        public uint PageFaultCount;
        public IntPtr PeakWorkingSetSize;
        public IntPtr WorkingSetSize;
        public IntPtr QuotaPeakPagedPoolUsage;
        public IntPtr QuotaPagedPoolUsage;
        public IntPtr QuotaPeakNonPagedPoolUsage;
        public IntPtr QuotaNonPagedPoolUsage;
        public IntPtr PagefileUsage;
        public IntPtr PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS counters);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out FILETIME lpCreationTime,
        out FILETIME lpExitTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags,
        StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr Process, ref PROCESS_MEMORY_COUNTERS ppsmemCounters, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusEx(IntPtr hSCManager, int InfoLevel, uint dwServiceType,
        uint dwServiceState, IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded,
        out uint lpServicesReturned, ref uint lpResumeHandle, string? pszGroupName);
}
