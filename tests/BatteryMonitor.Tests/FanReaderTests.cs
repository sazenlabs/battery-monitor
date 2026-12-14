using BatteryMonitor.Service;

namespace BatteryMonitor.Tests;

public class FanReaderTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>An embedded controller that answers reads, or stays silent when <see cref="Dead"/>.</summary>
    private sealed class FakeEc : IEcPorts
    {
        public readonly byte[] Registers = new byte[256];
        public readonly List<byte> Commands = [];
        public bool Dead;
        private byte? _answer;

        public byte In(int port)
        {
            if (port == 0x66) return (byte)(_answer is null ? 0 : 1);
            var a = _answer ?? 0;
            _answer = null;
            return a;
        }

        public void Out(int port, byte value)
        {
            if (port == 0x66) Commands.Add(value);
            else if (!Dead) _answer = Registers[value];
        }

        public void Dispose() { }
    }

    private static FanReader Reader(FakeEc ec) => new(() => ec, TimeSpan.FromMilliseconds(1));

    private static FakeEc Ec(int rpm)
    {
        var ec = new FakeEc();
        (ec.Registers[0x84], ec.Registers[0x85]) = ((byte)rpm, (byte)(rpm >> 8));
        return ec;
    }

    [Fact]
    public void Reads_the_speed_and_only_ever_sends_the_read_command()
    {
        var ec = Ec(3400);
        using var fan = Reader(ec);
        Assert.Equal(3400, fan.Read(T0));
        Assert.All(ec.Commands, c => Assert.Equal(0x80, c));
    }

    [Fact]
    public void A_stopped_fan_is_zero_not_missing()
    {
        using var fan = Reader(Ec(0));
        Assert.Equal(0, fan.Read(T0));
    }

    [Fact]
    public void Keeps_the_last_value_briefly_when_reads_fail()
    {
        var ec = Ec(3327);
        using var fan = Reader(ec);
        fan.Read(T0);
        ec.Dead = true;
        Assert.Equal(3327, fan.Read(T0.AddSeconds(5)));
        Assert.Null(fan.Read(T0.AddSeconds(30)));
    }

    [Fact]
    public void An_impossible_speed_is_not_reported()
    {
        using var fan = Reader(Ec(0xFFFF));
        Assert.Null(fan.Read(T0));
    }

    [Fact]
    public void Not_a_ThinkPad_reads_nothing()
    {
        using var fan = new FanReader(() => null, TimeSpan.FromMilliseconds(1));
        Assert.Null(fan.Read(T0));
    }
}
