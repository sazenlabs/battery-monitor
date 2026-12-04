using System.Runtime.InteropServices;

namespace BatteryMonitor.Shared;

/// <summary>
/// Reads battery state. Percent and AC state come from GetSystemPowerStatus.
/// Capacity and rate come from the battery class device via SetupAPI and DeviceIoControl.
/// Never throws: any failure yields nulls (or -1 for Percent).
/// </summary>
public static class BatteryReader
{
    private const uint BatteryUnknownRate = 0x80000000;
    private const uint BatteryUnknownCapacity = 0xFFFFFFFF;

    private const uint DIGCF_PRESENT = 0x2;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_BATTERY_QUERY_TAG = 0x294040;
    private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x294044;
    private const uint IOCTL_BATTERY_QUERY_STATUS = 0x29404C;

    // GUID_DEVCLASS_BATTERY
    private const string BatteryClassGuidText = "72631e54-78a4-11d0-bcf7-00aa00b7a3e5";

    public static BatterySample Read()
    {
        var utc = DateTime.UtcNow;
        int percent = -1;
        bool onAc = false;
        try
        {
            if (GetSystemPowerStatus(out var sps))
            {
                onAc = sps.ACLineStatus == 1;
                if (sps.BatteryLifePercent != 255)
                    percent = Math.Clamp((int)sps.BatteryLifePercent, 0, 100);
            }
        }
        catch
        {
            // Leave percent at -1.
        }

        int? rate = null, remaining = null, full = null;
        try
        {
            // CallNtPowerInformation works on this Lenovo; the SetupAPI battery interface
            // enumerates no devices here, so it is only a fallback.
            var info = TryReadNtPower() ?? TryReadDevice();
            if (info is { } d)
            {
                rate = d.Rate;
                remaining = d.Remaining;
                full = d.Full;
            }
        }
        catch
        {
            rate = remaining = full = null;
        }

        return new BatterySample(utc, percent, onAc, rate, remaining, full);
    }

    private readonly record struct DeviceInfo(int? Rate, int? Remaining, int? Full);

    private static DeviceInfo? TryReadNtPower()
    {
        const int SystemBatteryState = 5;
        uint status = CallNtPowerInformation(SystemBatteryState, IntPtr.Zero, 0, out var s,
            (uint)Marshal.SizeOf<SYSTEM_BATTERY_STATE>());
        if (status != 0 || s.BatteryPresent == 0) return null;
        int? full = s.MaxCapacity is > 0 and < int.MaxValue ? (int)s.MaxCapacity : null;
        int? remaining = s.RemainingCapacity < int.MaxValue ? (int)s.RemainingCapacity : null;
        int? rate = (uint)s.Rate == BatteryUnknownRate ? null : s.Rate; // mW, negative = discharging
        return new DeviceInfo(rate, remaining, full);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_BATTERY_STATE
    {
        public byte AcOnLine, BatteryPresent, Charging, Discharging, Spare1, Spare2, Spare3, Tag;
        public uint MaxCapacity, RemainingCapacity;
        public int Rate;
        public uint EstimatedTime, DefaultAlert1, DefaultAlert2;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength,
        out SYSTEM_BATTERY_STATE outputBuffer, uint outputBufferLength);

    private static DeviceInfo? TryReadDevice()
    {
        var classGuid = new Guid(BatteryClassGuidText);
        var set = SetupDiGetClassDevs(ref classGuid, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (uint index = 0; ; index++)
            {
                var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref classGuid, index, ref ifData))
                    break;

                var path = GetDevicePath(set, ref ifData);
                if (path is null) continue;

                var result = QueryBattery(path);
                if (result is { } r) return r;
            }
            return null;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static string? GetDevicePath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA ifData)
    {
        SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
        if (required == 0) return null;

        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W: 8 on 64-bit, 6 on 32-bit.
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(set, ref ifData, buffer, required, out _, IntPtr.Zero))
                return null;
            return Marshal.PtrToStringUni(buffer + 4);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static DeviceInfo? QueryBattery(string path)
    {
        var handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1)) return null;
        try
        {
            // 1. Tag (needed by the other IOCTLs).
            // IOCTL_BATTERY_QUERY_TAG requires a ULONG wait timeout as input (0 = return at once).
            uint tag = 0, waitMs = 0;
            if (!DeviceIoControl(handle, IOCTL_BATTERY_QUERY_TAG, ref waitMs, 4, out tag, 4, out _, IntPtr.Zero)
                || tag == 0)
                return null;

            // 2. Full charged capacity (BatteryInformation = level 0).
            int? full = null;
            var qi = new BATTERY_QUERY_INFORMATION { BatteryTag = tag, InformationLevel = 0, AtRate = 0 };
            var qiBuf = Marshal.AllocHGlobal(Marshal.SizeOf<BATTERY_QUERY_INFORMATION>());
            var infoBuf = Marshal.AllocHGlobal(64);
            try
            {
                Marshal.StructureToPtr(qi, qiBuf, false);
                if (DeviceIoControl(handle, IOCTL_BATTERY_QUERY_INFORMATION, qiBuf, 12, infoBuf, 64, out _, IntPtr.Zero))
                {
                    // BATTERY_INFORMATION: Capabilities(4) Technology(1) Reserved(3) Chemistry(4) DesignedCapacity(4) FullChargedCapacity(4)...
                    uint fullRaw = (uint)Marshal.ReadInt32(infoBuf, 16);
                    if (fullRaw != BatteryUnknownCapacity && fullRaw > 0 && fullRaw < int.MaxValue)
                        full = (int)fullRaw;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(qiBuf);
                Marshal.FreeHGlobal(infoBuf);
            }

            // 3. Live status: Capacity (mWh) and Rate (mW, negative = discharging).
            int? rate = null, remaining = null;
            var ws = new BATTERY_WAIT_STATUS { BatteryTag = tag, Timeout = 0, PowerState = 0, LowCapacity = 0, HighCapacity = 0 };
            var wsBuf = Marshal.AllocHGlobal(Marshal.SizeOf<BATTERY_WAIT_STATUS>());
            var statusBuf = Marshal.AllocHGlobal(Marshal.SizeOf<BATTERY_STATUS>());
            try
            {
                Marshal.StructureToPtr(ws, wsBuf, false);
                if (DeviceIoControl(handle, IOCTL_BATTERY_QUERY_STATUS, wsBuf, (uint)Marshal.SizeOf<BATTERY_WAIT_STATUS>(),
                        statusBuf, (uint)Marshal.SizeOf<BATTERY_STATUS>(), out _, IntPtr.Zero))
                {
                    var st = Marshal.PtrToStructure<BATTERY_STATUS>(statusBuf);
                    if (st.Capacity != BatteryUnknownCapacity && st.Capacity < int.MaxValue)
                        remaining = (int)st.Capacity;
                    if ((uint)st.Rate != BatteryUnknownRate)
                        rate = st.Rate;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(wsBuf);
                Marshal.FreeHGlobal(statusBuf);
            }

            return new DeviceInfo(rate, remaining, full);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_QUERY_INFORMATION
    {
        public uint BatteryTag;
        public uint InformationLevel;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_WAIT_STATUS
    {
        public uint BatteryTag;
        public uint Timeout;
        public uint PowerState;
        public uint LowCapacity;
        public uint HighCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_STATUS
    {
        public uint PowerState;
        public uint Capacity;
        public uint Voltage;
        public int Rate;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData,
        ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData,
        uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer,
        uint nInBufferSize, out uint lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer,
        uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, ref uint lpInBuffer,
        uint nInBufferSize, out uint lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
