using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BatteryMonitor.Tray;

/// <summary>One live reading of the whole machine, like Task Manager's Performance tab. Null fields were not readable.</summary>
public sealed record SystemNowDto(
    double? CpuPercent, double? CpuGhz, double? CpuBaseGhz, int Cores, int Threads,
    long? MemUsedBytes, long? MemTotalBytes, long? CommitUsedBytes, long? CommitLimitBytes,
    double? GpuPercent,
    double? DiskReadBps, double? DiskWriteBps, double? DiskActivePercent,
    double? NetDownBps, double? NetUpBps,
    double? TempC, string? TempNote,
    long UptimeSeconds);

/// <summary>
/// Reads CPU, memory, GPU, disk, network and temperature from Windows performance counters and the memory API.
/// Counters give a rate from two readings, so the first call returns nulls for them; the dashboard polls every 2 s.
/// Used from one thread at a time (the UI thread), so no locking.
/// </summary>
public sealed class SystemStats : IDisposable
{
    private PerformanceCounter? _cpuUtil, _cpuPerf, _diskRead, _diskWrite, _diskIdle;
    private readonly PerformanceCounterCategory? _gpu, _thermal;
    private Dictionary<string, CounterSample>? _gpuPrev;
    private long _netRx = -1, _netTx = -1;
    private long _netAt;
    private readonly double? _baseGhz;
    private bool _init;

