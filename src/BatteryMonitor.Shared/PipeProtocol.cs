using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace BatteryMonitor.Shared;

/// <summary>Wire format of the named-pipe API: one JSON request line in, one JSON response line out.</summary>
public static class PipeProtocol
{
    public const string PipeName = "BatteryMonitor.v1";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Remaining time in minutes while discharging, else null. = RemainingMwh / |RateMw| x 60.</summary>
    public static double? TimeLeftMinutes(bool onAc, int? rateMw, int? remainingMwh)
    {
        if (onAc || rateMw is not int rate || rate >= 0 || remainingMwh is not int rem || rem < 0)
            return null;
        return (double)rem / Math.Abs(rate) * 60.0;
    }
}

/// <summary>
/// Request. Op is status, top, kill, suspend, resume, alerts, battery_series, statement,
/// processes_now, sleep_sessions, rules_get, rules_set (which carries Rules), health, charging (Days 7 or 30),
/// screen_state (ScreenOn), screen_split, startup_list (UserItems from the tray), startup_set (Id, Enabled or ChangeId, Name,
/// PerDayMwh), startup_record (Change, or ChangeId to mark one undone), startup_changes, reports_list, report_get (Path),
/// export_battery or export_apps (FromUtc, ToUtc), sensors (CPU temperature, power, clocks now),
/// sensor_series (FromUtc, ToUtc, MaxPoints), storage, disk_live, space_get, space_scan (Path: a drive or "cancel").
/// </summary>
public sealed record PipeRequest(string Op, int? N = null, int? Pid = null, DateTime? SinceUtc = null,
    DateTime? FromUtc = null, DateTime? ToUtc = null, int? MaxPoints = null, RulesConfig? Rules = null,
    int? Days = null, bool? ScreenOn = null, string? Id = null, bool? Enabled = null, long? ChangeId = null,
    string? Name = null, double? PerDayMwh = null, List<StartupItemRaw>? UserItems = null, StartupChangeDto? Change = null,
    string? Path = null);

public sealed record StatusDto(
    int Percent, bool OnAc, int? RateMw, int? RemainingMwh, int? FullMwh,
    double? TimeLeftMinutes, DateTime UpdatedUtc, List<WhatIfDto>? WhatIf = null, LiveSpeedDto? Speed = null);

/// <summary>PowerMw is an ESTIMATE: the process's share of the current battery rate.</summary>
public sealed record TopProcessDto(
    int Pid, string Name, string? Path, double CpuPercent, double PowerMw, string? ServiceNames);

public sealed record TopDto(List<TopProcessDto> Processes);

public sealed record ActionResultDto(bool Ok, string Message);

public sealed record AlertDto(DateTime Utc, string Kind, int Pid, string Name, string Message);

/// <summary>One downsampled battery point.</summary>
public sealed record BatteryPoint(DateTime Utc, int Percent, int? RateMw, bool OnAc);

/// <summary>Points are arrays: [utc ISO string, percent, rateMw or null, onAc].</summary>
public sealed record BatterySeriesDto(List<object?[]> Points);

/// <summary>One PID inside an app. EnergyMwh is an ESTIMATE.</summary>
public sealed record ChildDto(int Pid, string Name, string? Path, string? ServiceNames,
    double EnergyMwh, double CpuSeconds, double RuntimeSeconds, double ChipMwh = 0);

/// <summary>One app, grouped by exe name. EnergyMwh is an ESTIMATE and equals the sum of its children.</summary>
public sealed record AppDto(string Key, string Name, string? Path, double EnergyMwh,
    double RuntimeSeconds, double CpuSeconds, List<ChildDto> Children, double ChipMwh = 0);

