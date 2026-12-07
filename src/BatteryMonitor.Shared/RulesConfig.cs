using System.Globalization;
using System.Text.Json;

namespace BatteryMonitor.Shared;

/// <summary>A process the service may stop on its own: mean CPU of one process over a window.</summary>
public sealed class AutoKillRule
{
    public string Name { get; set; } = "";
    public double CpuPercent { get; set; } = 50;
    public double Minutes { get; set; } = 5;
    public bool OnBatteryOnly { get; set; } = true;
}

public sealed class BatterySaverConfig
{
    public bool Enabled { get; set; }
    public bool SwitchPowerMode { get; set; } = true;
    public List<string> Suspend { get; set; } = new();
}

/// <summary>A field-level validation problem. Field is a dotted path such as "autoKill.0.name".</summary>
public sealed record RulesError(string Field, string Message);

/// <summary>The user's rules, stored as rules.json in the data folder.</summary>
public sealed class RulesConfig
{
    public double DrainAlertPctPerHour { get; set; } = 15;
    public int HighChargePct { get; set; } = 80;
    public int LowBatteryPct { get; set; } = 20;
    public string DailySummaryTime { get; set; } = "21:00";
    public bool AlertOnUnexpectedWake { get; set; } = true;
    public double UnusualDrainFactor { get; set; } = 1.5;
    public bool AlertOnUnusualDrain { get; set; } = true;
    public double StuckCpuPercent { get; set; } = 15;
    public double StuckMinutes { get; set; } = 5;
    /// <summary>CPU heat alert (needs the PawnIO driver for the temperature): at or above HeatAlertC for HeatMinutes.</summary>
    public bool AlertOnHeat { get; set; } = true;
    public double HeatAlertC { get; set; } = 90;
    public double HeatMinutes { get; set; } = 5;
    public List<AutoKillRule> AutoKill { get; set; } = new();
    public BatterySaverConfig BatterySaver { get; set; } = new();
    public List<string> ExtraProtected { get; set; } = new();

    /// <summary>
    /// 0 in a rules.json written before claude and rclone left the built-in list; 1 once they were copied into
    /// ExtraProtected (done once on load, so removing them later sticks).
    /// </summary>
    public int ProtectedVersion { get; set; }

    /// <summary>
    /// Set by the service when the rules are saved, never by the client: the SID of the user who saved them. Auto-kill and
    /// battery saver act only on that user's processes. Null in older files (then: the console user's processes).
    /// </summary>
    public string? ActsForSid { get; set; }

    /// <summary>Set by the service: the rules were saved by an elevated administrator, so they may act on any process.</summary>
    public bool ActsForAnyone { get; set; }

    /// <summary>
    /// Set by the service: the integrity level (0x2000 medium, 0x3000 high) of the process that saved the rules. They act
    /// only on processes at or below it, so a non-elevated save cannot stop the same user's elevated programs. Null in
    /// older files and for an elevated administrator's save (then: medium, or any for an administrator).
    /// </summary>
    public int? ActsForIntegrity { get; set; }

    /// <summary>Protected by default but removable: they were built in until 2026-12-04.</summary>
    public static readonly string[] DefaultProtected = ["claude.exe", "rclone.exe"];

    public const int MaxEntries = 50;

    private static readonly char[] BadNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static RulesConfig Defaults() => new() { ExtraProtected = [.. DefaultProtected], ProtectedVersion = 1 };

