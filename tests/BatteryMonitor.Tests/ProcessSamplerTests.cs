using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class ProcessSamplerTests
{
    [Theory]
    [InlineData(500, 1000, 2, 25.0)]   // 0.5 s CPU in 1 s on 2 cores = 25%
    [InlineData(1000, 1000, 1, 100.0)] // one core fully busy
    [InlineData(0, 1000, 4, 0.0)]      // idle
    [InlineData(500, 0, 4, 0.0)]       // no wall time: report 0, never divide by zero
    public void ComputeCpuPercent_matches_formula(long cpuMs, double wallMs, int cores, double expected)
    {
        Assert.Equal(expected, ProcessSampler.ComputeCpuPercent(cpuMs, wallMs, cores), 6);
    }

    [Fact]
    public async Task Two_samples_one_second_apart_include_this_process()
    {
        var sampler = new ProcessSampler();
        _ = sampler.Sample(DateTime.UtcNow);
        await Task.Delay(TimeSpan.FromSeconds(1));
        var second = sampler.Sample(DateTime.UtcNow);

        Assert.True(second.Count > 50, $"expected more than 50 processes, got {second.Count}");

        var me = second.SingleOrDefault(p => p.Pid == Environment.ProcessId);
        Assert.NotNull(me);
        Assert.True(me!.CpuPercent >= 0);
        Assert.True(me.WorkingSetBytes > 0);
    }

    [Fact]
    public void First_sample_reports_zero_cpu()
    {
        var first = new ProcessSampler().Sample(DateTime.UtcNow);
        Assert.All(first, p => Assert.Equal(0, p.CpuMsDelta));
        Assert.All(first, p => Assert.Equal(0, p.CpuPercent));
    }
}
