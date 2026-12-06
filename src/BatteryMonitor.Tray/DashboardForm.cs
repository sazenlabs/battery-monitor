using System.Text.Json;
using BatteryMonitor.Shared;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BatteryMonitor.Tray;

/// <summary>
/// The dashboard window: WebView2 showing wwwroot from the virtual host https://app.batterymonitor/.
/// JS sends {id, op, args} with chrome.webview.postMessage; this class forwards to the service pipe
/// and posts {id, ok, data | error} back. The tray never opens SQLite itself.
/// </summary>
internal sealed class DashboardForm : Form
{
    public const string Host = "app.batterymonitor";
    public const string Origin = "https://" + Host + "/";

    private readonly PipeClient _client;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly SystemStats _sys = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WebView2 Web => _web;

    /// <summary>Completes once the page has loaded (or failed to).</summary>
    public Task Ready => _ready.Task;

    /// <summary>The app icon (battery on a green tile) for the window and taskbar; falls back to Windows' generic one.</summary>
    private readonly Icon? _ownIcon; // disposed with the form; the shared system icon never is

    private static Icon? LoadAppIcon()
    {
        using var st = typeof(DashboardForm).Assembly.GetManifestResourceStream("BatteryMonitor.Tray.app.ico");
        return st is null ? null : new Icon(st);
    }

