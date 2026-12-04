using System.Runtime.InteropServices;

namespace BatteryMonitor.Tray;

/// <summary>
/// PIDs that own a visible top-level window in the signed-in user session. The service runs in
/// session 0 and cannot see these, so the tray supplies them. One EnumWindows pass gives the same
/// answer as checking Process.MainWindowHandle for every process, without a window enumeration per
/// process. A window counts when it is visible, has no owner, has a title, is not a tool window and
/// is not cloaked (suspended UWP apps are cloaked).
/// </summary>
internal static class WindowProbe
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const uint GW_OWNER = 4;
    private const int DWMWA_CLOAKED = 14;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    public static HashSet<int> WindowPids()
    {
        var pids = new HashSet<int>();
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
                if (GetWindowTextLengthW(h) == 0) return true;
                if ((GetWindowLongPtrW(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return true;
                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                GetWindowThreadProcessId(h, out uint pid);
                pids.Add((int)pid);
            }
            catch { /* ignore one bad window */ }
            return true;
        }, IntPtr.Zero);
        return pids;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtrW(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
