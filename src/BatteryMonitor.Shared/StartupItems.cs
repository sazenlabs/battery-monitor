using System.Text;

namespace BatteryMonitor.Shared;

/// <summary>
/// One thing that starts with Windows, as found on the machine. Kind is run, folder, task or service.
/// UserScope items live in the signed-in user's context (HKCU, the user's Startup folder) and are read and
/// changed by the tray; the rest are read and changed by the service. StartType is set for services only.
/// </summary>
public sealed record StartupItemRaw(string Id, string Name, string Kind, string Source, bool UserScope,
    string? Command, string? ExePath, string? Label, bool Enabled, string? StartType = null);

/// <summary>One row of the Startup view. Energy values are ESTIMATES from the hourly app rollups.</summary>
public sealed record StartupItemDto(string Id, string Name, string Kind, string Source, bool UserScope, string? Command,
    bool Enabled, string? StartType, double? EnergyMwh, double? PerDayMwh, bool Flagged, string? Detail = null);

/// <summary>One recorded change. Prev and New are states: enabled/disabled, or a service start type.</summary>
public sealed record StartupChangeDto(long Id, DateTime Utc, string ItemId, string Name, string Kind, string Prev, string New,
    DateTime? UndoneUtc, double? PerDayMwh);

/// <summary>Energy per app in the first 10 minutes after boot. State is ok, no_data or on_ac.</summary>
public sealed record BootAppDto(string Name, double EnergyMwh);
public sealed record LastBootDto(DateTime BootUtc, string State, double TotalMwh, List<BootAppDto> Apps, BootTimingDto? Timing = null);

/// <summary>
/// How long the last boot took, in seconds after Windows started its kernel (System log): Windows services up
/// (EventLog 6005) and the user signed in (Winlogon 7001, which includes time spent at the sign-in screen).
/// </summary>
public sealed record BootTimingDto(double? ServicesSeconds, double? SignInSeconds);

/// <summary>Reply to startup_list.</summary>
public sealed record StartupListDto(List<StartupItemDto> Items, int WindowsHidden, int ProtectedHidden, double? DaysOfData,
    double? AvgDischargeW, List<string> FlaggedNames, double FlaggedPerDayMwh, double? ExtraMinutesPerDay,
    bool CanChangeMachine, LastBootDto LastBoot);

/// <summary>Reply to startup_set and startup_record.</summary>
public sealed record StartupSetDto(bool Ok, string Message, StartupChangeDto? Change);

/// <summary>Where a Run or Startup-folder item's enabled flag is stored: StartupApproved\Run, Run32 or StartupFolder.</summary>
public sealed record ApprovedRef(bool Machine, string Key, string ValueName);

/// <summary>Item ids: <c>kind|scope|key|name</c>. The name is last, so it may contain "|".</summary>
public static class StartupId
{
    public static string Make(string kind, string scope, string key, string name) => $"{kind}|{scope}|{key}|{name}";

    public static bool TryParse(string? id, out string kind, out string scope, out string key, out string name)
    {
        kind = scope = key = name = "";
        if (string.IsNullOrEmpty(id)) return false;
        var p = id.Split('|', 4);
        if (p.Length != 4 || p[3].Length == 0) return false;
        (kind, scope, key, name) = (p[0], p[1], p[2], p[3]);
        return kind is "run" or "folder" or "task" or "service";
    }

    /// <summary>True for items that only the signed-in user's own context can read and change (HKCU, user Startup folder).</summary>
    public static bool IsUserScope(string? id) =>
        TryParse(id, out _, out var scope, out _, out _) && (scope == "HKCU" || scope == "user");

    public static ApprovedRef? Approved(string? id)
    {
        if (!TryParse(id, out var kind, out var scope, out var key, out var name)) return null;
        return kind switch
        {
            "run" => new ApprovedRef(scope == "HKLM", key, name),
            "folder" => new ApprovedRef(scope == "common", "StartupFolder", name),
            _ => null,
        };
    }
}

/// <summary>Task Manager's StartupApproved bytes: 02 or 06 = enabled, 03 = disabled, followed by a FILETIME when disabled.</summary>
public static class StartupApproved
{
    public const int Length = 12;

