using System.Numerics;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>What the prototype game keeps for its creatures follows them when they come and go while the world runs.</summary>
public sealed class CreatureComingAndGoingTests
{
    private static World Run(World world, int ticks)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(InputFrame.Neutral(TestGame.Layout));
        return world;
    }

    [Fact]
    public void ASpawnedCreatureWalksOnAutopilotAndTheSlotOfAGoneOneIsClean()
    {
        using var world = CreatureScenes.NewWorld("lizard_flat");
        var field = world.Field;
        Run(world, 60);
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(2f, 2f), 0f), false, out var creature));
        Run(world, 1);
        var start = field.PositionOf(creature);
        Assert.Equal(field.Creatures[creature].Chunks[0].Position, world.Brain.Intents[creature.Index].Target);
        Run(world, 600);
        Assert.True(Vector3.Distance(field.PositionOf(creature), start) > 0.5f);

        // Without the player the others go on, and nobody is steered or marked.
        field.Remove(Handle.First);
        Run(world, 1);
        Assert.Null(TestGame.Game.Player(world));
        Assert.Null(TestGame.Game.Marker(world));
        Assert.Equal("1 creature(s)", TestGame.Game.Describe(world));
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(-2f, 2f), 0f), false, out var next));
        Assert.Equal(0, next.Index);
        using var loaded = TestGame.Import(world.ExportState());
        Assert.Equal(Run(world, 300).ExportState(), Run(loaded, 300).ExportState());
        Assert.Null(TestGame.Game.Player(world));
    }

    [Theory]
    [InlineData("chase.agent.0.creature = 1:1", "chase.agent.0.creature = 5000:1")]
    [InlineData("chase.agent.0.creature = 1:1", "chase.agent.0.creature = 1:3")]
    [InlineData("chase.agent.0.creature = 1:1", "chase.agent.0.creature = none")]
    [InlineData("chase.agent.0.chase = 0:1", "chase.agent.0.chase = 1:1")]
    [InlineData("intent.creature_count = 2", "intent.creature_count = 70000")]
    public void AStateWithACreatureThatIsNotThereIsRefused(string line, string with)
    {
        using var world = NavScenes.Room(NavScenes.Chase);
        var state = world.ExportState();
        Assert.Contains(line + "\n", state);
        Assert.Throws<FormatException>(() => TestGame.Import(state.Replace(line + "\n", with + "\n")).Dispose());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AChaseEndsWhenEitherOfTheTwoIsGone(int gone)
    {
        using var world = NavScenes.Room(NavScenes.Chase);
        var field = world.Field;
        Run(world, 200);
        var agent = world.Brain.Agents.Single();
        Assert.Equal((Handle.First, new Handle(1, 1)), (agent.Chase, agent.Creature));
        field.Remove(field.HandleAt(gone));
        Run(world, 1);
        Assert.Equal(gone == 0 ? 1 : 0, world.Brain.Agents.Length);
        Assert.Equal(gone == 0 ? agent : null, world.Brain.AgentOf(new Handle(1, 1)));
        // Whoever takes the slot is neither the target nor the chaser.
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(3f, 3f), 0f), gone == 1, out var next));
        Assert.Equal(gone, next.Index);
        using var loaded = TestGame.Import(world.ExportState());
        Assert.Equal(Run(world, 400).ExportState(), Run(loaded, 400).ExportState());
        Assert.Null(world.Brain.AgentOf(next));
        if (gone == 1)
            return;
        // It does not take up the chase of the one in the slot of its target.
        var place = field.PositionOf(agent.Creature);
        Run(world, 300);
        Assert.InRange(Vector3.Distance(field.PositionOf(agent.Creature), place), 0f, 0.05f);
    }
}