/// <summary>
/// Energy statement for a span. DrainedMwh is measured at the battery (awake, on battery).
/// BaselineMwh is the screen/idle share not given to any process. UnattributedMwh is what
/// is left of DrainedMwh after apps and baseline (intervals where no process used CPU).
/// SleptMwh is energy lost during sleep sessions; ChargedMwh is energy added while charging.
/// </summary>
public sealed record StatementDto(DateTime FromUtc, DateTime ToUtc, double DrainedMwh, double ChargedMwh,
    double SleptMwh, double BaselineMwh, double UnattributedMwh, List<AppDto> Apps,
    double RecordedSeconds = 0, double PeriodSeconds = 0);

/// <summary>A sleep/resume pair. PercentLost may be negative if the laptop gained charge while asleep.</summary>
public sealed record SleepSessionDto(DateTime SleepUtc, DateTime ResumeUtc, double DurationSeconds,
    int PercentAtSleep, int PercentAtResume, int PercentLost, string? Detail);

/// <summary>One process in the live list, with tags. PowerMw is an ESTIMATE.</summary>
public sealed record ProcessNowDto(int Pid, int ParentPid, string Name, string DisplayName, string? Path,
    double CpuPercent, long WorkingSetBytes, double PowerMw, string? ServiceNames,
    bool App, bool Background, bool Service, bool Elevated, bool Hidden, double ChipMw = 0);

public sealed record ProcessesNowDto(List<ProcessNowDto> Processes, DateTime UpdatedUtc);

/// <summary>One process the battery saver has suspended.</summary>
public sealed record SuspendedDto(int Pid, string Name);

/// <summary>Battery saver state: active while it holds suspended processes or a changed power mode.</summary>
public sealed record SaverStateDto(bool Active, List<SuspendedDto> Suspended, bool PowerModeChanged);

/// <summary>Reply to rules_get: the rules, the saver state and the read-only built-in protected names.</summary>
public sealed record RulesGetDto(RulesConfig Config, SaverStateDto Saver, List<string> BuiltInProtected);

/// <summary>Reply to rules_set. When Ok is false nothing was saved and Errors say why, per field.</summary>
public sealed record RulesSetDto(bool Ok, List<RulesError> Errors, RulesConfig Config);

/// <summary>Client for the service pipe. Returns null (or a failed ActionResultDto) when the service is not running.</summary>
public sealed class PipeClient
{
    public const int ConnectTimeoutMs = 2000;
    private readonly string _pipeName;

    public PipeClient(string pipeName = PipeProtocol.PipeName) => _pipeName = pipeName;

    public Task<StatusDto?> StatusAsync(CancellationToken ct = default) =>
        CallAsync<StatusDto>(new PipeRequest("status"), ct);

    public Task<TopDto?> TopAsync(int n = 5, CancellationToken ct = default) =>
        CallAsync<TopDto>(new PipeRequest("top", N: n), ct);

    /// <param name="name">The program the user saw for this PID: the service refuses if the PID now belongs to another one.</param>
    public Task<ActionResultDto> KillAsync(int pid, string? name = null, CancellationToken ct = default) => ActionAsync("kill", pid, name, ct);
    public Task<ActionResultDto> SuspendAsync(int pid, string? name = null, CancellationToken ct = default) => ActionAsync("suspend", pid, name, ct);
    public Task<ActionResultDto> ResumeAsync(int pid, string? name = null, CancellationToken ct = default) => ActionAsync("resume", pid, name, ct);

    public Task<List<AlertDto>?> AlertsAsync(DateTime sinceUtc, CancellationToken ct = default) =>
        CallAsync<List<AlertDto>>(new PipeRequest("alerts", SinceUtc: sinceUtc), ct);

    public Task<BatterySeriesDto?> BatterySeriesAsync(DateTime fromUtc, DateTime toUtc, int maxPoints, CancellationToken ct = default) =>
        CallAsync<BatterySeriesDto>(new PipeRequest("battery_series", FromUtc: fromUtc, ToUtc: toUtc, MaxPoints: maxPoints), ct);