    /// <summary>Parses "HH:mm" (24 h). Returns null when it is not a time of day.</summary>
    public static TimeSpan? ParseTime(string? s) =>
        TimeSpan.TryParseExact((s ?? "").Trim(), @"h\:mm", CultureInfo.InvariantCulture, out var t)
        && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1) ? t : null;

    /// <summary>
    /// Returns a clamped, normalised copy plus any errors. Numbers are clamped into range (not an error);
    /// bad times, empty names, duplicates and protected names are errors, and a config with errors is not saved.
    /// </summary>
    public (RulesConfig Config, List<RulesError> Errors) Validate()
    {
        var errors = new List<RulesError>();
        var c = new RulesConfig
        {
            DrainAlertPctPerHour = Math.Round(Clamp(DrainAlertPctPerHour, 1, 100, 15), 1),
            HighChargePct = (int)Clamp(HighChargePct, 50, 100, 80),
            LowBatteryPct = (int)Clamp(LowBatteryPct, 1, 50, 20),
            AlertOnUnexpectedWake = AlertOnUnexpectedWake,
            UnusualDrainFactor = Math.Round(Clamp(UnusualDrainFactor, 1.1, 10, 1.5), 1),
            AlertOnUnusualDrain = AlertOnUnusualDrain,
            StuckCpuPercent = Math.Round(Clamp(StuckCpuPercent, 1, 100, 15), 1),
            StuckMinutes = Math.Round(Clamp(StuckMinutes, 1, 240, 5), 1),
            AlertOnHeat = AlertOnHeat,
            HeatAlertC = Math.Round(Clamp(HeatAlertC, 50, 110, 90), 1),
            HeatMinutes = Math.Round(Clamp(HeatMinutes, 1, 60, 5), 1),
            ProtectedVersion = 1,
            ActsForSid = ActsForSid,
            ActsForAnyone = ActsForAnyone,
            ActsForIntegrity = ActsForIntegrity,
        };

        if (ParseTime(DailySummaryTime) is { } t)
            c.DailySummaryTime = $"{t.Hours:00}:{t.Minutes:00}";
        else
        {
            c.DailySummaryTime = "21:00";
            errors.Add(new RulesError("dailySummaryTime", "Use a 24-hour time such as 21:00."));
        }

        // Extra protected names first: the other lists are checked against them.
        var extra = CleanNames(ExtraProtected, "extraProtected", errors, c.ExtraProtected);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kills = AutoKill ?? new();
        if (kills.Count > MaxEntries) errors.Add(new RulesError("autoKill", $"At most {MaxEntries} auto-kill rules."));
        for (int i = 0; i < Math.Min(kills.Count, MaxEntries); i++)
        {
            var k = kills[i] ?? new AutoKillRule();
            var name = (k.Name ?? "").Trim();
            string? problem = NameProblem(name, extra);
            if (problem is null && !seen.Add(ProcessControl.NormalizeName(name)))
                problem = $"{name} is already listed.";
            if (problem is not null) errors.Add(new RulesError($"autoKill.{i}.name", problem));
            c.AutoKill.Add(new AutoKillRule
            {
                Name = name,
                CpuPercent = Math.Round(Clamp(k.CpuPercent, 1, 100, 50), 1),
                Minutes = Math.Round(Clamp(k.Minutes, 1, 240, 5), 1),
                OnBatteryOnly = k.OnBatteryOnly,
            });
        }

        var saver = BatterySaver ?? new();
        c.BatterySaver.Enabled = saver.Enabled;
        c.BatterySaver.SwitchPowerMode = saver.SwitchPowerMode;
        var sus = saver.Suspend ?? new();
        if (sus.Count > MaxEntries) errors.Add(new RulesError("batterySaver.suspend", $"At most {MaxEntries} names."));
        var seenSus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Math.Min(sus.Count, MaxEntries); i++)
        {
            var name = (sus[i] ?? "").Trim();
            string? problem = NameProblem(name, extra);
            if (problem is null && !seenSus.Add(ProcessControl.NormalizeName(name)))
                problem = $"{name} is already listed.";
            if (problem is not null) errors.Add(new RulesError($"batterySaver.suspend.{i}", problem));
            c.BatterySaver.Suspend.Add(name);
        }
        return (c, errors);
    }

    private static string? NameProblem(string name, IEnumerable<string> extra)
    {
        if (name.Length == 0) return "Enter a process name, for example java.exe.";
        if (name.Length > 64 || name.IndexOfAny(BadNameChars) >= 0)
            return "That is not a process name. Use just the file name, for example java.exe.";
        return ProcessControl.NameProtectedReason(name, extra) is { } reason
            ? reason.Replace("will not be touched", "cannot be used here") : null;
    }

    private static List<string> CleanNames(List<string>? input, string field, List<RulesError> errors, List<string> output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = input ?? new();
        for (int i = 0; i < Math.Min(list.Count, MaxEntries); i++)
        {
            var name = (list[i] ?? "").Trim();
            if (name.Length == 0 || name.Length > 64 || name.IndexOfAny(BadNameChars) >= 0)
            {
                errors.Add(new RulesError($"{field}.{i}", "That is not a process name. Use just the file name, for example claude.exe."));
                continue;
            }
            if (seen.Add(ProcessControl.NormalizeName(name))) output.Add(name);
        }
        if (list.Count > MaxEntries) errors.Add(new RulesError(field, $"At most {MaxEntries} names."));
        return output;
    }

    private static double Clamp(double v, double min, double max, double fallback) =>
        double.IsNaN(v) || double.IsInfinity(v) ? fallback : Math.Min(max, Math.Max(min, v));
}

