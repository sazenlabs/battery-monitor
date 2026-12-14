using System.ServiceProcess;
using BatteryMonitor.Shared;
using LibreHardwareMonitor.Hardware;

namespace BatteryMonitor.Service;

/// <summary>
/// Reads CPU temperature, power and clocks with LibreHardwareMonitorLib. The values come from the CPU's own registers
/// through the PawnIO kernel driver, which the user installs separately (Battery Monitor never installs a driver).
/// Opened on first use; reads are serialized and cached for a second so the collector and the dashboard share them.
/// </summary>
public sealed class HardwareSensors : IDisposable
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(1);
    private readonly object _lock = new();
    private readonly ILogger<HardwareSensors> _log;
    private Computer? _computer;
    private readonly FanReader _fan = new();
    private SensorsDto? _last;
    private DateTime _lastDriverCheck = DateTime.MinValue;
    private bool _driverRunning;
    private bool _disposed;

    public HardwareSensors(ILogger<HardwareSensors> log) => _log = log;

    public SensorsDto Read()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_last is not null && now - _last.Utc < CacheFor) return _last;
            return _last = ReadLocked(now);
        }
    }

    private SensorsDto ReadLocked(DateTime now)
    {
        if (_disposed) return Fail("error", "The sensor reader has stopped.", now);

        // Check the driver every minute: if it is removed or stopped, say so instead of showing zeros.
        if (now - _lastDriverCheck > TimeSpan.FromMinutes(1))
        {
            _driverRunning = PawnIoRunning();
            _lastDriverCheck = now;
            if (!_driverRunning && _computer is not null) { CloseComputer(); }
        }
        if (!_driverRunning)
            return Fail("no_driver", "Temperature, power and clock speeds need the free PawnIO driver, which is not installed or not running.", now);

        try
        {
            if (_computer is null)
            {
                _computer = new Computer { IsCpuEnabled = true };
                _computer.Open();
            }
            var cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (cpu is null) return Sensors.Map(null, [], now);
            cpu.Update();
            var raw = cpu.Sensors.Select(s => new RawSensor(s.SensorType.ToString(), s.Name, s.Value)).ToList();
            var dto = Sensors.Map(cpu.Name, raw, now);
            return dto.State == "ok" ? dto with { FanRpm = _fan.Read(now) } : dto;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading CPU sensors failed");
            CloseComputer();
            return Fail("error", "Reading the sensors failed: " + ex.Message, now);
        }
    }

    private static SensorsDto Fail(string state, string note, DateTime now) =>
        new(state, note, null, null, null, null, null, [], now);

    private static bool PawnIoRunning()
    {
        try
        {
            using var sc = new ServiceController("PawnIO");
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch { return false; } // not installed
    }

    private void CloseComputer()
    {
        try { _computer?.Close(); } catch { /* already gone */ }
        _computer = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            CloseComputer();
            _fan.Dispose();
        }
    }
}