    public Task<StatementDto?> StatementAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        CallAsync<StatementDto>(new PipeRequest("statement", FromUtc: fromUtc, ToUtc: toUtc), ct);

    public Task<ProcessesNowDto?> ProcessesNowAsync(CancellationToken ct = default) =>
        CallAsync<ProcessesNowDto>(new PipeRequest("processes_now"), ct);

    public Task<List<SleepSessionDto>?> SleepSessionsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        CallAsync<List<SleepSessionDto>>(new PipeRequest("sleep_sessions", FromUtc: fromUtc, ToUtc: toUtc), ct);

    public Task<RulesGetDto?> RulesGetAsync(CancellationToken ct = default) =>
        CallAsync<RulesGetDto>(new PipeRequest("rules_get"), ct);

    public Task<RulesSetDto?> RulesSetAsync(RulesConfig rules, CancellationToken ct = default) =>
        CallAsync<RulesSetDto>(new PipeRequest("rules_set", Rules: rules), ct);

    public Task<HealthDto?> HealthAsync(CancellationToken ct = default) =>
        CallAsync<HealthDto>(new PipeRequest("health"), ct);

    public Task<ChargingDto?> ChargingAsync(int days, CancellationToken ct = default) =>
        CallAsync<ChargingDto>(new PipeRequest("charging", Days: days), ct);

    public Task<ScreenSplitDto?> ScreenSplitAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        CallAsync<ScreenSplitDto>(new PipeRequest("screen_split", FromUtc: fromUtc, ToUtc: toUtc), ct);

    /// <summary>Tells the service whether the display is on. False when the service did not take it.</summary>
    public async Task<bool> ScreenStateAsync(bool on, CancellationToken ct = default) =>
        (await CallAsync<ActionResultDto>(new PipeRequest("screen_state", ScreenOn: on), ct).ConfigureAwait(false))?.Ok == true;

    public Task<StartupSetDto?> StartupRecordAsync(StartupChangeDto? change, long? changeId, CancellationToken ct = default) =>
        CallAsync<StartupSetDto>(new PipeRequest("startup_record", Change: change, ChangeId: changeId), ct);

    public Task<List<StartupChangeDto>?> StartupChangesAsync(CancellationToken ct = default) =>
        CallAsync<List<StartupChangeDto>>(new PipeRequest("startup_changes"), ct);

    public Task<ExportDto?> ExportAsync(string op, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        CallAsync<ExportDto>(new PipeRequest(op, FromUtc: fromUtc, ToUtc: toUtc), ct);

    /// <summary>Sends a request and returns the raw JSON response line, or null when the service is not running.</summary>
    public Task<string?> CallRawAsync(PipeRequest req, CancellationToken ct = default) => RawAsync(req, ct);

    private async Task<ActionResultDto> ActionAsync(string op, int pid, string? name, CancellationToken ct) =>
        await CallAsync<ActionResultDto>(new PipeRequest(op, Pid: pid, Name: name), ct).ConfigureAwait(false)
        ?? new ActionResultDto(false, "Battery Monitor service is not running.");

    private async Task<T?> CallAsync<T>(PipeRequest req, CancellationToken ct) where T : class
    {
        var line = await RawAsync(req, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line)) return null;
        try { return JsonSerializer.Deserialize<T>(line, PipeProtocol.Json); }
        catch (JsonException) { return null; }
    }

    private async Task<string?> RawAsync(PipeRequest req, CancellationToken ct)
    {
        try
        {
            // Identification only: the service needs to know who is calling, never to act as the caller.
            await using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(ConnectTimeoutMs, ct).ConfigureAwait(false);
            // Another process may have taken the pipe name before the service started: talk only to the real service.
            if (!ProcessOwner.IsTrustedServer(pipe)) return null;

            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(req, PipeProtocol.Json) + "\n");
            await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(line) ? null : line;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException
                                      or JsonException or OperationCanceledException)
        {
            return null;
        }
    }
}
