using Xunit;
using ZEngine.Render;

namespace ZEngine.Tests;

public class RenderClockTests
{
    [Fact]
    public void WithoutHostTimeEveryFrameIsOneSixtieth()
    {
        var clock = new RenderClock();
        for (var frame = 0; frame < 1000; frame++)
        {
            clock.Advance(null);
            Assert.Equal(frame / 60f, clock.Time);
            Assert.Equal(Math.Max(frame - 1, 0) / 60f, clock.PrevTime);
            Assert.Equal(1, clock.Steps);
            Assert.Equal(RenderClock.StepSeconds, clock.FrameSeconds);
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    [InlineData(240)]
    public void HostTimeGivesTheSameSpeedAtAnyFrameRate(int framesPerSecond)
    {
        var clock = new RenderClock();
        var steps = 0;
        for (var frame = 0; frame < framesPerSecond * 10; frame++)
        {
            clock.Advance(1.0 / framesPerSecond);
            Assert.InRange(clock.Steps, 0, RenderClock.MaxStepsPerFrame);
            steps += clock.Steps;
        }
        Assert.Equal(10f, clock.Time, 3);
        Assert.InRange(steps, 10 * RenderClock.StepsPerSecond - 1, 10 * RenderClock.StepsPerSecond);
    }

    [Fact]
    public void StallIsNotPlayedBack()
    {
        var clock = new RenderClock();
        clock.Advance(1.0 / 60);
        clock.Advance(15.0);
        Assert.Equal(RenderClock.MaxStepsPerFrame, clock.Steps);
        Assert.InRange(clock.Time, 0f, (float)(RenderClock.MaxFrameSeconds + 0.02));
        clock.Advance(1.0 / 60);
        Assert.InRange(clock.Steps, 0, 1);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1.0)]
    public void BadHostTimeDoesNotMoveTheClock(double elapsed)
    {
        var clock = new RenderClock();
        clock.Advance(elapsed);
        Assert.Equal(0f, clock.Time);
        Assert.Equal(0, clock.Steps);
    }
}
