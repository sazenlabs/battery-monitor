using BatteryMonitor.Shared;

namespace BatteryMonitor.Tray;

/// <summary>Tray icon, tooltip, context menu and alert balloons. No main window.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private const int PollMs = 10_000;

    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = PollMs };
    private readonly PipeClient _client = new();
    private readonly ToolStripMenuItem _pauseItem = new("Pause alerts") { CheckOnClick = true };

    private DashboardForm? _dashboard;
    private string? _balloonReport; // report file of the balloon on screen, opened when it is clicked
    private StatusDto? _status;
    private TopDto? _top;
    private DateTime _alertsSince = DateTime.UtcNow;
    private Icon? _icon;
    private bool _refreshing;
    private ScreenWatcher? _screen;
    private bool _screenOn = true;
    private bool _screenDirty = true; // the service has not been told yet

    public TrayContext()
    {
        _tray = new NotifyIcon { ContextMenuStrip = _menu, Visible = true, Text = TrayText.ServiceDown };
        SetIcon(BatteryIcon.Create(-1, false, unknown: true));
        _menu.Opening += (_, _) => RebuildMenu();
        // A single left click opens the dashboard (right click keeps the menu), as most tray apps do.
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenDashboard(); };
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_balloonReport is { } path) ReportOpener.Open(path);
            _balloonReport = null;
        };
        _tray.BalloonTipClosed += (_, _) => _balloonReport = null;

        // The display state goes to the service as events; the service cannot get display notifications itself.
        try { _screen = new ScreenWatcher(on => { _screenOn = on; _screenDirty = true; _ = FlushScreenAsync(); }); }
        catch (Exception ex) { Console.Error.WriteLine("Screen watcher failed: " + ex.Message); }
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();
    }

    /// <summary>Opens the dashboard, or brings the one that is already open to the front.</summary>
    private void OpenDashboard()
    {
        if (_dashboard is { IsDisposed: false } open)
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Show();
            open.Activate();
            return;
        }
        _dashboard = new DashboardForm(_client);
        _dashboard.FormClosed += (_, _) => _dashboard = null;
        _dashboard.Show();
    }

    private void SetIcon(Icon icon)
    {
        _tray.Icon = icon;
        BatteryIcon.Destroy(_icon);
        _icon = icon;
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            _status = await _client.StatusAsync();
            _top = _status is null ? null : await _client.TopAsync(5);

            _tray.Text = TrayText.Tooltip(_status);
            SetIcon(_status is null
                ? BatteryIcon.Create(-1, false, unknown: true)
                : BatteryIcon.Create(_status.Percent, _status.OnAc, unknown: false));

            if (_status is not null)
            {
                var alerts = await _client.AlertsAsync(_alertsSince);
                if (alerts is { Count: > 0 })
                {
                    _alertsSince = alerts.Max(a => a.Utc);
                    if (!_pauseItem.Checked)
                        foreach (var a in alerts)
                        {
                            _balloonReport = a.Kind == "weekly" ? ReportPaths.PathFromMessage(a.Message) : null;
                            _tray.ShowBalloonTip(8000, TrayText.AlertTitle(a), a.Message,
                                TrayText.IsWarning(a.Kind) ? ToolTipIcon.Warning : ToolTipIcon.Info);
                        }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Refresh failed: " + ex.Message);
        }
        finally { _refreshing = false; }
        await FlushScreenAsync();
    }

    /// <summary>Sends the latest display state once the service has taken it (it is retried while the service is down).</summary>
    private async Task FlushScreenAsync()
    {
        if (!_screenDirty) return;
        bool on = _screenOn;
        try
        {
            if (await _client.ScreenStateAsync(on) && _screenOn == on) _screenDirty = false;
        }
        catch (Exception ex) { Console.Error.WriteLine("Screen state failed: " + ex.Message); }
    }

    private Font? _boldFont; // one bold font for the menu heading, not a new GDI font on every rebuild

    private void RebuildMenu()
    {
        // Clear() does not dispose the items; the old ones (and their submenus) would leak handles on every open.
        var old = _menu.Items.Cast<ToolStripItem>().Where(i => i != _pauseItem).ToList();
        _menu.Items.Clear();
        foreach (var i in old) i.Dispose();
        _boldFont ??= new Font(_menu.Font, FontStyle.Bold);

        _menu.Items.Add(new ToolStripMenuItem(TrayText.Summary(_status)) { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());

        if (_top is { Processes.Count: > 0 })
        {
            _menu.Items.Add(new ToolStripLabel("Using the most right now") { Font = _boldFont });
            foreach (var p in _top.Processes.Take(5))
            {
                var item = new ToolStripMenuItem($"{p.Name}  ·  {p.PowerMw / 1000.0:0.0} W (est.)");
                item.DropDownItems.Add("Suspend", null, async (_, _) => await RunAsync(() => _client.SuspendAsync(p.Pid, p.Name)));
                item.DropDownItems.Add("Resume", null, async (_, _) => await RunAsync(() => _client.ResumeAsync(p.Pid, p.Name)));
                item.DropDownItems.Add("Kill", null, async (_, _) =>
                {
                    var answer = MessageBox.Show(
                        $"Stop {p.Name} (PID {p.Pid})? Anything unsaved in it is lost.",
                        "Battery Monitor", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                    if (answer == DialogResult.OK) await RunAsync(() => _client.KillAsync(p.Pid, p.Name));
                });
                _menu.Items.Add(item);
            }
        }
        else
        {
            _menu.Items.Add(new ToolStripMenuItem(_status is null ? "Service not running" : "No process data yet") { Enabled = false });
        }

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new ToolStripMenuItem("Open dashboard", null, (_, _) => OpenDashboard()));
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()));
    }

    private async Task RunAsync(Func<Task<ActionResultDto>> action)
    {
        try
        {
            var r = await action();
            _balloonReport = null; // this balloon is not a weekly report
            _tray.ShowBalloonTip(5000, "Battery Monitor", r.Message, r.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _balloonReport = null;
            _tray.ShowBalloonTip(5000, "Battery Monitor", ex.Message, ToolTipIcon.Error);
        }
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _screen?.Dispose();
        _dashboard?.Close();
        _tray.Visible = false;
        _tray.Dispose();
        BatteryIcon.Destroy(_icon);
        _boldFont?.Dispose();
        base.ExitThreadCore();
    }
}
