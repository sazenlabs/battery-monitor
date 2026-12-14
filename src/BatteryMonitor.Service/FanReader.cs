using System.Diagnostics;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace BatteryMonitor.Service;

/// <summary>Byte access to the embedded controller's two I/O ports (0x62 data, 0x66 command/status).</summary>
public interface IEcPorts : IDisposable
{
    byte In(int port);
    void Out(int port, byte value);
}

/// <summary>
/// Fan speed of a ThinkPad, read from the embedded controller (registers 0x84 low, 0x85 high). Read-only: the only
/// command ever sent is "read byte" (0x80). Other makers use these registers for other things, so it only opens on a
/// ThinkPad. Windows and other tools share the controller, so a read can fail; a failed one is retried, then the last
/// good value is kept for a few seconds. Not thread-safe: HardwareSensors serializes the calls.
/// </summary>
public sealed class FanReader : IDisposable
{
    private const int Data = 0x62, Command = 0x66;
    private const byte ReadByte = 0x80, SpeedLow = 0x84, SpeedHigh = 0x85;
    private const int OutputFull = 0x01, InputFull = 0x02;
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(10);

    private readonly Func<IEcPorts?> _open;
    private readonly TimeSpan _wait;
    private IEcPorts? _ports;
    private Mutex? _mutex;
    private bool _abandoned; // a read gave up after asking, so its answer may still arrive
    private int? _last;
    private DateTime _lastUtc;

    public FanReader() : this(OpenPawnIo, TimeSpan.FromMilliseconds(30)) { }

    internal FanReader(Func<IEcPorts?> open, TimeSpan wait) => (_open, _wait) = (open, wait);

    /// <summary>Speed in RPM (0 when the fan is off), or null when it cannot be read.</summary>
    public int? Read(DateTime utc)
    {
        try
        {
            _ports ??= _open();
            if (_ports is null) return null;
            if (ReadSpeed() is int rpm)
            {
                (_last, _lastUtc) = (rpm, utc);
                return rpm;
            }
        }
        catch (Exception)
        {
            Close();
        }
        return utc - _lastUtc <= KeepFor ? _last : null;
    }

    private int? ReadSpeed()
    {
        // The name other monitoring tools use to take turns on the controller.
        _mutex ??= new Mutex(false, @"Global\Access_EC");
        try { if (!_mutex.WaitOne(200)) return null; }
        catch (AbandonedMutexException) { /* the owner died; the mutex is ours now */ }
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (ReadRegister(SpeedHigh) is not byte high || ReadRegister(SpeedLow) is not byte low) continue;
                if (ReadRegister(SpeedHigh) != high) continue; // changed between the two bytes
                var rpm = high << 8 | low;
                if (rpm < 10_000) return rpm;
            }
            return null;
        }
        finally { _mutex.ReleaseMutex(); }
    }

    private byte? ReadRegister(byte address)
    {
        if (!WaitFor(InputFull, 0)) return null;
        if (_abandoned && (_ports!.In(Command) & OutputFull) != 0) _ports.In(Data); // drop our own late answer
        _abandoned = false;
        _ports!.Out(Command, ReadByte);
        if (!WaitFor(InputFull, 0)) return null;
        _ports.Out(Data, address);
        if (WaitFor(OutputFull, OutputFull)) return _ports.In(Data);
        _abandoned = true;
        return null;
    }

    private bool WaitFor(int mask, int want)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            if ((_ports!.In(Command) & mask) == want) return true;
            Thread.Yield();
        } while (sw.Elapsed < _wait);
        return false;
    }

    private void Close()
    {
        _ports?.Dispose();
        _ports = null;
    }

    public void Dispose()
    {
        Close();
        _mutex?.Dispose();
        _mutex = null;
    }

    private static IEcPorts? OpenPawnIo()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        if (bios?.GetValue("SystemFamily") is not string family || !family.StartsWith("ThinkPad", StringComparison.OrdinalIgnoreCase))
            return null;
        return PawnIoEcPorts.Open();
    }

    /// <summary>The ports through the PawnIO driver, with the module LibreHardwareMonitor ships for them.</summary>
    private sealed class PawnIoEcPorts : IEcPorts
    {
        private const string Dll = "PawnIOLib.dll";
        private IntPtr _handle;

        public static PawnIoEcPorts Open()
        {
            using var module = typeof(Computer).Assembly.GetManifestResourceStream("LibreHardwareMonitor.Resources.PawnIo.LpcACPIEC.bin")
                ?? throw new InvalidOperationException("The embedded controller module is missing.");
            var blob = new byte[module.Length];
            module.ReadExactly(blob);

            var ports = new PawnIoEcPorts();
            Check(pawnio_open(out ports._handle));
            try { Check(pawnio_load(ports._handle, blob, blob.Length)); }
            catch { ports.Dispose(); throw; }
            return ports;
        }

        public byte In(int port)
        {
            var result = new ulong[1];
            Check(pawnio_execute(_handle, "ioctl_pio_read", [(ulong)port], 1, result, 1, out _));
            return (byte)result[0];
        }

        public void Out(int port, byte value) =>
            Check(pawnio_execute(_handle, "ioctl_pio_write", [(ulong)port, value], 2, [], 0, out _));

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) _ = pawnio_close(_handle);
            _handle = IntPtr.Zero;
        }

        private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

        // Loaded from PawnIO's own folder under Program Files only, never from the search path.
        static PawnIoEcPorts() => NativeLibrary.SetDllImportResolver(typeof(PawnIoEcPorts).Assembly, (name, _, _) =>
            name == Dll
                ? NativeLibrary.Load(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", Dll))
                : IntPtr.Zero);

        [DllImport(Dll)] private static extern int pawnio_open(out IntPtr handle);
        [DllImport(Dll)] private static extern int pawnio_load(IntPtr handle, byte[] blob, nint size);
        [DllImport(Dll, CharSet = CharSet.Ansi)]
        private static extern int pawnio_execute(IntPtr handle, string name, ulong[] input, nint inputSize,
            [Out] ulong[] output, nint outputSize, out nint returnSize);
        [DllImport(Dll)] private static extern int pawnio_close(IntPtr handle);
    }
}
