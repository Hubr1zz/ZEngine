using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class FramePacingTests
{
    [Theory]
    [InlineData(true, true, FramePacing.MinimizedWaitMs)]
    [InlineData(true, false, FramePacing.MinimizedWaitMs)]
    [InlineData(false, false, FramePacing.FailedFrameWaitMs)]
    [InlineData(false, true, 0)]
    public void WaitsOnlyWhenNothingIsPresented(bool minimized, bool lastFrameRendered, int waitMs) => Assert.Equal(waitMs, FramePacing.IdleWaitMs(minimized, lastFrameRendered));

    [Fact]
    public void WaitsMatchTheDesign()
    {
        Assert.Equal(100, FramePacing.MinimizedWaitMs);
        Assert.Equal(10, FramePacing.FailedFrameWaitMs);
    }
}
