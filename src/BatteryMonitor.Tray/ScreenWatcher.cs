using System.Runtime.InteropServices;

namespace BatteryMonitor.Tray;

/// <summary>
/// Tells the tray when the display turns on or off. A service cannot easily get display notifications, so the tray
/// registers for GUID_CONSOLE_DISPLAY_STATE on a hidden window and reports changes to the service.
/// </summary>
internal sealed class ScreenWatcher : NativeWindow, IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private readonly Action<bool> _changed;
    private IntPtr _registration;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    public ScreenWatcher(Action<bool> changed)
    {
        _changed = changed;
        CreateHandle(new CreateParams()); // a hidden, never-shown window
        var guid = ConsoleDisplayState;
        _registration = RegisterPowerSettingNotification(Handle, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_registration == IntPtr.Zero)
            Console.Error.WriteLine("Screen notifications not available: error " + Marshal.GetLastWin32Error());
    }

    /// <summary>The data of a POWERBROADCAST_SETTING: 0 off, 1 on, 2 dimmed. Public for tests of the layout.</summary>
    internal static bool? ParseDisplayState(IntPtr lParam)
    {
        // POWERBROADCAST_SETTING { GUID PowerSetting; DWORD DataLength; UCHAR Data[1]; }
        var guid = Marshal.PtrToStructure<Guid>(lParam);
        if (guid != ConsoleDisplayState) return null;
        int length = Marshal.ReadInt32(lParam, 16);
        if (length < 4) return null;
        return Marshal.ReadInt32(lParam, 20) != 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_POWERBROADCAST && (int)m.WParam == PBT_POWERSETTINGCHANGE && ParseDisplayState(m.LParam) is bool on)
        {
            try { _changed(on); } catch (Exception ex) { Console.Error.WriteLine("Screen change failed: " + ex.Message); }
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_registration != IntPtr.Zero) { UnregisterPowerSettingNotification(_registration); _registration = IntPtr.Zero; }
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