/// <summary>
/// Holds the live rules and persists them to rules.json (atomic: temp file, then replace).
/// Version increases on every change so the collector can notice and apply.
/// </summary>
public sealed class RulesStore
{
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private RulesConfig _current = RulesConfig.Defaults();
    private int _version;

    public string FilePath { get; }

    public RulesStore(string path)
    {
        FilePath = path;
        Load();
    }

    public static RulesStore Default() => new(Path.Combine(Paths.DataDir, "rules.json"));

    public int Version { get { lock (_gate) return _version; } }

    /// <summary>A copy of the current rules.</summary>
    public RulesConfig Get() { lock (_gate) return Clone(_current); }

    private void Load()
    {
        lock (_gate)
        {
            RulesConfig? cfg = null;
            if (File.Exists(FilePath))
            {
                try { cfg = JsonSerializer.Deserialize<RulesConfig>(File.ReadAllText(FilePath), Opts); }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { cfg = null; }
                if (cfg is null)
                {
                    // Unreadable file: keep it for the user, start from defaults.
                    try { File.Move(FilePath, FilePath + ".bad", overwrite: true); } catch (IOException) { }
                }
            }
            if (cfg is not null)
            {
                // Older files: claude and rclone were built in, so keep them protected by copying them into the user's list.
                bool migrate = cfg.ProtectedVersion < 1;
                if (migrate)
                {
                    cfg.ExtraProtected ??= new();
                    foreach (var n in RulesConfig.DefaultProtected.Reverse())
                        if (!cfg.ExtraProtected.Any(e => string.Equals(ProcessControl.NormalizeName(e), ProcessControl.NormalizeName(n), StringComparison.OrdinalIgnoreCase)))
                            cfg.ExtraProtected.Insert(0, n);
                }
                var (clean, errors) = cfg.Validate();
                // Drop only the entries that failed (for example a name that was protected later).
                _current = errors.Count == 0 ? clean : Sanitise(clean, errors);
                if (migrate) TrySave(_current);
            }
            else
            {
                _current = RulesConfig.Defaults();
                TrySave(_current);
            }
            ProcessControl.SetExtraProtected(_current.ExtraProtected);
            _version++;
        }
    }

    /// <summary>Validates, saves and applies. On errors nothing changes.</summary>
    public (bool Ok, List<RulesError> Errors, RulesConfig Config) Set(RulesConfig proposed)
    {
        var (clean, errors) = (proposed ?? new RulesConfig()).Validate();
        lock (_gate)
        {
            if (errors.Count > 0) return (false, errors, Clone(_current));
            try { Write(clean); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new RulesError("", "Could not save rules.json: " + ex.Message));
                return (false, errors, Clone(_current));
            }
            _current = clean;
            ProcessControl.SetExtraProtected(clean.ExtraProtected);
            _version++;
            return (true, errors, Clone(clean));
        }
    }

    private static RulesConfig Sanitise(RulesConfig clean, List<RulesError> errors)
    {
        var bad = errors.Select(e => e.Field).ToHashSet();
        var c = Clone(clean);
        c.AutoKill = c.AutoKill.Where((_, i) => !bad.Contains($"autoKill.{i}.name")).ToList();
        c.BatterySaver.Suspend = c.BatterySaver.Suspend.Where((_, i) => !bad.Contains($"batterySaver.suspend.{i}")).ToList();
        if (bad.Contains("dailySummaryTime")) c.DailySummaryTime = "21:00";
        return c;
    }

    private bool TrySave(RulesConfig cfg)
    {
        try { Write(cfg); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void Write(RulesConfig cfg)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Opts));
        if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
        else File.Move(tmp, FilePath);
    }

    private static RulesConfig Clone(RulesConfig c) =>
        JsonSerializer.Deserialize<RulesConfig>(JsonSerializer.Serialize(c, Opts), Opts)!;
}
