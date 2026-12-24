using System.Numerics;
using System.Text;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty.Tests;

public sealed class EmptyGameTests
{
    private static readonly IGame Game = new EmptyGame();

    [Fact]
    public void AWorldStepsAndItsStateRoundTripsByteForByte()
    {
        using var world = Game.CreateWorld(5, FixedTimestep.DefaultTickRate);
        var input = InputFrame.Neutral(Game.Input);
        for (var i = 0; i < 100; i++)
            world.Step(input);
        Assert.Equal(100, world.Tick);
        Assert.Empty(world.Modules);
        var text = world.ExportState();
        Assert.Contains($"world.modules = {World.NoModules}\n", text);
        using var imported = Game.ImportState(text);
        Assert.Equal(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(imported.ExportState()));
    }

    [Fact]
    public void AReplayRoundTripsAndReachesTheRecordedHash()
    {
        using var world = Game.CreateWorld(9, FixedTimestep.DefaultTickRate);
        var recorder = new ReplayRecorder(FixedTimestep.DefaultTickRate);
        var input = InputFrame.Neutral(Game.Input);
        for (var i = 0; i < 400; i++)
            recorder.Step(world, input);
        var replay = recorder.Export(world, Game);
        var text = replay.ToText();
        var parsed = Replay.Parse(Game, text);
        Assert.Equal(text, parsed.ToText());
        using var replayed = parsed.Run(Game);
        Assert.Equal(world.ExportState(), replayed.ExportState());
        Assert.Equal(replay.EndHash, replayed.ComputeHash());
        using var fromSeed = Replay.FromSeed(Game, 9, FixedTimestep.DefaultTickRate, Enumerable.Repeat(input, 400)).Run(Game);
        Assert.Equal(world.ExportState(), fromSeed.ExportState());
    }

    [Fact]
    public void WithoutCreaturesThereIsNobodyToSteer()
    {
        Assert.Empty(Game.Scenes);
        Assert.Equal(InputFrame.Neutral(Game.Input).WithAxis(EmptyActions.MoveX, 1f), Game.SampleInput(new StickRight()));
        using var world = Game.CreateWorld(1, FixedTimestep.DefaultTickRate);
        Assert.Null(Game.Player(world));
        Assert.Null(Game.PlayerCreature(world));
        Assert.Null(Game.Focus(world));
        Assert.Equal("", Game.Describe(world));
    }

    private sealed class StickRight : IInputSource
    {
        public float ViewYaw => 0f;

        public float Axis(string id) => 1f;

        public Vector2 Axis2D(string id) => Vector2.UnitX;

        public bool Button(string id) => true;
    }
}
