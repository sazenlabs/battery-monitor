using BatteryMonitor.Service;
using BatteryMonitor.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.DependencyInjection;

// Runs as a Windows service (installed later in stage 6) or as a console app (dotnet run).
var builder = Host.CreateApplicationBuilder(args);

if (WindowsServiceHelpers.IsWindowsService())
{
    // As a service, log to the Windows Event Log (Application, source "BatteryMonitor") at Information and above.
    try
    {
        if (!System.Diagnostics.EventLog.SourceExists("BatteryMonitor"))
            System.Diagnostics.EventLog.CreateEventSource("BatteryMonitor", "Application");
    }
    catch { /* the installer normally registers the source */ }
    builder.Logging.ClearProviders();
    builder.Logging.AddEventLog(s => { s.SourceName = "BatteryMonitor"; s.LogName = "Application"; });
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(null, LogLevel.Information);
    // The collector logs one line per sample (every 30 s); in the Event Log only its warnings and errors belong.
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(
        "BatteryMonitor.Service.Collector", LogLevel.Warning);
}
builder.Services.AddWindowsService(o => o.ServiceName = "BatteryMonitor");
builder.Services.AddSingleton(_ => new Db(Paths.DbPath));
builder.Services.AddSingleton(_ => RulesStore.Default());
builder.Services.AddSingleton<IProcessControl, SystemProcessControl>();
builder.Services.AddSingleton<IPowerMode, WindowsPowerMode>();
builder.Services.AddSingleton<PowerEvents>();
builder.Services.AddSingleton(_ => RuleScope.System());
builder.Services.AddSingleton(sp => new BatterySaver(sp.GetRequiredService<IProcessControl>(),
    sp.GetRequiredService<IPowerMode>(), sp.GetRequiredService<Db>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<BatterySaver>(), sp.GetRequiredService<RuleScope>()));
builder.Services.AddSingleton<LiveState>();
builder.Services.AddSingleton<HardwareSensors>();
builder.Services.AddSingleton<StorageHealth>();
builder.Services.AddSingleton<DiskTrace>();
builder.Services.AddSingleton<UsnJournal>();
builder.Services.AddSingleton(sp => new SpaceScanner(sp.GetRequiredService<ILogger<SpaceScanner>>()));
builder.Services.AddSingleton(sp => new StartupService(sp.GetRequiredService<Db>(), new SystemStartupSource(),
    new StartupManager(new RegistryStartup(), new ScServiceConfig(), new ComTaskConfig(), handlesUser: false),
    enumerateUser: !WindowsServiceHelpers.IsWindowsService()));
builder.Services.AddSingleton(sp => new WeeklyReportService(sp.GetRequiredService<Db>(), ReportPaths.Dir(Paths.DataDir)));
// The custom service lifetime only applies when started by the Service Control Manager;
// registering it unconditionally makes console runs fail with "Stopped without starting".
if (WindowsServiceHelpers.IsWindowsService())
    builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime, BatteryWindowsLifetime>();
builder.Services.AddHostedService<Collector>();
builder.Services.AddHostedService<PipeServer>();

var host = builder.Build();

// Console mode has no service control manager, so listen for sleep and resume through SystemEvents.
var power = host.Services.GetRequiredService<PowerEvents>();
if (!WindowsServiceHelpers.IsWindowsService()) power.HookSystemEvents();
try
{
    UncleanShutdownCheck.Run(host.Services.GetRequiredService<Db>(), UncleanShutdownCheck.ReadSystemLog, DateTime.UtcNow);
}
catch (Exception ex)
{
    host.Services.GetRequiredService<ILogger<PowerEvents>>().LogWarning(ex, "Could not check for an unclean shutdown");
}
try
{
    SystemRestartCheck.Run(host.Services.GetRequiredService<Db>(), SystemRestartCheck.ReadSystemLog, DateTime.UtcNow);
}
catch (Exception ex)
{
    host.Services.GetRequiredService<ILogger<PowerEvents>>().LogWarning(ex, "Could not check for a Windows restart");
}
try { host.Run(); }
finally { power.Unhook(); }
