using System.Globalization;
using System.Xml.Linq;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>One Kernel-Power event 41: the PC came back after it stopped without a clean shutdown.</summary>
public sealed record UncleanBoot(DateTime Utc, int BugcheckCode, int SleepInProgress, bool PowerButton);

/// <summary>
/// On service start, looks for Windows' "rebooted without cleanly shutting down" record (Kernel-Power 41) that has not
/// been reported yet and raises an <c>unclean_shutdown</c> alert saying when the last reading was, the battery level
/// and whether the PC was going to sleep. Each boot is reported once (meta key <see cref="MetaKey"/>).
/// </summary>
public static class UncleanShutdownCheck
{
    public const string MetaKey = "unclean_seen_utc";
    /// <summary>On the first run only boots this recent are reported, so old history does not raise alerts.</summary>
    public static readonly TimeSpan FirstRunWindow = TimeSpan.FromHours(24);

    /// <summary>Returns the alerts it raised.</summary>
    public static List<AlertDto> Run(Db db, Func<DateTime, IReadOnlyList<UncleanBoot>> read, DateTime nowUtc, TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.Local;
        var raised = new List<AlertDto>();
        DateTime? seen = DateTime.TryParse(db.GetMeta(MetaKey), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var s) ? s.ToUniversalTime() : null;
        var since = seen ?? nowUtc - FirstRunWindow;
        var boots = read(since).Where(b => b.Utc > since).OrderBy(b => b.Utc).ToList();
        foreach (var b in boots.TakeLast(3)) // a long run of them is one problem, not three balloons
        {
            var alert = new AlertDto(nowUtc, "unclean_shutdown", 0, "Laptop", Describe(db, b, tz));
            db.InsertAlert(alert);
            raised.Add(alert);
        }
        if (boots.Count > 0) db.SetMeta(MetaKey, boots[^1].Utc.ToString("O", CultureInfo.InvariantCulture));
        else if (seen is null) db.SetMeta(MetaKey, nowUtc.ToString("O", CultureInfo.InvariantCulture));
        return raised;
    }

    internal static string Describe(Db db, UncleanBoot b, TimeZoneInfo tz)
    {
        string Local(DateTime u) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(u, DateTimeKind.Utc), tz)
            .ToString("HH:mm", CultureInfo.InvariantCulture);
        var last = db.BatterySeries(b.Utc.AddHours(-6), b.Utc, 100000).LastOrDefault();
        string what = b.BugcheckCode != 0
            ? $"Windows crashed (stop code 0x{b.BugcheckCode:X})."
            : b.PowerButton ? "The power button was held down."
            : b.SleepInProgress != 0 ? "The laptop stopped while going to or coming back from sleep."
            : "The laptop lost power or froze.";
        string reading = last is null ? "" : $" Last reading {Local(last.Utc)} at {last.Percent}%{(last.OnAc ? " on the charger" : " on battery")}.";
        return $"{what}{reading} Back up at {Local(b.Utc)}. The chart has a gap for that time.";
    }

    /// <summary>Reads Kernel-Power 41 events since <paramref name="sinceUtc"/> from the System log.</summary>
    public static IReadOnlyList<UncleanBoot> ReadSystemLog(DateTime sinceUtc)
    {
        string q = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and TimeCreated[@SystemTime>='"
            + sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']]]";
        var list = new List<UncleanBoot>();
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(
            new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, q));
        for (var e = reader.ReadEvent(); e is not null; e = reader.ReadEvent())
        {
            using (e)
            {
                if (e.TimeCreated is not { } t) continue;
                var data = XDocument.Parse(e.ToXml()).Descendants()
                    .Where(x => x.Name.LocalName == "Data" && x.Attribute("Name") is not null)
                    .ToDictionary(x => x.Attribute("Name")!.Value, x => x.Value);
                list.Add(new UncleanBoot(t.ToUniversalTime(), Num(data, "BugcheckCode"), Num(data, "SleepInProgress"),
                    Num(data, "PowerButtonTimestamp") != 0));
            }
        }
        return list;
    }

    private static int Num(Dictionary<string, string> d, string key)
    {
        if (!d.TryGetValue(key, out var v)) return 0;
        v = v.Trim();
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? (int)h : 0;
        return long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? (int)n : 0;
    }
}
