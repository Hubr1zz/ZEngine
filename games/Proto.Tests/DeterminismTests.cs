using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

public sealed class DeterminismTests
{
    [Fact]
    public void SameReplayTwiceGivesSameHash()
    {
        var inputs = new List<InputFrame>();
        for (var i = 0; i < 1200; i++)
            inputs.Add(SimTestInputs.At(i));
        var replay = Replay.FromSeed(TestGame.Game, 2024, 60, inputs);
        var first = replay.Run(TestGame.Game).ComputeHash();
        Assert.Equal(first, replay.Run(TestGame.Game).ComputeHash());
        Assert.Equal(first, Replay.Parse(TestGame.Game, replay.ToText()).Run(TestGame.Game).ComputeHash());
    }

    [Fact]
    public void ResumeFromMidRunSnapshotMatchesStraightRun()
    {
        var straight = SimTestInputs.Run(TestGame.NewWorld(77), 900);
        var half = SimTestInputs.Run(TestGame.NewWorld(77), 450);
        var resumed = TestGame.Import(half.ExportState());
        SimTestInputs.Run(resumed, 450);
        Assert.Equal(straight.ExportState(), resumed.ExportState());
        Assert.Equal(straight.ComputeHash(), resumed.ComputeHash());
        Assert.Equal(900, resumed.Tick);
    }

    [Fact]
    public void HashesDivergeWhenOneInputDiffers()
    {
        const int ticks = 300;
        const int differingTick = 150;
        var worldA = TestGame.NewWorld(123);
        var worldB = TestGame.NewWorld(123);
        var hashesA = new ulong[ticks];
        var hashesB = new ulong[ticks];
        for (var i = 0; i < ticks; i++)
        {
            var input = SimTestInputs.At(i);
            var inputB = input;
            if (i == differingTick)
                inputB = input.WithButton(PlaceholderActions.Jump, !input.GetButton(PlaceholderActions.Jump)).WithAxis(PlaceholderActions.MoveX, (short)-input.GetAxis(PlaceholderActions.MoveX));
            worldA.Step(input);
            worldB.Step(inputB);
            hashesA[i] = worldA.ComputeHash();
            hashesB[i] = worldB.ComputeHash();
        }
        for (var i = 0; i < differingTick; i++)
            Assert.Equal(hashesA[i], hashesB[i]);
        Assert.NotEqual(hashesA[differingTick], hashesB[differingTick]);
    }

    [Fact]
    public void ParallelWorldsMatchSequentialRuns()
    {
        const int count = 16;
        const int ticks = 2000;
        var seeds = new ulong[count];
        for (var i = 0; i < count; i++)
            seeds[i] = (ulong)(i * 1000 + 1);

        var sequential = new ulong[count];
        for (var i = 0; i < count; i++)
            sequential[i] = SimTestInputs.Run(TestGame.NewWorld(seeds[i]), ticks, i).ComputeHash();
        Assert.Equal(count, sequential.Distinct().Count());

        for (var pass = 0; pass < 3; pass++)
        {
            var parallel = new ulong[count];
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i => parallel[i] = SimTestInputs.Run(TestGame.NewWorld(seeds[i]), ticks, i).ComputeHash());
            Assert.Equal(sequential, parallel);
        }
    }
}
