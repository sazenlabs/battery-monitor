using BatteryMonitor.Shared;
using LibreHardwareMonitor.Hardware;

namespace BatteryMonitor.Service;

/// <summary>
/// Drive health (SMART, through LibreHardwareMonitorLib; needs admin rights, which the service has, but no driver)
/// and free space per fixed volume. Opened on first use, cached for 2 s.
/// </summary>
public sealed class StorageHealth : IDisposable
{
    private readonly object _lock = new();
    private readonly ILogger<StorageHealth> _log;
    private Computer? _computer;
    private StorageDto? _last;
    private bool _disposed;

    public StorageHealth(ILogger<StorageHealth> log) => _log = log;

    public StorageDto Read()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_last is not null && now - _last.Utc < TimeSpan.FromSeconds(2)) return _last;
            var volumes = Volumes();
            if (_disposed) return _last = new StorageDto("error", "Stopped.", [], volumes, now);
            try
            {
                if (_computer is null)
                {
                    _computer = new Computer { IsStorageEnabled = true };
                    _computer.Open();
                }
                var drives = new List<DriveHealthDto>();
                foreach (var h in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage))
                {
                    h.Update();
                    drives.Add(StorageMap.Map(h.Name, h.Sensors.Select(s => new RawSensor(s.SensorType.ToString(), s.Name, s.Value))));
                }
                return _last = new StorageDto("ok", drives.Count == 0 ? "No drive reported its health. Reading it needs administrator rights, which the installed service has." : null,
                    drives, volumes, now);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Reading drive health failed");
                try { _computer?.Close(); } catch { }
                _computer = null;
                return _last = new StorageDto("error", "Reading drive health failed: " + ex.Message, [], volumes, now);
            }
        }
    }

    /// <summary>Used and free space of every ready fixed drive (cheap: one call per drive).</summary>
    public static List<VolumeDto> Volumes()
    {
        var list = new List<VolumeDto>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                list.Add(new VolumeDto(d.Name, string.IsNullOrEmpty(d.VolumeLabel) ? null : d.VolumeLabel, d.DriveFormat, d.TotalSize, d.TotalFreeSpace));
            }
            catch { /* drive went away */ }
        }
        return list;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            try { _computer?.Close(); } catch { }
            _computer = null;
        }
    }
}