    /// <summary>No value, an empty value, or an even first byte means enabled. An odd first byte (03) means disabled.</summary>
    public static bool IsEnabled(byte[]? data) => data is null || data.Length == 0 || (data[0] & 1) == 0;

    /// <summary>Disabled: 03 then the 8-byte FILETIME of <paramref name="utc"/>. Enabled: 02 then zeros.</summary>
    public static byte[] Build(bool enabled, DateTime utc)
    {
        var b = new byte[Length];
        if (enabled) { b[0] = 2; return b; }
        b[0] = 3;
        BitConverter.GetBytes(DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToFileTimeUtc()).CopyTo(b, 4);
        return b;
    }

    /// <summary>The time a disabled value was written, or null.</summary>
    public static DateTime? DisabledAt(byte[]? data) =>
        data is { Length: >= Length } && !IsEnabled(data) && BitConverter.ToInt64(data, 4) is > 0 and var ft
            ? DateTime.FromFileTimeUtc(ft) : null;
}

/// <summary>Command-line helpers, pure.</summary>
public static class StartupCommand
{
    /// <summary>The program path inside a Run value or service ImagePath: quoted, or up to the first ".exe", with %VARS% expanded.</summary>
    public static string? ExtractExe(string? command)
    {
        var c = (command ?? "").Trim();
        if (c.Length == 0) return null;
        c = Environment.ExpandEnvironmentVariables(c);
        if (c.StartsWith("\\??\\", StringComparison.Ordinal)) c = c[4..];
        if (c.StartsWith("\\SystemRoot\\", StringComparison.OrdinalIgnoreCase))
            c = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", c[12..]);
        if (c[0] == '"')
        {
            int end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : c[1..].Trim('"');
        }
        int exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe >= 0) return c[..(exe + 4)];
        int sp = c.IndexOf(' ');
        return sp > 0 ? c[..sp] : c;
    }

    /// <summary>File name without ".exe", or null.</summary>
    public static string? ExeStem(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var n = Path.GetFileName(exePath.Trim());
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : (n.Length == 0 ? null : n);
    }
}

/// <summary>Pure rules: which items are hidden (Windows' own, protected, Battery Monitor) and the energy match.</summary>
public static class StartupClassifier
{
    public static bool IsWindowsItem(StartupItemRaw it, string systemRoot)
    {
        if (it.Kind == "task" && StartupId.TryParse(it.Id, out _, out _, out _, out var path)
            && path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrEmpty(it.ExePath) || string.IsNullOrEmpty(systemRoot)) return false;
        var root = systemRoot.TrimEnd('\\') + "\\";
        string full;
        try { full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(it.ExePath)); }
        catch (Exception) { full = it.ExePath; }
        if (it.Kind != "task" && full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        return IsDefenderBinary(full);
    }

