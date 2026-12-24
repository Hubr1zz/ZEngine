using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>The window host's tick pump: a pause (feedback panel open) runs no tick and leaves no trace in a replay.</summary>
public sealed class FrameStepperTests
{
    private const double FrameSeconds = 1.0 / 144;

    /// <summary>Runs <paramref name="frames"/> frames the way PlaySession does: one input sample per tick, recorded and stepped.</summary>
    private static void RunFrames(FrameStepper stepper, ReplayRecorder recorder, World world, int frames, double frameSeconds = FrameSeconds)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            var ticks = stepper.Advance(frameSeconds);
            for (var i = 0; i < ticks; i++)
                recorder.Step(world, FakeGame.At(world.Tick));
        }
    }

    [Fact]
    public void MatchesFixedTimestepWhileRunning()
    {
        var stepper = new FrameStepper(60);
        var accumulator = 0L;
        for (var frame = 0; frame < 500; frame++)
        {
            var expected = FixedTimestep.Advance(accumulator, FrameSeconds, 60);
            accumulator = expected.Accumulator;
            Assert.Equal(expected.Ticks, stepper.Advance(FrameSeconds));
            Assert.Equal(expected.Alpha, stepper.Alpha);
        }
        Assert.Equal(8, stepper.Advance(1.0));
        Assert.Equal(52, stepper.DroppedTicks);
    }

    [Fact]
    public void PausedFramesRunNoTickAndDiscardTheirTime()
    {
        var stepper = new FrameStepper(60);
        stepper.Advance(0.021);
        var alpha = stepper.Alpha;
        stepper.Paused = true;
        Assert.Equal(0, stepper.Advance(0.5));
        Assert.Equal(0, stepper.Advance(30));
        Assert.Equal(alpha, stepper.Alpha);
        Assert.Equal(0, stepper.DroppedTicks);
        stepper.Paused = false;
        // 21 ms were banked before the pause (one tick plus 4.33 ms); 13 ms more complete exactly one further tick.
        Assert.Equal(1, stepper.Advance(0.013));
        Assert.Equal(0, stepper.DroppedTicks);
    }

    [Fact]
    public void PauseLeavesNoTraceInTheClip()
    {
        var paused = FakeGame.NewWorld(31337);
        var pausedRecorder = new ReplayRecorder(60);
        var pausedStepper = new FrameStepper(60);
        RunFrames(pausedStepper, pausedRecorder, paused, 1500);
        var tickAtPause = paused.Tick;
        var clipAtPause = pausedRecorder.Export(paused, FakeGame.Instance).ToText();

        // Panel open: frames keep coming (some of them long), nothing may advance or be recorded.
        pausedStepper.Paused = true;
        var recordedAtPause = pausedRecorder.RecordedTicks;
        RunFrames(pausedStepper, pausedRecorder, paused, 300);
        RunFrames(pausedStepper, pausedRecorder, paused, 5, frameSeconds: 2.5);
        Assert.Equal(tickAtPause, paused.Tick);
        Assert.Equal(recordedAtPause, pausedRecorder.RecordedTicks);
        Assert.Equal(clipAtPause, pausedRecorder.Export(paused, FakeGame.Instance).ToText());
        pausedStepper.Paused = false;
        RunFrames(pausedStepper, pausedRecorder, paused, 400);

        var straight = FakeGame.NewWorld(31337);
        var straightRecorder = new ReplayRecorder(60);
        var straightStepper = new FrameStepper(60);
        RunFrames(straightStepper, straightRecorder, straight, 1900);

        // The clip recorded across the pause is byte for byte the clip of the run that never paused.
        var clip = pausedRecorder.Export(paused, FakeGame.Instance);
        Assert.Equal(straightRecorder.Export(straight, FakeGame.Instance).ToText(), clip.ToText());
        Assert.True(clip.CreateStartWorld(FakeGame.Instance).Tick < tickAtPause, "the clip does not span the pause");
        Assert.True(paused.Tick > tickAtPause);
        Assert.Equal(0, pausedStepper.DroppedTicks);

        var replayed = Replay.Parse(FakeGame.Instance, clip.ToText()).Run(FakeGame.Instance);
        Assert.Equal(paused.ExportState(), replayed.ExportState());
        Assert.Equal(clip.EndHash, replayed.ComputeHash());
    }
}
