using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

public sealed class FixedTimestepTests
{
    [Fact]
    public void SixtyFramesOfOneSixtiethGiveSixtyTicks()
    {
        var accumulator = 0L;
        var total = 0;
        for (var i = 0; i < 60; i++)
        {
            var result = FixedTimestep.Advance(accumulator, 1.0 / 60, 60);
            Assert.Equal(1, result.Ticks);
            Assert.Equal(0, result.DroppedTicks);
            accumulator = result.Accumulator;
            total += result.Ticks;
        }
        Assert.Equal(60, total);
    }

    [Fact]
    public void HighRefreshFramesAccumulate()
    {
        var accumulator = 0L;
        var total = 0;
        for (var i = 0; i < 144; i++)
        {
            var result = FixedTimestep.Advance(accumulator, 1.0 / 144, 60);
            Assert.InRange(result.Alpha, 0.0, 1.0);
            Assert.True(result.Alpha < 1.0);
            accumulator = result.Accumulator;
            total += result.Ticks;
        }
        Assert.Equal(60, total);
    }

    [Fact]
    public void TickRateIsConfigurable()
    {
        var accumulator = 0L;
        var total = 0;
        for (var i = 0; i < 10; i++)
        {
            var result = FixedTimestep.Advance(accumulator, 0.1, 30);
            accumulator = result.Accumulator;
            total += result.Ticks;
        }
        Assert.Equal(30, total);
    }

    [Fact]
    public void LongFrameIsCappedAndReportsDropped()
    {
        var result = FixedTimestep.Advance(0, 1.0, 60, 8);
        Assert.Equal(8, result.Ticks);
        Assert.Equal(52, result.DroppedTicks);
    }

    [Fact]
    public void NegativeAndNaNElapsedAddNothing()
    {
        var negative = FixedTimestep.Advance(500, -1, 60);
        Assert.Equal(0, negative.Ticks);
        Assert.Equal(500, negative.Accumulator);
        var nan = FixedTimestep.Advance(500, double.NaN, 60);
        Assert.Equal(0, nan.Ticks);
        Assert.Equal(500, nan.Accumulator);
    }

    [Fact]
    public void RejectsBadArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedTimestep.Advance(0, 0.1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedTimestep.Advance(0, 0.1, 1001));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedTimestep.Advance(-1, 0.1, 60));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedTimestep.Advance(0, 0.1, 60, 0));
    }

    [Fact]
    public void TicksForSeconds()
    {
        Assert.Equal(300, FixedTimestep.TicksForSeconds(5, 60));
        Assert.Equal(720, FixedTimestep.TicksForSeconds(5, 144));
        Assert.Equal(1, FixedTimestep.TicksForSeconds(0.01, 60));
    }

    [Fact]
    public void ReadTickRateFromParams()
    {
        Assert.Equal(120, FixedTimestep.ReadTickRate(Parse("sim.tick_rate = 120")));
        Assert.Equal(60, FixedTimestep.ReadTickRate(ParamFile.Empty));
        foreach (var text in new[] { "sim.tick_rate = 0", "sim.tick_rate = 60.5", "sim.tick_rate = abc", "sim.tick_rate = 2000" })
            Assert.Throws<FormatException>(() => FixedTimestep.ReadTickRate(Parse(text)));
    }

    private static ParamFile Parse(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}