    /// <summary>Folders Microsoft Defender runs from. Only administrators can write there.</summary>
    public static IEnumerable<string> DefenderDirs()
    {
        var pd = Environment.GetEnvironmentVariable("ProgramData");
        var pf = Environment.GetEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrEmpty(pd)) yield return Path.Combine(pd, "Microsoft", "Windows Defender");
        if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "Windows Defender");
    }

    /// <summary>Under a Defender folder and, when the file can be read, signed by Microsoft.</summary>
    public static bool IsDefenderBinary(string fullPath)
    {
        if (!DefenderDirs().Any(d => ProcessTags.IsUnder(fullPath, d))) return false;
        if (!File.Exists(fullPath)) return true;
        try
        {
#pragma warning disable SYSLIB0057 // no replacement exists for reading the signer of a signed PE file
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(fullPath));
            return cert.Subject.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
#pragma warning restore SYSLIB0057
        }
        catch (Exception) { return false; }
    }

    /// <summary>A scheduled task's own name: the last segment of its path.</summary>
    public static string TaskName(string path)
    {
        var t = (path ?? "").TrimEnd('\\');
        int cut = t.LastIndexOf('\\');
        return cut >= 0 ? t[(cut + 1)..] : t;
    }

    /// <summary>Non-null when the item's program or name is on ProcessControl's protected list (or is Battery Monitor).</summary>
    public static string? ProtectedReason(StartupItemRaw it, IEnumerable<string>? extra = null)
    {
        foreach (var n in new[] { StartupCommand.ExeStem(it.ExePath), StartupId.TryParse(it.Id, out _, out _, out _, out var nm) ? nm : it.Name })
            if (n is not null && ProcessControl.NameProtectedReason(Path.GetFileNameWithoutExtension(n) is { Length: > 0 } s ? s : n, extra) is { } r)
                return r;
        return null;
    }

    /// <summary>Drops duplicates (by id), then hides Windows' own and protected items. Returns what stays plus the two counts.</summary>
    public static (List<StartupItemRaw> Visible, int WindowsHidden, int ProtectedHidden) Classify(
        IEnumerable<StartupItemRaw> items, string systemRoot, IEnumerable<string>? extraProtected = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = new List<StartupItemRaw>();
        int win = 0, prot = 0;
        foreach (var it in items)
        {
            if (!seen.Add(it.Id)) continue;
            if (IsWindowsItem(it, systemRoot)) { win++; continue; }
            if (ProtectedReason(it, extraProtected) is not null) { prot++; continue; }
            visible.Add(it);
        }
        return (visible, win, prot);
    }
}

/// <summary>Matches startup items to the 7-day energy per app, and flags the heaviest third that start with Windows.</summary>
public static class StartupEnergy
{
    /// <summary>Below this many days of data a per-day figure would be a wild extrapolation, so it is left out.</summary>
    public const double MinDaysForPerDay = 0.25;

    /// <summary>An item is not flagged for less than 0.5 Wh in 7 days (it would show as 0.0 Wh).</summary>
    public const double MinFlagMwh = 500;

    /// <summary>Flagging needs at least this many days of data.</summary>
    public const double MinFlagDays = 1;

    /// <summary>... and at least this share of everything drawn from the battery in the period.</summary>
    public const double MinFlagShare = 0.02;

    /// <param name="totalDrainMwh">Everything drawn from the battery over the same period as <paramref name="appMwh"/>; 0 if unknown.</param>
    public static List<StartupItemDto> Build(IReadOnlyList<StartupItemRaw> items, IReadOnlyDictionary<string, double> appMwh, double daysOfData,
        double totalDrainMwh = 0)
    {
        double minFlag = Math.Max(MinFlagMwh, MinFlagShare * totalDrainMwh);
        var map = new Dictionary<string, double>(appMwh, StringComparer.OrdinalIgnoreCase);
        var energy = new double?[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            foreach (var key in new[] { it.Label, StartupCommand.ExeStem(it.ExePath) })
                if (!string.IsNullOrWhiteSpace(key) && map.TryGetValue(key, out var mwh)) { energy[i] = mwh; break; }
        }

        int top = (int)Math.Ceiling(items.Count / 3.0);
        var flagged = Enumerable.Range(0, items.Count)
            .OrderByDescending(i => energy[i] ?? 0)
            .Take(top)
            .Where(i => daysOfData >= MinFlagDays && (energy[i] ?? 0) >= minFlag && items[i].Enabled)
            .ToHashSet();

        var list = new List<StartupItemDto>();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            double? perDay = energy[i] is double e && daysOfData >= MinDaysForPerDay ? e / daysOfData : null;
            list.Add(new StartupItemDto(it.Id, it.Name, it.Kind, it.Source, it.UserScope, it.Command, it.Enabled, it.StartType,
                energy[i], perDay, flagged.Contains(i), TaskDetail(it)));
        }
        return list.OrderByDescending(d => d.EnergyMwh ?? -1).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>For a scheduled task, the exe's description as secondary text when it differs from the task name.</summary>
    private static string? TaskDetail(StartupItemRaw it) =>
        it.Kind == "task" && !string.IsNullOrWhiteSpace(it.Label) && !it.Label.Equals(it.Name, StringComparison.OrdinalIgnoreCase)
            ? it.Label : null;

