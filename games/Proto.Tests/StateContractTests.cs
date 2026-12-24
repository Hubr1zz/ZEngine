using ZEngine.Simulation;
using ZEngine.Tests;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Every module the prototype game registers, in worlds that use all of its state (<see cref="StateContract"/>).</summary>
public sealed class StateContractTests
{
    // The target climbs a wall and walks off behind it, so the chaser's tracker holds ghosts and cleared nodes (NavBehaviorTests).
    private static string LostTarget => $"{NavScenes.Chase}\n-entity.wall_ceiling.\nentity.wall.transform.position = 0 0.75 0\nentity.wall.terrain_block.size = 0.5 1.5 8\n"
        + $"entity.lizard.transform.position = -1.5 0 0\nentity.hunter.transform.position = -4 0 0\n{NavScenes.Goals((1.5f, 0f), (4f, 3f))}";

    private static InputFrame Steered(long tick) => SimTestInputs.At(tick).WithAxis(WeatherActions.Rain, tick is >= 60 and < 400 ? 1f : 0f);

    private static InputFrame Autopilot(long tick) => InputFrame.Neutral(TestGame.Layout);

    [Fact]
    public void EveryRegisteredModuleReadsBackTheSameAndContinuesTheSame()
    {
        var game = TestGame.Game;
        var contract = new StateContract(game);
        contract.Check("seed", () => TestGame.NewWorld(12345), Steered, 600, [0, 1, 137, 450]);
        contract.Check("creatures", () => game.CreateSceneWorld(CreatureScenes.GameScene("creatures"), 7, FixedTimestep.DefaultTickRate, CreatureScenes.Load), Steered, 400, [0, 90, 251]);
        contract.Check("nav room", () => NavScenes.Room(), Autopilot, 700, [0, 33, 350]);
        contract.Check("lost target", () => NavScenes.Room(LostTarget), Autopilot, 1200, [240, 500, 800]);
        contract.Check("stream", () => Streamed(TestGame.NewWorld(3)), Steered, 120, [0, 60], world => Bind(world));
        contract.AssertCoversRegistry();
    }

    /// <summary>The worlds above do hold the state they are there for; otherwise the check proves nothing about it.</summary>
    [Fact]
    public void TheLostTargetLeavesGhostsAndClearedNodesInTheState()
    {
        using var world = NavScenes.Room(LostTarget);
        var (ghosts, cleared) = (false, false);
        for (var i = 0; i < 1200; i++)
        {
            world.Step(Autopilot(i));
            if (i is not (239 or 499 or 799))
                continue;
            var tracker = world.Brain.Agents[0].Tracker!;
            ghosts |= tracker.Ghosts.Count > 0;
            cleared |= tracker.Cleared.Count > 0;
        }
        Assert.True(ghosts, "no saved tick had ghosts");
        Assert.True(cleared, "no saved tick had cleared nodes");
    }

    private static World Streamed(World world)
    {
        world.AddModule(new WorldStream("tests/none.world"));
        return Bind(world);
    }

    private static World Bind(World world)
    {
        IGame game = TestGame.Game;
        world.Get<WorldStream>()!.Bind(world, new NoCells(), game.Focus);
        return world;
    }
}
