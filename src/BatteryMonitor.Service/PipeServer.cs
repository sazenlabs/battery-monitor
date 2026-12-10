using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace BatteryMonitor.Service;

/// <summary>Serves the JSON-line pipe API with a small bounded number of concurrent clients.</summary>
public sealed class PipeServer : BackgroundService
{
    public const int Workers = 8;

    /// <summary>Longest request line accepted. The largest real one (startup_list with the user's items) is a few KB.</summary>
    public const int MaxRequestBytes = 1024 * 1024;

    private readonly LiveState _state;
    private readonly Db _db;
    private readonly ILogger<PipeServer> _log;
    private readonly string _pipeName;
    private readonly RulesStore? _rules;
    private readonly BatterySaver? _saver;
    private readonly StartupService? _startup;
    private readonly WeeklyReportService? _reports;
    private readonly Func<BatterySample> _readBattery;
    private readonly HardwareSensors? _sensors;
    private readonly StorageHealth? _storage;
    private readonly DiskTrace? _disk;
    private readonly SpaceScanner? _space;

    public PipeServer(LiveState state, Db db, IConfiguration config, ILogger<PipeServer> log,
        RulesStore? rules = null, BatterySaver? saver = null, StartupService? startup = null, WeeklyReportService? reports = null,
        Func<BatterySample>? readBattery = null, HardwareSensors? sensors = null,
        StorageHealth? storage = null, DiskTrace? disk = null, SpaceScanner? space = null)
    {
        _readBattery = readBattery ?? BatteryReader.Read;
        _sensors = sensors;
        _storage = storage;
        _disk = disk;
        _space = space;
        _state = state;
        _db = db;
        _log = log;
        _rules = rules;
        _saver = saver;
        _startup = startup;
        _reports = reports;
        _pipeName = config["PipeName"] is { Length: > 0 } n ? n : PipeProtocol.PipeName;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("Pipe server listening on {Pipe}", _pipeName);
        var tasks = Enumerable.Range(0, Workers).Select(_ => Task.Run(() => WorkerAsync(stoppingToken), stoppingToken));
        return Task.WhenAll(tasks);
    }