    public DashboardForm(PipeClient client, bool screenshotMode = false)
    {
        _client = client;
        Text = "Battery Monitor";
        MinimumSize = new Size(1024, 700);
        _ownIcon = LoadAppIcon();
        Icon = _ownIcon ?? SystemIcons.Application;
        // Minimized, the page is told it is hidden (document.hidden), so its refresh timers stop and cost no battery.
        Resize += (_, _) => _web.Visible = WindowState != FormWindowState.Minimized;
        BackColor = Color.FromArgb(0xf6, 0xf4, 0xef);
        Controls.Add(_web);

        if (screenshotMode)
        {
            MinimumSize = new Size(400, 400);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(0, 0);
        }
        else
        {
            var saved = DashboardSettings.Load();
            StartPosition = FormStartPosition.CenterScreen;
            Size = DashboardSettings.Exists
                ? new Size(Math.Max(saved.Width, 1024), Math.Max(saved.Height, 700))
                : DefaultWindowSize(Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080));
            if (saved.Maximized) WindowState = FormWindowState.Maximized;
            FormClosing += (_, _) => DashboardSettings.Save(this);
        }
    }

    /// <summary>First run: about 85% of the working area, at least 1280 x 820 when the screen has room, never larger than the screen.</summary>
    internal static Size DefaultWindowSize(Rectangle work) => new(
        Math.Min(work.Width, Math.Max((int)(work.Width * 0.85), 1280)),
        Math.Min(work.Height, Math.Max((int)(work.Height * 0.85), 820)));

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BatteryMonitor", "WebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Auto;

            var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            core.SetVirtualHostNameToFolderMapping(Host, wwwroot, CoreWebView2HostResourceAccessKind.Allow);

            core.NavigationStarting += (_, a) =>
            {
                if (!a.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) a.Cancel = true;
            };
            core.NewWindowRequested += (_, a) => a.Handled = true;
            core.WebMessageReceived += OnMessage;
            core.NavigationCompleted += (_, _) => _ready.TrySetResult();

            core.Navigate(Origin + "index.html");
        }
        catch (Exception ex)
        {
            _ready.TrySetResult();
            Console.Error.WriteLine("WebView2 failed: " + ex);
            MessageBox.Show("The dashboard could not start. Is the Microsoft Edge WebView2 Runtime installed?\n\n" + ex.Message,
                "Battery Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
        int id = 0;
        string reply;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            var op = root.GetProperty("op").GetString() ?? "";
            var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
            reply = await HandleAsync(id, op, args);
        }
        catch (Exception ex)
        {
            reply = Error(id, ex.Message);
        }

        try
        {
            if (!IsDisposed && _web.CoreWebView2 is { } core) core.PostWebMessageAsJson(reply);
        }
        catch (ObjectDisposedException) { }
    }

    private async Task<string> HandleAsync(int id, string op, JsonElement args)
    {
        switch (op)
        {
            case "status":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("status")));
            case "alerts":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("alerts", SinceUtc: Date(args, "sinceUtc"))));
            case "battery_series":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("battery_series",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"), MaxPoints: Int(args, "maxPoints"))));
            case "statement":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("statement",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"))));
            case "sensors":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("sensors")));
            case "sensor_series":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("sensor_series",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"), MaxPoints: Int(args, "maxPoints"))));
            case "storage":
            case "disk_live":
            case "space_get":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest(op)));
            case "storage_series":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("storage_series",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"), MaxPoints: Int(args, "maxPoints"))));
            case "storage_statement":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("storage_statement",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"), Path: Str(args, "drive"))));
            case "space_scan":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("space_scan", Path: Str(args, "path"))));
            case "open_path":
            {
                // Opens File Explorer with the item selected. Only an existing local file or folder; nothing else is run.
                var p = Str(args, "path");
                bool ok = p is not null && Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\", StringComparison.Ordinal) && !p.Contains('"')
                    && (File.Exists(p) || Directory.Exists(p));
                if (!ok) return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(false, "That file or folder is no longer there."), PipeProtocol.Json));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{p}\"") { UseShellExecute = false })?.Dispose();
                return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(true, "Opened."), PipeProtocol.Json));
            }
            case "open_pawnio":
            {
                // Only ever the official PawnIO site; the page cannot pass a URL.
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Sensors.PawnIoUrl) { UseShellExecute = true })?.Dispose();
                    return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(true, "Opened."), PipeProtocol.Json));
                }
                catch (Exception ex) { return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(false, ex.Message), PipeProtocol.Json)); }
            }
            case "sleep_sessions":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("sleep_sessions",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"))));
            case "health":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("health")));
            case "charging":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("charging", Days: Int(args, "days"))));
            case "screen_split":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("screen_split",
                    FromUtc: Date(args, "fromUtc"), ToUtc: Date(args, "toUtc"))));
            case "rules_get":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("rules_get")));
            case "rules_set":
            {
                if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("rules", out var r) || r.ValueKind != JsonValueKind.Object)
                    return Error(id, "Missing rules.");
                var rules = r.Deserialize<RulesConfig>(PipeProtocol.Json);
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("rules_set", Rules: rules)));
            }
            case "processes_now":
            {
                var now = await _client.ProcessesNowAsync();
                if (now is null) return Wrap(id, null);
                var tagged = ProcessTags.Apply(now, WindowProbe.WindowPids());
                return Wrap(id, JsonSerializer.Serialize(tagged, PipeProtocol.Json));
            }
            case "startup_list":
            {
                // HKCU and the user's Startup folder are only visible from this (the signed-in user's) process.
                var user = await Task.Run(() => new SystemStartupSource().EnumerateUser());
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("startup_list", UserItems: user)));
            }
            case "startup_changes":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("startup_changes")));
            case "startup_set":
                return Wrap(id, await StartupSetAsync(args));
            case "reports_list":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("reports_list")));
            case "report_get":
                return Wrap(id, await _client.CallRawAsync(new PipeRequest("report_get", Path: Str(args, "path"))));
            case "open_report":
            {
                var (ok, msg) = ReportOpener.Open(Str(args, "path"));
                return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(ok, msg), PipeProtocol.Json));
            }
            case "system_now":
            {
                // Counters keep their previous reading, so reads are serialized.
                var now = await Task.Run(() => { lock (_sys) return _sys.Read(); });
                return Wrap(id, JsonSerializer.Serialize(now, PipeProtocol.Json));
            }
            case "open_tool":
            {
                var (ok, msg) = SystemStats.OpenTool(Str(args, "tool"));
                return Wrap(id, JsonSerializer.Serialize(new ActionResultDto(ok, msg), PipeProtocol.Json));
            }
            case "pick_program":
            {
                // Browse for a program that isn't running or in the recent list; only its file name is used.
                using var dlg = new OpenFileDialog
                {
                    Title = "Choose a program to protect",
                    Filter = "Programs (*.exe)|*.exe",
                    CheckFileExists = true,
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) return Wrap(id, "{\"cancelled\":true}");
                var file = Path.GetFileName(dlg.FileName);
                return Wrap(id, JsonSerializer.Serialize(new { cancelled = false, name = file, display = DisplayNames.Resolve(dlg.FileName, file) }, PipeProtocol.Json));
            }
            case "export_csv":
                return Wrap(id, await ExportCsvAsync(args));
            case "kill":
            case "suspend":
            case "resume":
                if (Int(args, "pid") is not int pid) return Error(id, "Missing pid.");
                return Wrap(id, await _client.CallRawAsync(new PipeRequest(op, Pid: pid, Name: Str(args, "name"))));
            default:
                return Error(id, "Unknown op " + op);
        }
    }

    private static readonly StartupManager UserStartup =
        new(new RegistryStartup(), new ScServiceConfig(), new ComTaskConfig(), handlesUser: true);

    /// <summary>
    /// Turns a startup item off or on, or undoes a recorded change. Items in the signed-in user's context (HKCU, the user's
    /// Startup folder) are changed here and reported to the service for the change history; everything else goes to the service.
    /// </summary>
    private async Task<string?> StartupSetAsync(JsonElement args)
    {
        long? changeId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("changeId", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt64() : null;
        var itemId = Str(args, "id");
        bool? enabled = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("enabled", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : null;
        var name = Str(args, "name");
        double? perDay = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("perDayMwh", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;

        if (changeId is long cid)
        {
            var changes = await _client.StartupChangesAsync();
            var change = changes?.FirstOrDefault(x => x.Id == cid);
            if (change is null || !StartupId.IsUserScope(change.ItemId))
                return await _client.CallRawAsync(new PipeRequest("startup_set", ChangeId: cid));
            if (change.UndoneUtc is not null) return Ser(new StartupSetDto(false, "That change was already undone.", null));
            var r = UserStartup.Restore(change);
            if (r.Ok) await _client.StartupRecordAsync(null, cid);
            return Ser(new StartupSetDto(r.Ok, r.Message, null));
        }

        if (string.IsNullOrEmpty(itemId) || enabled is not bool enable) return Ser(new StartupSetDto(false, "Missing id or enabled.", null));
        if (!StartupId.IsUserScope(itemId))
            return await _client.CallRawAsync(new PipeRequest("startup_set", Id: itemId, Enabled: enable, Name: name, PerDayMwh: perDay));

        var (res, ch) = UserStartup.SetEnabled(itemId, enable, name, perDay);
        if (ch is null) return Ser(new StartupSetDto(res.Ok, res.Message, null));
        var rec = await _client.StartupRecordAsync(ch, null);
        return Ser(new StartupSetDto(true, rec is null ? res.Message + " (Not added to the change history: the service is not running.)" : res.Message, rec?.Change ?? ch));
    }

    /// <summary>Fetches rows over the pipe, asks where to save, and writes an RFC 4180 CSV. The service never writes the file.</summary>
    private async Task<string?> ExportCsvAsync(JsonElement args)
    {
        var kind = Str(args, "kind");
        if (kind is not ("battery" or "apps")) return Ser(new ActionResultDto(false, "Unknown export."));
        var to = Date(args, "toUtc") ?? DateTime.UtcNow;
        var from = Date(args, "fromUtc") ?? to.AddDays(-7);
        var data = await _client.ExportAsync(kind == "battery" ? "export_battery" : "export_apps", from, to);
        if (data is null) return null;
        if (data.Rows.Count == 0) return Ser(new ActionResultDto(false, "There is nothing to export for that period."));

        using var dlg = new SaveFileDialog
        {
            Title = kind == "battery" ? "Export battery samples" : "Export energy by app",
            Filter = "CSV file (*.csv)|*.csv",
            DefaultExt = "csv",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"{(kind == "battery" ? "battery-samples" : "energy-by-app")}-{DateTime.Now:yyyy-MM-dd}.csv",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return Ser(new ActionResultDto(true, "Export cancelled."));
        var text = Csv.Build(data.Columns, data.Rows);
        await File.WriteAllTextAsync(dlg.FileName, text, new System.Text.UTF8Encoding(true));
        return Ser(new ActionResultDto(true, $"Saved {data.Rows.Count:N0} rows to {dlg.FileName}."));
    }

    private static string Ser<T>(T v) => JsonSerializer.Serialize(v, PipeProtocol.Json);

    private static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTime? Date(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetDateTime().ToUniversalTime() : null;

    private static int? Int(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32() : null;

    /// <summary>A null raw reply means the pipe did not answer: the service is not running.</summary>
    private static string Wrap(int id, string? raw) =>
        raw is null ? Error(id, "service_unavailable") : $"{{\"id\":{id},\"ok\":true,\"data\":{raw}}}";

    private static string Error(int id, string message) =>
        $"{{\"id\":{id},\"ok\":false,\"error\":{JsonSerializer.Serialize(message)}}}";

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _web.Dispose(); lock (_sys) _sys.Dispose(); _ownIcon?.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>Remembers the dashboard window size between runs.</summary>
internal sealed class DashboardSettings
{
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 820;
    public bool Maximized { get; set; }

    public static bool Exists => File.Exists(FilePath);

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryMonitor", "dashboard.json");

    public static DashboardSettings Load()
    {
        try { return JsonSerializer.Deserialize<DashboardSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public static void Save(Form form)
    {
        try
        {
            var size = form.WindowState == FormWindowState.Normal ? form.Size : form.RestoreBounds.Size;
            var s = new DashboardSettings
            {
                Width = size.Width, Height = size.Height, Maximized = form.WindowState == FormWindowState.Maximized
            };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s));
        }
        catch { /* best effort */ }
    }
}
