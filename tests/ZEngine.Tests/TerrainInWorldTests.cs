using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>
/// A terrain in a world made of regions (docs/场景与世界合一.md 2.3): the creatures stand on it through the world's stream,
/// to the bit as without one, and the regions draw it from their cells.
/// </summary>
public sealed class TerrainInWorldTests : IDisposable
{
    // 40 m of bumpy ground with a block on it and a lamp; no region, no collider.
    private const string Field = """
        entity.ground.terrain.amplitude = 0.5
        entity.ground.terrain.cell = 0.5
        entity.ground.terrain.seed = 3
        entity.ground.terrain.size = 40

        entity.rock.transform.position = 4 1.5 4
        entity.rock.transform.rotation = 0 0 0
        entity.rock.transform.scale = 1 1 1
        entity.rock.terrain_block.size = 2 3 2

        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"terrain-{Guid.NewGuid():N}");

    public TerrainInWorldTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TheHerdOnATerrainLivesTheSameWithAStreamAsWithout(int parallelism)
    {
        var game = new HerdGame(parallelism);
        using var alone = game.NewWorld(HerdGame.Setup, 3, churn: 20);
        var streamed = game.NewWorld(HerdGame.Setup with { IsStreamed = true }, 3, churn: 20);
        try
        {
            streamed.AddModule(new WorldStream("herd.world"));
            Bind(game, streamed);
            Assert.True(streamed.Field.IsStreamed && streamed.Field.HasTerrain);
            Assert.False(alone.Field.IsStreamed);
            for (var part = 0; part < 4; part++)
            {
                Run(alone, 150);
                Run(streamed, 150);
                var text = streamed.ExportState();
                Assert.Contains("field.ground = stream", text);
                Assert.Contains("terrain.seed = ", text);
                Assert.Equal(WithoutStream(alone.ExportState()), WithoutStream(text));
                // Read back in the middle of the run: the terrain is in the state, and the stream gets it again.
                streamed.Dispose();
                streamed = game.ImportState(text);
                Bind(game, streamed);
                Assert.Equal(text, streamed.ExportState());
            }
            Assert.True(streamed.Herd.Went > 3);
        }
        finally
        {
            streamed.Dispose();
        }
    }

    [Fact]
    public void TheTerrainIsSolidForEverybodyWhoAsksTheStream()
    {
        var game = new HerdGame();
        using var world = game.NewWorld(HerdGame.Setup with { IsStreamed = true, Nav = null, Offscreen = null });
        var stream = new WorldStream("herd.world");
        world.AddModule(stream);
        Bind(game, world);
        var down = new Vector3(0f, -10f, 0f);
        // Before the creatures found the stream it has nothing; they find it in their first step, or when the host tells them.
        Assert.False(stream.Raycast(new Vector3(3f, 5f, 3f), down, out _));
        world.Field.Connect(world);
        Assert.True(stream.Raycast(new Vector3(3f, 5f, 3f), down, out var ground));
        Assert.True(world.Field.Collision.Raycast(new Vector3(3f, 5f, 3f), down, out var terrain));
        Assert.Equal(terrain, ground);
        Assert.Same(stream, world.Field.Surface);
    }

    [Fact]
    public void ASceneOfRegionsWithoutATerrainStillHasNone()
    {
        var scene = TestScenes.Compose("entity.room.transform.position = 0 0 0\nentity.room.transform.rotation = 0 0 0\nentity.room.transform.scale = 1 1 1\nentity.room.region.size = 8 4 8\n" + Lizard);
        var setup = CreatureSetup.FromScene(scene, EngineScenes.Load);
        Assert.Null(setup.Terrain);
        Assert.True(setup.IsStreamed);
        using var field = CreatureField.Create(setup);
        Assert.True(field.IsStreamed);
        Assert.False(field.HasTerrain);
        Assert.Throws<InvalidOperationException>(() => field.Terrain);
    }

    [Fact]
    public void ASceneOfRegionsKeepsItsTerrainAndNavigationOverItRefusesColliders()
    {
        const string Region = "entity.room.transform.position = 0 0 0\nentity.room.transform.rotation = 0 0 0\nentity.room.transform.scale = 1 1 1\nentity.room.region.size = 48 8 48\n";
        var setup = CreatureSetup.FromScene(TestScenes.Compose(Field + Region + Lizard), EngineScenes.Load);
        Assert.Equal(40f, setup.Terrain!.Size);
        Assert.Single(setup.Terrain.Blocks);
        Assert.True(setup.IsStreamed);
        Assert.False(CreatureSetup.FromScene(TestScenes.Compose(Field + Lizard), EngineScenes.Load).IsStreamed);

        const string Solid = "entity.crate.transform.position = 8 0.5 8\nentity.crate.transform.rotation = 0 0 0\nentity.crate.transform.scale = 1 1 1\nentity.crate.collider.shape = box\nentity.crate.collider.size = 1 1 1\n";
        const string Navigation = "entity.nav.navigation.cell = 0.25\n";
        Assert.NotNull(CreatureSetup.FromScene(TestScenes.Compose(Field + Region + Lizard + Solid), EngineScenes.Load).Terrain);
        Assert.NotNull(CreatureSetup.FromScene(TestScenes.Compose(Field + Region + Lizard + Navigation), EngineScenes.Load).Nav);
        Assert.Contains("does not see colliders", Assert.Throws<FormatException>(() => CreatureSetup.FromScene(TestScenes.Compose(Field + Region + Lizard + Solid + Navigation), EngineScenes.Load)).Message);
    }

    [Fact]
    public void ASceneOpenedAsAWorldHasItsTerrainInItsRegionAndDrawsItFromTheCells()
    {
        var path = Path.Combine(_folder, "field.scene");
        File.WriteAllText(path, Field);
        var (file, scene) = SingleRegion.Open(path, new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
        var region = Assert.Single(RegionMap.FromScene(scene).Regions);
        // The ground reaches 20 m each way and at most half a metre up and down, the rock 3 m up; a metre more, out to whole metres.
        Assert.Equal((new Vector3(-21f, -2f, -21f), new Vector3(21f, 4f, 21f)), (region.Min, region.Max));

        var log = new StringWriter();
        var content = WorldContent.Open(file, scene, TestRepo.Root, Path.Combine(_folder, "cache"), log);
        Assert.DoesNotContain("warning", log.ToString());
        // Cut by cell like any big mesh: 16 m cells from -32 to 32 hold the 40 m of ground.
        var drawn = content.Parts.Where(part => part.Instances > 0).ToArray();
        Assert.True(drawn.Length >= 16, $"{drawn.Length} part(s) draw something");
        Assert.Equal(-20f, drawn.Min(part => part.Min.X), 3);
        Assert.Equal(20f, drawn.Max(part => part.Max.Z), 3);
        Assert.Equal(3f, drawn.Max(part => part.Max.Y), 3);
        // The creatures stand on the terrain itself, which is whole: no cell holds a copy of it.
        Assert.Empty(content.SolidCells);
    }

    [Fact]
    public void BlocksInAnotherFileThanTheirTerrainAreReported()
    {
        using var folder = new RainWorldFolder();
        var log = new StringWriter();
        var west = RainWorldFolder.Region("west", new Vector3(-8f, 0f, 0f), new Vector3(16f, 8f, 16f)) + "entity.ground.terrain.size = 8\n";
        var east = RainWorldFolder.Region("east", new Vector3(8f, 0f, 0f), new Vector3(16f, 8f, 16f)) + "entity.rock.transform.position = 8 1 0\nentity.rock.transform.rotation = 0 0 0\nentity.rock.transform.scale = 1 1 1\nentity.rock.terrain_block.size = 1 2 1\n";
        folder.Open(null, log, ("west", west), ("east", east));
        Assert.Contains("1 terrain block(s) without the terrain in the same file", log.ToString());
    }

    private const string Lizard = "entity.lizard.transform.position = 0 0 0\nentity.lizard.transform.rotation = 0 0 0\nentity.lizard.transform.scale = 1 1 1\nentity.lizard.creature.plan = " + EngineScenes.LizardFile + "\n";

    private static void Bind(HerdGame game, World world)
    {
        game.Bind(world);
        world.Get<WorldStream>()!.Bind(world, new NoCells(), _ => null);
    }

    private static void Run(World world, int ticks)
    {
        var input = InputFrame.Neutral(world.Layout);
        for (var i = 0; i < ticks; i++)
            world.Step(input);
    }

    // The state without what only a world of regions has: its stream module and the mark of it in the field.
    private static string WithoutStream(string state) => string.Join('\n', state.Split('\n').Where(line => !line.StartsWith("stream.", StringComparison.Ordinal) && !line.StartsWith("field.ground", StringComparison.Ordinal) && !line.StartsWith("world.modules", StringComparison.Ordinal)));

    /// <summary>A world whose regions have no solid of their own.</summary>
    private sealed class NoCells : ICellSource
    {
        public WorldStreamSettings Settings { get; } = WorldStreamSettings.Resident();

        public bool Contains(CellId cell) => false;

        public void Request(CellId cell) => Assert.Fail($"cell {cell} was asked for");

        public ISurfaceQuery Wait(CellId cell, long? tick) => throw new InvalidOperationException($"cell {cell} was waited for");

        public void Release(CellId cell)
        {
        }
    }
}
