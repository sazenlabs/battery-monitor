using System.Diagnostics;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tray;

/// <summary>Opens a weekly report in the default browser, but only a report file inside the reports folder.</summary>
internal static class ReportOpener
{
    public static (bool Ok, string Message) Open(string? path)
    {
        var dir = ReportPaths.Dir(Paths.DataDir);
        if (!ReportPaths.IsValid(dir, path)) return (false, "That is not a report file.");
        var full = Path.GetFullPath(path!);
        if (!File.Exists(full)) return (false, "That report no longer exists.");
        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true })?.Dispose();
            return (true, "Opened in your browser.");
        }
        catch (Exception ex) { return (false, "Could not open the report: " + ex.Message); }
    }
}
