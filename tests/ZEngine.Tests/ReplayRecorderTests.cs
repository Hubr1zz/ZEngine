using ZEngine.Simulation;

namespace ZEngine.Tests;

public sealed class ReplayRecorderTests
{
    private static void RecordedStep(ReplayRecorder recorder, World world)
    {
        recorder.Step(world, FakeGame.At(world.Tick));
    }

    [Fact]
    public void ClipReplaysToSameEndState()
    {
        var world = FakeGame.NewWorld(31337);
        var recorder = new ReplayRecorder(60);
        for (var i = 0; i < 1200; i++)
            RecordedStep(recorder, world);
        var replay = recorder.Export(world, FakeGame.Instance);
        var replayed = Replay.Parse(FakeGame.Instance, replay.ToText()).Run(FakeGame.Instance);
        Assert.Equal(world.ExportState(), replayed.ExportState());
        Assert.Equal(world.ComputeHash(), replay.EndHash);
        Assert.InRange(replay.Inputs.Length, 300, 359);
        Assert.Equal(300, recorder.WindowTicks);
        Assert.NotNull(replay.StartState);
    }

    [Fact]
    public void ClipCanBeExportedAtAnyTick()
    {
        var world = FakeGame.NewWorld(31337);
        var recorder = new ReplayRecorder(60);
        foreach (var target in new long[] { 1, 59, 60, 299, 300, 301, 359, 360, 361, 1000 })
        {
            while (world.Tick < target)
                RecordedStep(recorder, world);
            var replay = recorder.Export(world, FakeGame.Instance);
            Assert.Equal(world.ComputeHash(), Replay.Parse(FakeGame.Instance, replay.ToText()).Run(FakeGame.Instance).ComputeHash());
            Assert.True(replay.Inputs.Length >= Math.Min(world.Tick, 300), $"tick {target}: clip too short ({replay.Inputs.Length})");
            Assert.True(replay.Inputs.Length < 360 || replay.Inputs.Length == world.Tick, $"tick {target}: clip too long ({replay.Inputs.Length})");
        }
    }

    [Fact]
    public void ClipStartsMidRunNotFromZero()
    {
        var world = FakeGame.NewWorld(31337);
        var recorder = new ReplayRecorder(60);
        for (var i = 0; i < 1200; i++)
            RecordedStep(recorder, world);
        var replay = recorder.Export(world, FakeGame.Instance);
        var startTick = replay.CreateStartWorld(FakeGame.Instance).Tick;
        Assert.True(startTick > 0);
        Assert.Equal(world.Tick - replay.Inputs.Length, startTick);
    }

    [Fact]
    public void CustomWindowAndInterval()
    {
        var world = FakeGame.NewWorld(1, 30);
        var recorder = new ReplayRecorder(30, windowSeconds: 2, snapshotIntervalTicks: 10);
        for (var i = 0; i < 500; i++)
            RecordedStep(recorder, world);
        var replay = recorder.Export(world, FakeGame.Instance);
        Assert.Equal(60, recorder.WindowTicks);
        Assert.InRange(replay.Inputs.Length, 60, 69);
        Assert.Equal(world.ComputeHash(), replay.Run(FakeGame.Instance).ComputeHash());
    }

    [Fact]
    public void MisuseThrows()
    {
        Assert.Throws<InvalidOperationException>(() => new ReplayRecorder(60).Export(FakeGame.NewWorld(1), FakeGame.Instance));

        var notStepped = FakeGame.NewWorld(1);
        var recorder = new ReplayRecorder(60);
        recorder.Record(notStepped, FakeGame.At(0));
        Assert.Throws<InvalidOperationException>(() => recorder.Export(notStepped, FakeGame.Instance));

        var skipped = FakeGame.NewWorld(1);
        var gapRecorder = new ReplayRecorder(60);
        gapRecorder.Record(skipped, FakeGame.At(0));
        skipped.Step(FakeGame.At(0));
        skipped.Step(FakeGame.At(1));
        Assert.Throws<InvalidOperationException>(() => gapRecorder.Record(skipped, FakeGame.At(2)));

        Assert.Throws<ArgumentException>(() => new ReplayRecorder(60).Record(FakeGame.NewWorld(1, 30), FakeGame.At(0)));
    }

    [Fact]
    public void RecorderMemoryStaysBounded()
    {
        var world = FakeGame.NewWorld(8);
        var recorder = new ReplayRecorder(60);
        for (var i = 0; i < 6000; i++)
            RecordedStep(recorder, world);
        Assert.True(recorder.RecordedTicks < 360);
    }
}
