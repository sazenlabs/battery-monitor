using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class EnergyAttributionTests
{
    private static ProcessSample P(int pid, long cpuMs) =>
        new(DateTime.UtcNow, pid, 0, $"p{pid}.exe", null, 0, cpuMs, 0, null, 0);

    [Fact]
    public void Shares_sum_to_70_percent_of_interval_energy()
    {
        var procs = new[] { P(1, 300), P(2, 100), P(3, 600) };
        const double energy = 1000;

        var result = EnergyAttribution.Attribute(procs, energy);

        Assert.Equal(0.7 * energy, result.Sum(p => p.EnergyMwh), 9);
        Assert.Equal(0.7 * energy * 0.3, result[0].EnergyMwh, 9); // 300 of 1000 CPU ms
        Assert.Equal(0.7 * energy * 0.6, result[2].EnergyMwh, 9); // 600 of 1000 CPU ms
    }

    [Fact]
    public void Baseline_is_the_remaining_30_percent()
    {
        Assert.Equal(300, EnergyAttribution.BaselineMwh(1000), 9);
    }

    [Fact]
    public void Zero_cpu_gives_zero_shares()
    {
        var result = EnergyAttribution.Attribute(new[] { P(1, 0), P(2, 0) }, 1000);

        Assert.All(result, p => Assert.Equal(0, p.EnergyMwh));
    }

    [Fact]
    public void Zero_energy_gives_zero_shares()
    {
        var result = EnergyAttribution.Attribute(new[] { P(1, 500) }, 0);
        Assert.Equal(0, result.Single().EnergyMwh);
    }

    [Fact]
    public void Does_not_modify_input_list()
    {
        var input = new[] { P(1, 100) };
        _ = EnergyAttribution.Attribute(input, 500);
        Assert.Equal(0, input[0].EnergyMwh);
    }
}
