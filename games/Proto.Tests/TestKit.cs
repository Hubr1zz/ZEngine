using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>The game under test and shortcuts to its worlds.</summary>
internal static class TestGame
{
    public static ProtoGame Game { get; } = new();

    public static InputLayout Layout => Game.Input;

    /// <summary>A world started from a seed (the placeholder point only), as a replay from a seed starts.</summary>
    public static World NewWorld(ulong seed, int tickRate = FixedTimestep.DefaultTickRate) => Game.CreateWorld(seed, tickRate);

    public static World Import(string text) => Game.ImportState(text);
}

/// <summary>The modules of a prototype world (throw when the world lacks one).</summary>
internal static class WorldModules
{
    extension(World world)
    {
        public PlaceholderPoint Point => world.Get<PlaceholderPoint>() ?? throw new InvalidOperationException("the world has no placeholder point");

        public CreatureField Field => world.Get<CreatureField>() ?? throw new InvalidOperationException("the world has no creature field");

        public NavSystem Nav => world.Field.Nav ?? throw new InvalidOperationException("the creature field has no navigation");

        public ProtoBrain Brain => world.Get<ProtoBrain>() ?? throw new InvalidOperationException("the world has no proto brain");
    }

    extension(NavGraph graph)
    {
        /// <summary>A link leads from <paramref name="from"/> to <paramref name="to"/>.</summary>
        public bool Linked(NavNode from, NavNode to)
        {
            for (var k = 0; k < graph.EdgeCount(from); k++)
            {
                if (graph.Edge(from, k).Target == to)
                    return true;
            }
            return false;
        }
    }
}

/// <summary>Deterministic scripted input for simulation tests: pure function of (salt, tick).</summary>
internal static class SimTestInputs
{
    public static InputFrame At(long tick, int salt = 0)
    {
        // move axes change every 7 ticks, jump held for 10 ticks out of every 45
        var phase = (tick / 7 + salt) % 16;
        var x = (short)((phase - 8) * 4000);
        var z = (short)(((phase * 5) % 16 - 8) * 3000);
        var jump = (tick + salt) % 45 < 10;
        return InputFrame.Neutral(TestGame.Layout).WithAxis(PlaceholderActions.MoveX, x).WithAxis(PlaceholderActions.MoveZ, z).WithButton(PlaceholderActions.Jump, jump);
    }

    public static World Run(World world, long ticks, int salt = 0)
    {
        for (var i = 0L; i < ticks; i++)
            world.Step(At(world.Tick, salt));
        return world;
    }
}