    private async Task WorkerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await ServeAsync(pipe, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Pipe client failed"); // Debug: a misbehaving local client must not flood the Event Log
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private NamedPipeServerStream CreatePipe()
    {
        if (WindowsServiceHelpers.IsWindowsService())
        {
            // The service runs as LocalSystem; let any signed-in user's tray talk to it.
            var security = new PipeSecurity();
            // No remote clients: explicit deny for the Network SID beats the allow below.
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, Workers,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        }
        return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, Workers,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        string? line;
        using (var reading = Limit(ct))
            line = await ReadLineAsync(pipe, MaxRequestBytes, reading.Token).ConfigureAwait(false);
        // Impersonation only works after the first read, so the caller is identified here.
        var response = line is null ? Ser(new ActionResultDto(false, "Request too large.")) : Handle(line, CallerGather.Of(pipe));
        // The write gets its own time limit: working out the answer must not use it up, or a slow request gets no reply.
        using (var writing = Limit(ct))
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), writing.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writing.Token).ConfigureAwait(false);
        }
        await DrainAsync(pipe, DrainTimeout, ct).ConfigureAwait(false);
    }

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(TimeSpan.FromSeconds(5));
        return source;
    }

    /// <summary>How long the client gets to read the reply and close its end.</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits until the client has read the reply and closed its end, at most <paramref name="limit"/>. Disconnecting
    /// earlier would discard a reply the client has not read yet. WaitForPipeDrain cannot be cancelled, so a client that
    /// never read would hold this worker for ever; a cancellable read that ends when the client closes is used instead.
    /// </summary>
    internal static async Task DrainAsync(Stream pipe, TimeSpan limit, CancellationToken ct)
    {
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drain.CancelAfter(limit);
        try
        {
            var one = new byte[1];
            while (await pipe.ReadAsync(one, drain.Token).ConfigureAwait(false) > 0) { } // anything more is ignored
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (IOException) { } // the client closed: the reply was read
    }

    /// <summary>Reads one UTF-8 line (without the newline). Null when it is longer than <paramref name="max"/> bytes.</summary>
    internal static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        var buf = new MemoryStream();
        var one = new byte[4096];
        while (true)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) break;
            int nl = Array.IndexOf(one, (byte)'\n', 0, n);
            buf.Write(one, 0, nl >= 0 ? nl : n);
            if (buf.Length > max) return null;
            if (nl >= 0) break;
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length).TrimEnd('\r');
    }

    /// <summary>Owner SID of a process; replaceable in tests.</summary>
    internal Func<int, string?> OwnerOf { get; set; } = CallerGather.OwnerSid;

    /// <summary>Integrity RID of a process; replaceable in tests.</summary>
    internal Func<int, int?> IntegrityOfPid { get; set; } = ProcessOwner.IntegrityOf;

    /// <summary>Name of a running process, null when it has ended; replaceable in tests.</summary>
    internal Func<int, string?> NameOfPid { get; set; } = ProcessControl.NameOf;

    /// <summary>Health from the battery report, plus the app's own measured capacity (raw samples, 14 days) and a
    /// warning when the report's figure has stopped changing.</summary>
    private HealthDto Health()
    {
        var rows = _db.HealthRows();
        var h = HealthSummary.Build(rows, _db.GetMeta(HealthSummary.MetaKey), _db.GetMeta(HealthSummary.ErrorKey));
        if (!h.HasData) return h;
        var now = DateTime.UtcNow;
        var samples = _db.ChargeRows(now.AddDays(-14), now).Select(r => new DischargeSample(r.Utc, r.Pct, r.OnAc, r.RateMw)).ToList();
        return h with { Measured = MeasuredHealth.Estimate(samples, h.Current!.DesignMwh), StaleGauge = MeasuredHealth.Stale(rows) };
    }

    /// <summary>Handles a request from a fully trusted in-process caller (tests).</summary>
    public string Handle(string? line) => Handle(line, CallerInfo.Internal);

    /// <summary>Turns one request line into one response line. Never throws.</summary>
    public string Handle(string? line, CallerInfo caller)
    {
        try
        {
            var req = string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<PipeRequest>(line, PipeProtocol.Json);
            if (req is null) return Ser(new ActionResultDto(false, "Empty or invalid request."));

            var op = req.Op?.ToLowerInvariant();
            string? owner = null;
            int? integrity = null;
            if (op is not null && PipeAuthorization.ProcessOps.Contains(op) && req.Pid is int target)
            {
                // The protected list applies to everyone, so it is answered before the ownership check.
                var name = NameOfPid(target);
                if (ProcessControl.ProtectedReason(target, name) is { } why)
                    return Ser(new ActionResultDto(false, why));
                // A process that has already exited has no owner to read; say so instead of "not yours".
                if (name is null)
                    return Ser(new ActionResultDto(false, $"PID {target} has already ended."));
                // The client may say which program it meant: a PID reused since the user confirmed is refused.
                if (!string.IsNullOrEmpty(req.Name) && !string.Equals(ProcessControl.NormalizeName(name), ProcessControl.NormalizeName(req.Name), StringComparison.OrdinalIgnoreCase))
                    return Ser(new ActionResultDto(false, $"PID {target} is now a different program ({name}), so nothing was done."));
                if (!caller.IsElevatedAdmin) { owner = OwnerOf(target); integrity = IntegrityOfPid(target); }
            }
            var (allowed, error) = PipeAuthorization.Decide(op, caller, owner, integrity);
            if (!allowed)
            {
                // Debug, not Warning: any local user could otherwise flood the Event Log with denied requests.
                _log.LogDebug("Pipe op {Op} denied for {Sid}: {Error}", op, caller.Sid, error);
                return op == "rules_set" && _rules is not null
                    ? Ser(new RulesSetDto(false, new List<RulesError> { new("", error!) }, _rules.Get()))
                    : Ser(new ActionResultDto(false, error!));
            }

            switch (op)
            {
                case "status": return Ser(_state.Status());
                case "top": return Ser(_state.Top(req.N ?? 5));
                case "kill": return WithPid(req, ProcessControl.Kill);
                case "suspend": return WithPid(req, ProcessControl.Suspend);
                case "resume": return WithPid(req, ProcessControl.Resume);
                case "battery_series": return Ser(BatterySeries(req));
                case "statement": return Ser(_db.Statement(From(req), To(req), DisplayNames.Resolve));
                case "processes_now": return Ser(_state.ProcessesNow());
                case "sleep_sessions": return Ser(_db.SleepSessions(From(req), To(req)));
                case "alerts": return Ser(_db.AlertsSince(req.SinceUtc ?? DateTime.UtcNow.AddHours(-1)));
                case "rules_get": return RulesGet();
                case "rules_set": return RulesSet(req, caller);
                case "health": return Ser(Health());
                case "charging": return Ser(Charging(req));
                case "screen_state": return ScreenState(req);
                case "screen_split": return Ser(_db.ScreenSplit(From(req), To(req)));
                case "startup_list": return _startup is null ? Unavailable() : Ser(_startup.List(req.UserItems));
                case "startup_set": return _startup is null ? Unavailable() : Ser(_startup.Set(req));
                case "startup_record": return _startup is null ? Unavailable() : Ser(_startup.Record(req));
                case "startup_changes": return _startup is null ? Unavailable() : Ser(_startup.Changes());
                case "reports_list": return _reports is null ? Unavailable() : Ser(_reports.ListWithLatest());
                case "report_get": return _reports is null ? Unavailable() : Ser(_reports.Get(req.Path));
                case "export_battery": return Ser(ExportBattery(req));
                case "export_apps": return Ser(ExportApps(req));
                case "sensors": return _sensors is null ? Unavailable() : Ser(_sensors.Read());
                case "sensor_series": return Ser(SensorSeries(req));
                case "storage": return _storage is null ? Unavailable() : Ser(_storage.Read());
                case "disk_live": return _disk is null ? Unavailable() : Ser(Private(caller, _disk.Snapshot()));
                case "space_get": return _space is null ? Unavailable() : Ser(Private(caller, _space.Get()));
                case "space_scan": return _space is null ? Unavailable() : Ser(_space.Start(req.Path));
                case "storage_series": return Ser(_db.StorageSeries(From(req), To(req), Points(req, 700)));
                case "storage_statement": return Ser(Private(caller, _db.StorageStatement(From(req), To(req), req.Path, DisplayNames.Resolve)));
                default: return Ser(new ActionResultDto(false, $"Unknown op {req.Op}."));
            }
        }
        catch (Exception ex)
        {
            return Ser(new ActionResultDto(false, $"Request failed: {ex.Message}"));
        }
    }

    // Names inside other users' profile folders are left out unless the caller is an elevated administrator.
    private static SpaceDto Private(CallerInfo c, SpaceDto d) => PathPrivacy.For(c) is { } p ? p.Filter(d) : d;
    private static DiskLiveDto Private(CallerInfo c, DiskLiveDto d) => PathPrivacy.For(c) is { } p ? p.Filter(d) : d;
    private static StorageStatementDto Private(CallerInfo c, StorageStatementDto d) => PathPrivacy.For(c) is { } p ? p.Filter(d) : d;

    /// <summary>Points asked for, kept between 2 and 2000.</summary>
    private static int Points(PipeRequest req, int fallback) => Math.Clamp(req.MaxPoints ?? fallback, 2, 2000);

    private static string Unavailable() => Ser(new ActionResultDto(false, "Not available."));

    private static string LocalText(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local)
            .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    private ExportDto ExportBattery(PipeRequest req)
    {
        var rows = _db.ExportBattery(From7(req), To(req)).Select(r => new object?[]
        {
            r.Utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), LocalText(r.Utc), r.Percent, r.OnAc ? 1 : 0,
            r.RateMw, r.RemainingMwh, r.FullMwh,
        }).ToList();
        return new ExportDto(["utc", "local_time", "percent", "on_ac", "rate_mw", "remaining_mwh", "full_mwh"], rows);
    }

    private ExportDto ExportApps(PipeRequest req)
    {
        var rows = _db.ExportApps(Db.FloorHour(From7(req)), To(req)).Select(a => new object?[]
        {
            LocalText(a.HourUtc), a.App, Math.Round(a.EnergyMwh, 3), "estimate",
        }).ToList();
        return new ExportDto(["hour_local", "app", "energy_mwh", "estimate"], rows);
    }

    /// <summary>Exports default to the last 7 days.</summary>
    private static DateTime From7(PipeRequest req) => req.FromUtc ?? To(req).AddDays(-7);

    private ChargingDto Charging(PipeRequest req)
    {
        int days = req.Days is int d && d > 7 ? 30 : 7;
        var now = DateTime.UtcNow;
        var from = now.AddDays(-days);
        return ChargingAnalyzer.Analyze(_db.ChargeRows(from, now.AddMinutes(1)), _db.Hours(Db.FloorHour(from)), now, days);
    }

    private string ScreenState(PipeRequest req)
    {
        if (req.ScreenOn is not bool on) return Ser(new ActionResultDto(false, "Missing screenOn."));
        // Read the battery now: the live state holds the last 30 s sample, which is stale around sleep and wake.
        int pct;
        try { pct = _readBattery().Percent; } catch { pct = -1; }
        if (pct < 0) pct = _state.Battery?.Percent ?? 0;
        bool stored = _db.RecordScreen(DateTime.UtcNow, on, pct);
        return Ser(new ActionResultDto(true, stored ? (on ? "Screen on recorded." : "Screen off recorded.") : "No change."));
    }

    private string RulesGet()
    {
        if (_rules is null) return Ser(new ActionResultDto(false, "Rules are not available."));
        var saver = _saver?.State() ?? new SaverStateDto(false, new List<SuspendedDto>(), false);
        return Ser(new RulesGetDto(_rules.Get(), saver, ProcessControl.BuiltInProtected.ToList()));
    }

    private string RulesSet(PipeRequest req, CallerInfo caller)
    {
        if (_rules is null) return Ser(new ActionResultDto(false, "Rules are not available."));
        if (req.Rules is null) return Ser(new RulesSetDto(false, new List<RulesError> { new("", "No rules were sent.") }, _rules.Get()));
        // Whose processes the rules may act on comes from who saved them, never from the request.
        req.Rules.ActsForAnyone = caller.IsElevatedAdmin;
        req.Rules.ActsForSid = caller.IsElevatedAdmin ? null : caller.Sid;
        req.Rules.ActsForIntegrity = caller.IsElevatedAdmin ? null : caller.IntegrityRid;
        var (ok, errors, config) = _rules.Set(req.Rules);
        if (ok) _log.LogInformation("Rules updated over the pipe");
        return Ser(new RulesSetDto(ok, errors, config));
    }

    private static DateTime To(PipeRequest req) => req.ToUtc ?? DateTime.UtcNow;
    private static DateTime From(PipeRequest req) => req.FromUtc ?? To(req).AddDays(-1);

    private BatterySeriesDto BatterySeries(PipeRequest req)
    {
        var pts = _db.BatterySeries(From(req), To(req), Points(req, 600));
        return new BatterySeriesDto(pts
            .Select(p => new object?[] { p.Utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), p.Percent, p.RateMw, p.OnAc })
            .ToList());
    }

    private SensorSeriesDto SensorSeries(PipeRequest req)
    {
        var pts = _db.SensorSeries(From(req), To(req), Points(req, 600));
        return new SensorSeriesDto(pts
            .Select(p => new object?[] { p.Utc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), p.TempC, p.PackageW })
            .ToList());
    }

    private static string WithPid(PipeRequest req, Func<int, ActionResultDto> action) =>
        Ser(req.Pid is int pid ? action(pid) : new ActionResultDto(false, "Missing pid."));

    private static string Ser<T>(T value) => JsonSerializer.Serialize(value, PipeProtocol.Json);
}
