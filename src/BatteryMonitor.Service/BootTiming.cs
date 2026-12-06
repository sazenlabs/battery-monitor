using System.Diagnostics.Eventing.Reader;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>Reads the last boot's timing from the System event log. Windows only; any failure gives null.</summary>
public static class BootTiming
{
    /// <summary>
    /// Kernel start (Kernel-General 12) within 10 minutes of <paramref name="bootUtc"/>, then the first EventLog 6005
    /// and Winlogon 7001 within 30 minutes after it.
    /// </summary>
    public static BootTimingDto? Read(DateTime bootUtc)
    {
        try
        {
            var kernel = First("Microsoft-Windows-Kernel-General", 12, bootUtc.AddMinutes(-10), bootUtc.AddMinutes(10)) ?? bootUtc;
            var until = kernel.AddMinutes(30);
            var services = First("EventLog", 6005, kernel, until);
            var signIn = First("Microsoft-Windows-Winlogon", 7001, kernel, until);
            return Compute(kernel, services, signIn);
        }
        catch { return null; }
    }

    /// <summary>Offsets in seconds from <paramref name="kernel"/>; null when nothing was found. Pure, for tests.</summary>
    public static BootTimingDto? Compute(DateTime kernel, DateTime? services, DateTime? signIn)
    {
        double? S(DateTime? t) => t is { } v && v >= kernel ? Math.Round((v - kernel).TotalSeconds, 1) : null;
        var dto = new BootTimingDto(S(services), S(signIn));
        return dto.ServicesSeconds is null && dto.SignInSeconds is null ? null : dto;
    }

    /// <summary>Event log XPath time: invariant culture, so the calendar and time separator are always ISO.</summary>
    private static string Xp(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime? First(string provider, int id, DateTime fromUtc, DateTime toUtc)
    {
        string q = $"*[System[Provider[@Name='{provider}'] and EventID={id} and TimeCreated[@SystemTime>='{Xp(fromUtc)}Z' and @SystemTime<='{Xp(toUtc)}Z']]]";
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q));
        DateTime? best = null;
        for (var e = reader.ReadEvent(); e is not null; e = reader.ReadEvent())
            using (e)
                if (e.TimeCreated is { } t && (best is null || t.ToUniversalTime() < best)) best = t.ToUniversalTime();
        return best;
    }
}