    public SystemStats()
    {
        try { _gpu = PerformanceCounterCategory.Exists("GPU Engine") ? new PerformanceCounterCategory("GPU Engine") : null; } catch { }
        try { _thermal = PerformanceCounterCategory.Exists("Thermal Zone Information") ? new PerformanceCounterCategory("Thermal Zone Information") : null; } catch { }
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (k?.GetValue("~MHz") is int mhz && mhz > 0) _baseGhz = mhz / 1000.0;
        }
        catch { }
    }

    private static PerformanceCounter? Make(string cat, string counter, string inst)
    {
        try { var c = new PerformanceCounter(cat, counter, inst, readOnly: true); c.NextValue(); return c; }
        catch { return null; }
    }

    private static double? Next(PerformanceCounter? c)
    {
        try { return c is null ? null : c.NextValue(); } catch { return null; }
    }

    public SystemNowDto Read()
    {
        bool first = !_init;
        if (!_init)
        {
            _init = true;
            // "% Processor Utility" is what Task Manager shows as CPU; "% Processor Performance" is the clock vs base.
            _cpuUtil = Make("Processor Information", "% Processor Utility", "_Total");
            _cpuPerf = Make("Processor Information", "% Processor Performance", "_Total");
            _diskRead = Make("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
            _diskWrite = Make("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
            _diskIdle = Make("PhysicalDisk", "% Idle Time", "_Total");
        }

        double? cpu = Next(_cpuUtil), perf = Next(_cpuPerf), dr = Next(_diskRead), dw = Next(_diskWrite), idle = Next(_diskIdle);
        if (first) { cpu = perf = dr = dw = idle = null; }

        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        bool memOk = GlobalMemoryStatusEx(ref mem);
        long? commitUsed = null, commitLimit = null;
        var pi = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (GetPerformanceInfo(ref pi, pi.Size))
        {
            long page = (long)pi.PageSize;
            commitUsed = (long)pi.CommitTotal * page;
            commitLimit = (long)pi.CommitLimit * page;
        }

        var (down, up) = ReadNet();
        var (tempC, tempNote) = ReadTemp();

        return new SystemNowDto(
            cpu is double c ? Math.Clamp(c, 0, 100) : null,
            perf is double p && _baseGhz is double b ? b * p / 100 : null, _baseGhz,
            CoreCount(), Environment.ProcessorCount,
            memOk ? (long)(mem.TotalPhys - mem.AvailPhys) : null, memOk ? (long)mem.TotalPhys : null,
            commitUsed, commitLimit,
            ReadGpu(),
            dr, dw, idle is double i ? Math.Clamp(100 - i, 0, 100) : null,
            down, up,
            tempC, tempNote,
            Environment.TickCount64 / 1000);
    }

    /// <summary>GPU use as Task Manager shows it: per engine type, the sum over that type's engines; the busiest type wins.</summary>
    private double? ReadGpu()
    {
        if (_gpu is null) return null;
        try
        {
            var data = _gpu.ReadCategory()["Utilization Percentage"];
            if (data is null) return null;
            var now = new Dictionary<string, CounterSample>(data.Count);
            foreach (InstanceData d in data.Values) now[d.InstanceName] = d.Sample;
            var prev = _gpuPrev;
            _gpuPrev = now;
            if (prev is null) return null;
            var byType = new Dictionary<string, double>();
            foreach (var (name, s) in now)
            {
                if (!prev.TryGetValue(name, out var ps)) continue;
                int at = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                var type = at >= 0 ? name[(at + 8)..] : "other";
                byType[type] = byType.GetValueOrDefault(type) + CounterSample.Calculate(ps, s);
            }
            return byType.Count == 0 ? 0 : Math.Clamp(byType.Values.Max(), 0, 100);
        }
        catch { return null; }
    }

    /// <summary>Bytes per second over all up, non-loopback adapters.</summary>
    private (double?, double?) ReadNet()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var st = n.GetIPStatistics();
                rx += st.BytesReceived; tx += st.BytesSent;
            }
            long t = Stopwatch.GetTimestamp();
            double? down = null, up = null;
            if (_netRx >= 0)
            {
                double sec = (t - _netAt) / (double)Stopwatch.Frequency;
                if (sec > 0.2) { down = Math.Max(0, (rx - _netRx) / sec); up = Math.Max(0, (tx - _netTx) / sec); }
            }
            _netRx = rx; _netTx = tx; _netAt = t;
            return (down, up);
        }
        catch { return (null, null); }
    }

    /// <summary>
    /// ACPI thermal zones, when the firmware publishes any (many laptops don't; CPU core sensors need a vendor driver).
    /// The hottest zone, in °C.
    /// </summary>
    private (double?, string?) ReadTemp()
    {
        const string none = "This laptop's firmware reports no temperature sensor to Windows.";
        if (_thermal is null) return (null, none);
        try
        {
            var names = _thermal.GetInstanceNames();
            if (names.Length == 0) return (null, none);
            double best = double.MinValue;
            foreach (var n in names)
            {
                using var c = new PerformanceCounter("Thermal Zone Information", "Temperature", n, readOnly: true);
                best = Math.Max(best, c.NextValue()); // Kelvin
            }
            return best > 200 ? (best - 273.15, "Hottest ACPI thermal zone (the firmware's own sensor, not a CPU core).") : (null, none);
        }
        catch { return (null, none); }
    }

    private static int CoreCount()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(0 /* RelationProcessorCore */, IntPtr.Zero, ref len);
            if (len == 0) return Environment.ProcessorCount;
            var buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, buf, ref len)) return Environment.ProcessorCount;
                int count = 0, off = 0;
                while (off < len) { count++; off += Marshal.ReadInt32(buf, off + 4); }
                return count;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return Environment.ProcessorCount; }
    }

    public void Dispose()
    {
        foreach (var c in new[] { _cpuUtil, _cpuPerf, _diskRead, _diskWrite, _diskIdle }) c?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation pi, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relation, IntPtr buffer, ref uint length);

    /// <summary>Opens Task Manager or Resource Monitor. Both elevate themselves (Windows may ask).</summary>
    public static (bool Ok, string Message) OpenTool(string? which)
    {
        string exe = which switch { "taskmgr" => "taskmgr.exe", "resmon" => "resmon.exe", "perfmon" => "perfmon.exe", _ => "" };
        if (exe.Length == 0) return (false, "Unknown tool.");
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe)) { UseShellExecute = true })?.Dispose();
            return (true, "Opened.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return (false, "Cancelled."); }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
