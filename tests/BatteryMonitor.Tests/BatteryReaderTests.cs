using BatteryMonitor.Shared;

namespace BatteryMonitor.Tests;

public sealed class BatteryReaderTests
{
    [Fact]
    public void Read_returns_percent_in_range_without_throwing()
    {
        // This test machine has a battery. Percent is -1 only when Windows reports no value.
        var sample = BatteryReader.Read();

        Assert.InRange(sample.Percent, 0, 100);
        Assert.True(sample.Utc > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void Read_never_returns_impossible_capacity_values()
    {
        var sample = BatteryReader.Read();

        if (sample.FullMwh is int full) Assert.True(full > 0);
        if (sample.RemainingMwh is int rem && sample.FullMwh is int f) Assert.True(rem <= f * 1.01);
    }
}