    /// <summary>Extra minutes of battery per day if every flagged item were off: their energy per day divided by the average discharge power.</summary>
    public static double? ExtraMinutesPerDay(double flaggedPerDayMwh, double? avgDischargeW) =>
        avgDischargeW is double w && w > 0.5 && flaggedPerDayMwh > 0 ? flaggedPerDayMwh / (w * 1000.0) * 60.0 : null;
}

public interface IStartupRegistry
{
    byte[]? ReadApproved(ApprovedRef r);
    void WriteApproved(ApprovedRef r, byte[] data);
}

public interface IServiceConfig
{
    /// <summary>Automatic, AutomaticDelayed, Manual or Disabled; null when the service is unknown.</summary>
    string? GetStartType(string name);
    /// <summary>Returns an error text, or null on success.</summary>
    string? SetStartType(string name, string startType);
}

public interface ITaskConfig
{
    bool? GetEnabled(string path);
    string? SetEnabled(string path, bool enabled);
}

/// <summary>
/// Turns an item off or on, reversibly. Nothing is deleted and the Run value itself is never edited: Run and Startup-folder
/// items change only their StartupApproved flag, tasks change Enabled, services change their start type. Every change comes
/// back as a <see cref="StartupChangeDto"/> for the caller to store; <see cref="Restore"/> puts the recorded previous state back.
/// </summary>
public sealed class StartupManager
{
    private readonly IStartupRegistry _reg;
    private readonly IServiceConfig _svc;
    private readonly ITaskConfig _task;
    private readonly bool _handlesUser;
    private readonly Func<DateTime> _now;

    /// <param name="handlesUser">True in the tray (user context: HKCU, user Startup folder); false in the service (everything else).</param>
    public StartupManager(IStartupRegistry reg, IServiceConfig svc, ITaskConfig task, bool handlesUser, Func<DateTime>? now = null)
    {
        _reg = reg; _svc = svc; _task = task; _handlesUser = handlesUser; _now = now ?? (() => DateTime.UtcNow);
    }

    public const string NeedsAdmin = "Windows refused: this needs administrator rights. The service is running without them (a dev console run), so this item can't be changed from here.";

    public (ActionResultDto Result, StartupChangeDto? Change) SetEnabled(string id, bool enable, string? displayName = null, double? perDayMwh = null)
    {
        if (!StartupId.TryParse(id, out var kind, out _, out _, out var name)) return (new(false, "Unknown startup item."), null);
        if (StartupId.IsUserScope(id) != _handlesUser)
            return (new(false, _handlesUser ? "This item is changed by the service." : "This item belongs to the signed-in user and is changed by the tray app."), null);
        var label = string.IsNullOrWhiteSpace(displayName) ? name : displayName;
        try
        {
            var prev = ReadState(id, kind, name);
            if (prev is null) return (new(false, $"{label} was not found any more."), null);

            string target;
            if (kind == "service")
            {
                bool auto = prev is "Automatic" or "AutomaticDelayed";
                if (enable) { if (auto) return (new(true, $"{label} already starts with Windows."), null); target = "Automatic"; }
                else { if (!auto) return (new(true, $"{label} does not start with Windows."), null); target = "Manual"; }
            }
            else
            {
                target = enable ? "enabled" : "disabled";
                if (prev == target) return (new(true, $"{label} is already {target}."), null);
            }

            if (WriteState(id, kind, name, target) is { } err) return (new(false, err), null);
            var change = new StartupChangeDto(0, _now(), id, label, kind, prev, target, null, perDayMwh);
            return (new(true, enable ? $"{label} will start with Windows again." : $"{label} will no longer start with Windows."), change);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (new(false, NeedsAdmin), null);
        }
        catch (Exception ex)
        {
            return (new(false, "Could not change it: " + ex.Message), null);
        }
    }

