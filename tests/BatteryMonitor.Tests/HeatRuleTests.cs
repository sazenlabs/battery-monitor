using BatteryMonitor.Service;
using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public class HeatRuleTests
{
    private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    private static List<ProcessSample> Procs(DateTime t) =>
    [
        new(t, 100, 1, "qemu-system-x86_64.exe", null, 40, 12000, 0, null, 0),
        new(t, 200, 1, "claude.exe", null, 10, 3000, 0, null, 0),
        new(t, 4, 0, "System", null, 5, 9000, 0, null, 0), // System is never named
    ];

    /// <summary>Feeds readings every 30 s starting at T0 and returns all alerts.</summary>
    private static List<AlertDto> Run(HeatRule r, params double?[] temps)
    {
        var alerts = new List<AlertDto>();
        for (int i = 0; i < temps.Length; i++)
        {
            var t = T0 + i * Step;
            if (r.Evaluate(t, temps[i], Procs(t)) is { } a) alerts.Add(a);
        }
        return alerts;
    }

    [Fact]
    public void Fires_after_the_whole_window_is_hot_and_names_the_busiest_apps()
    {
        var r = new HeatRule(90, TimeSpan.FromMinutes(5), Step);
        var a = Run(r, Enumerable.Repeat<double?>(92.125, 10).ToArray());
        var alert = Assert.Single(a);
        Assert.Equal("heat", alert.Kind);
        Assert.Equal(T0 + 9 * Step, alert.Utc); // 10 readings = 5 min, not earlier
        Assert.Contains("92.13 °C", alert.Message);
        Assert.Contains("alert at 90 °C", alert.Message);
        Assert.Contains("Busiest: qemu-system-x86_64.exe, claude.exe.", alert.Message);
        Assert.DoesNotContain("System", alert.Message);
    }

    [Fact]
    public void One_cool_reading_in_the_window_holds_it_back()
    {
        var r = new HeatRule(90, TimeSpan.FromMinutes(5), Step);
        var temps = Enumerable.Repeat<double?>(95, 10).ToArray();
        temps[6] = 89.9;
        Assert.Empty(Run(r, temps));
    }

    [Fact]
    public void Cooldown_allows_one_alert_per_30_minutes()
    {
        var r = new HeatRule(90, TimeSpan.FromMinutes(5), Step);
        Assert.Single(Run(r, Enumerable.Repeat<double?>(95, 60).ToArray())); // 30 min of heat
        var later = T0 + TimeSpan.FromMinutes(31);
        AlertDto? a = null;
        for (int i = 0; i < 12; i++) a ??= r.Evaluate(later + i * Step, 95, Procs(later));
        Assert.NotNull(a);
    }

    [Fact]
    public void Missing_readings_or_a_sleep_gap_restart_the_window()
    {
        var r = new HeatRule(90, TimeSpan.FromMinutes(5), Step);
        var temps = Enumerable.Repeat<double?>(95, 10).ToArray();
        temps[5] = null; // driver gone for one sample
        Assert.Empty(Run(r, temps));

        var r2 = new HeatRule(90, TimeSpan.FromMinutes(5), Step);
        for (int i = 0; i < 6; i++) r2.Evaluate(T0 + i * Step, 95, Procs(T0));
        var wake = T0 + TimeSpan.FromHours(1);
        for (int i = 0; i < 6; i++) Assert.Null(r2.Evaluate(wake + i * Step, 95, Procs(wake)));
    }

    [Fact]
    public void Rules_config_clamps_heat_settings()
    {
        var (c, errors) = new RulesConfig { HeatAlertC = 500, HeatMinutes = 0, AlertOnHeat = false }.Validate();
        Assert.Empty(errors);
        Assert.Equal(110, c.HeatAlertC);
        Assert.Equal(1, c.HeatMinutes);
        Assert.False(c.AlertOnHeat);
        Assert.True(RulesConfig.Defaults().AlertOnHeat);
        Assert.Equal(90, RulesConfig.Defaults().HeatAlertC);
    }
}
