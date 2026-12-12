using System.Globalization;
using System.Xml.Linq;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Service;

/// <summary>
/// One System-log record the restart check reads: a User32 1074 shutdown/restart request (<see cref="Process"/> set),
/// or a Kernel-General 12 "operating system started" (<see cref="Process"/> null).
/// </summary>
public sealed record RestartEvent(DateTime Utc, string? Process, string User, string Reason, string Type);

/// <summary>
/// On service start, reports shutdowns and restarts that Windows started by itself (a User32 1074 request made as
/// SYSTEM, such as Windows Update), since they close every open app without the user asking. A SYSTEM request within
/// 2 minutes of the user's own shut-down or restart is part of that and is skipped. Requests less than 30 minutes
/// apart (Windows Update often restarts twice) become one <c>system_restart</c> alert. Each is reported once
/// (meta key <see cref="MetaKey"/>). Clean shutdowns only: crashes and power loss are <see cref="UncleanShutdownCheck"/>.
/// </summary>
public static class SystemRestartCheck
{
    public const string MetaKey = "restart_seen_utc";
    public static readonly TimeSpan FirstRunWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan UserLink = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Group = TimeSpan.FromMinutes(30);

    public static List<AlertDto> Run(Db db, Func<DateTime, IReadOnlyList<RestartEvent>> read, DateTime nowUtc, TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.Local;
        var raised = new List<AlertDto>();
        DateTime? seen = DateTime.TryParse(db.GetMeta(MetaKey), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var s) ? s.ToUniversalTime() : null;
        var since = seen ?? nowUtc - FirstRunWindow;
        // Read a little earlier so a user's own request just before `since` still links to a SYSTEM one after it.
        var all = read(since - UserLink).OrderBy(e => e.Utc).ToList();
        var requests = all.Where(e => e.Process is not null).ToList();
        var auto = requests.Where(e => e.Utc > since && IsSystem(e.User)
            && !requests.Any(u => !IsSystem(u.User) && u.Utc <= e.Utc && e.Utc - u.Utc <= UserLink)).ToList();

        var groups = new List<List<RestartEvent>>();
        foreach (var e in auto)
        {
            if (groups.Count > 0 && e.Utc - groups[^1][^1].Utc <= Group) groups[^1].Add(e);
            else groups.Add([e]);
        }
        foreach (var g in groups.TakeLast(3))
        {
            var lastReq = g[^1].Utc;
            DateTime? up = all.FirstOrDefault(e => e.Process is null && e.Utc > lastReq)?.Utc;
            // Windows keeps running for a minute or two after the request, so the last reading is before the first boot.
            var down = all.FirstOrDefault(e => e.Process is null && e.Utc > g[0].Utc)?.Utc ?? nowUtc;
            var alert = new AlertDto(nowUtc, "system_restart", 0, Who(g[0]), Describe(db, g, down, up, tz));
            db.InsertAlert(alert);
            raised.Add(alert);
        }
        var newest = requests.Where(e => e.Utc > since).Select(e => (DateTime?)e.Utc).LastOrDefault();
        if (newest is { } n) db.SetMeta(MetaKey, n.ToString("O", CultureInfo.InvariantCulture));
        else if (seen is null) db.SetMeta(MetaKey, nowUtc.ToString("O", CultureInfo.InvariantCulture));
        return raised;
    }

    private static bool IsSystem(string user) =>
        user.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase) || user.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWindowsUpdate(string? process) =>
        process is not null && (process.Contains("MoUsoCoreWorker", StringComparison.OrdinalIgnoreCase)
            || process.Contains("TrustedInstaller", StringComparison.OrdinalIgnoreCase)
            || process.Contains("usoclient", StringComparison.OrdinalIgnoreCase)
            || process.Contains("wuauclt", StringComparison.OrdinalIgnoreCase)
            || process.Contains(@"\uus\", StringComparison.OrdinalIgnoreCase));

    /// <summary>"Windows Update", or the requesting program's file name.</summary>
    internal static string Who(RestartEvent e)
    {
        if (IsWindowsUpdate(e.Process)) return "Windows Update";
        var p = e.Process ?? "Windows";
        int paren = p.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0) p = p[..paren];
        return Path.GetFileName(p);
    }

    internal static string Describe(Db db, List<RestartEvent> g, DateTime downUtc, DateTime? upUtc, TimeZoneInfo tz)
    {
        string Local(DateTime u) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(u, DateTimeKind.Utc), tz)
            .ToString("HH:mm", CultureInfo.InvariantCulture);
        var first = g[0];
        bool update = g.Any(e => IsWindowsUpdate(e.Process));
        bool restart = g.Any(e => e.Type.Contains("restart", StringComparison.OrdinalIgnoreCase));
        string verb = restart ? "restarted" : "shut down";
        string times = g.Count > 1 ? $" ({g.Count} times)" : "";
        string what = update
            ? $"Windows Update {verb} the laptop at {Local(first.Utc)}{times} to install updates. Open apps were closed."
            : $"{Who(first)} {verb} the laptop at {Local(first.Utc)}{times} ({first.Reason}). Open apps were closed.";
        var last = db.BatterySeries(first.Utc.AddHours(-6), downUtc, 100000).LastOrDefault();
        string reading = last is null ? "" : $" Last reading {Local(last.Utc)} at {last.Percent}%{(last.OnAc ? " on the charger" : " on battery")}.";
        string back = upUtc is { } u ? $" Back up at {Local(u)}." : "";
        string tip = update ? " To stop this, widen Active hours in Settings → Windows Update → Advanced options." : "";
        return what + reading + back + tip;
    }

    /// <summary>Reads User32 1074 and Kernel-General 12 events since <paramref name="sinceUtc"/> from the System log.</summary>
    public static IReadOnlyList<RestartEvent> ReadSystemLog(DateTime sinceUtc)
    {
        string t = sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string q = "*[System[((Provider[@Name='User32'] and EventID=1074) or (Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12))"
            + " and TimeCreated[@SystemTime>='" + t + "']]]";
        var list = new List<RestartEvent>();
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(
            new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, q));
        for (var e = reader.ReadEvent(); e is not null; e = reader.ReadEvent())
        {
            using (e)
            {
                if (e.TimeCreated is not { } when) continue;
                var utc = when.ToUniversalTime();
                if (e.Id == 12) { list.Add(new RestartEvent(utc, null, "", "", "")); continue; }
                var data = XDocument.Parse(e.ToXml()).Descendants()
                    .Where(x => x.Name.LocalName == "Data" && x.Attribute("Name") is not null)
                    .ToDictionary(x => x.Attribute("Name")!.Value, x => x.Value);
                string P(string k) => data.TryGetValue(k, out var v) ? v.Trim() : "";
                list.Add(new RestartEvent(utc, P("param1"), P("param7"), P("param3"), P("param5")));
            }
        }
        return list;
    }
}