    /// <summary>Puts <paramref name="change"/>.Prev back, exactly (a service returns to its recorded start type).</summary>
    public ActionResultDto Restore(StartupChangeDto change)
    {
        if (!StartupId.TryParse(change.ItemId, out var kind, out _, out _, out var name)) return new(false, "Unknown startup item.");
        if (StartupId.IsUserScope(change.ItemId) != _handlesUser)
            return new(false, _handlesUser ? "This item is changed by the service." : "This item belongs to the signed-in user and is changed by the tray app.");
        try
        {
            if (ReadState(change.ItemId, kind, name) is null) return new(false, $"{change.Name} was not found any more.");
            if (WriteState(change.ItemId, kind, name, change.Prev) is { } err) return new(false, err);
            return new(true, $"{change.Name} is back to how it was ({Describe(change.Prev)}).");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(false, NeedsAdmin);
        }
        catch (Exception ex)
        {
            return new(false, "Could not change it: " + ex.Message);
        }
    }

    public static string Describe(string state) => state switch
    {
        "enabled" => "starts with Windows",
        "disabled" => "off",
        "Automatic" => "automatic start",
        "AutomaticDelayed" => "automatic start, delayed",
        "Manual" => "manual start",
        _ => state,
    };

    private string? ReadState(string id, string kind, string name)
    {
        switch (kind)
        {
            case "run":
            case "folder":
                return StartupApproved.IsEnabled(_reg.ReadApproved(StartupId.Approved(id)!)) ? "enabled" : "disabled";
            case "task":
                return _task.GetEnabled(name) is bool b ? (b ? "enabled" : "disabled") : null;
            default:
                return _svc.GetStartType(name);
        }
    }

    private string? WriteState(string id, string kind, string name, string state)
    {
        switch (kind)
        {
            case "run":
            case "folder":
                _reg.WriteApproved(StartupId.Approved(id)!, StartupApproved.Build(state == "enabled", _now()));
                return null;
            case "task":
                return _task.SetEnabled(name, state == "enabled");
            default:
                return _svc.SetStartType(name, state);
        }
    }
}

/// <summary>CSV per RFC 4180: comma separated, CRLF line ends, fields with a comma, quote or line break are quoted. Invariant culture.</summary>
public static class Csv
{
    public static string Field(string? s)
    {
        s ??= "";
        return s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>
    /// Text a spreadsheet would read as a formula (starting with = + - @ tab or CR) gets a leading apostrophe, so it shows
    /// as text. Process names in an export can be chosen by any user ("=HYPERLINK(...).exe"). Numbers are not changed.
    /// </summary>
    public static string Text(string s) => s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + s : s;

    public static string Row(IEnumerable<object?> fields) =>
        string.Join(",", fields.Select(f => Field(f switch
        {
            null => "",
            string s => Text(s),
            DateTime d => d.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            System.Text.Json.JsonElement je => je.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => Text(je.GetString() ?? ""),
                System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => "",
                _ => je.GetRawText(),
            },
            IFormattable x => x.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => f.ToString(),
        })));

    public static string Build(IEnumerable<string> header, IEnumerable<IEnumerable<object?>> rows)
    {
        var sb = new StringBuilder();
        sb.Append(Row(header.Cast<object?>())).Append("\r\n");
        foreach (var r in rows) sb.Append(Row(r)).Append("\r\n");
        return sb.ToString();
    }
}

/// <summary>Where weekly reports live and which paths may be read or opened.</summary>
public static class ReportPaths
{
    public static string Dir(string dataDir) => Path.Combine(dataDir, "reports");
    /// <summary>The path after "File: " in a weekly alert message, or null.</summary>
    public static string? PathFromMessage(string? message)
    {
        var m = System.Text.RegularExpressions.Regex.Match(message ?? "", @"File: (.+)$");
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }


    /// <summary>True only for a "week-YYYY-MM-DD.html" file directly inside the reports folder. Rejects "..", other folders and other names.</summary>
    public static bool IsValid(string reportsDir, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(reportsDir)) return false;
        if (path.Contains("..", StringComparison.Ordinal) || path.IndexOf('\0') >= 0) return false;
        try
        {
            var dir = Path.GetFullPath(reportsDir).TrimEnd('\\', '/');
            var full = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(full)?.TrimEnd('\\', '/');
            if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(full), @"^week-\d{4}-\d{2}-\d{2}\.html$");
        }
        catch (Exception) { return false; }
    }
}
