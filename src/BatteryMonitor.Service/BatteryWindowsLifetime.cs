using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BatteryMonitor.Service;

/// <summary>
/// Windows service lifetime for BatteryMonitor. Receives the real sleep (PBT_APMSUSPEND) and resume
/// (PBT_APMRESUMEAUTOMATIC) broadcasts and hands them to <see cref="PowerEvents"/>.
/// </summary>
public sealed class BatteryWindowsLifetime : WindowsServiceLifetime
{
    public BatteryWindowsLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> hostOptions,
        PowerEvents power)
        : base(environment, applicationLifetime, loggerFactory, hostOptions)
    {
        _power = power;
        CanHandlePowerEvent = true;
        _power.Active = true;
    }

    private readonly PowerEvents _power;

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        try
        {
            if (powerStatus == PowerBroadcastStatus.Suspend) _power.OnSuspend();
            else if (powerStatus == PowerBroadcastStatus.ResumeAutomatic) _power.OnResume();
            else if (powerStatus == PowerBroadcastStatus.PowerStatusChange) _power.OnPowerStatusChange();
        }
        catch { /* never throw into the service control manager */ }
        return base.OnPowerEvent(powerStatus);
    }
}
