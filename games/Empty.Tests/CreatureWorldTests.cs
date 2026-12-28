using System.Globalization;
using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Games.Empty.Tests;

/// <summary>The player's creature and one that wanders in the three-room world: they stand on its solids, and how fast those load changes nothing.</summary>
public sealed class CreatureWorldTests
{
    private const string Creatures = """

        entity.hero.transform.position = 3 0 0
        entity.hero.creature.plan = games/Empty/assets/creatures/lizard.params
        entity.hero.player.pace = 1

        entity.other.transform.position = -2 0 2
        entity.other.creature.plan = games/Empty/assets/creatures/lizard.params
        entity.other.wander.radius = 2
        entity.other.wander.pause = 0.2
        """;

    private static readonly EmptyGame _game = new();

    /// <summary>A copy of the world with the creatures in its first room, opened.</summary>
    internal sealed class Rooms : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"empty-{Guid.NewGuid():N}");
        private readonly LoadQueue _queue;
        private readonly CellSource _cells;

        public Rooms(int slowdown = 1, string creatures = Creatures)
        {
            Directory.CreateDirectory(_folder);
            foreach (var path in Directory.GetFiles(Path.Combine(Root, "testbed/assets/worlds/three_rooms"), "*.*"))
                File.Copy(path, Path.Combine(_folder, Path.GetFileName(path)));
            File.AppendAllText(Path.Combine(_folder, "hall.scene"), creatures);
            var registry = new ComponentRegistry();
            CoreComponents.Register(registry);
            RenderComponents.Register(registry);
            AudioComponents.Register(registry);
            SimulationComponents.Register(registry);
            _game.RegisterComponents(registry);
            var file = WorldFile.Load(Path.Combine(_folder, "three_rooms.world"));
            Scene = ComposedScene.Load(file, new PrefabLibrary(registry));
            var content = WorldContent.Open(file, Scene, Root, Path.Combine(_folder, "cache"), TextWriter.Null);
            _queue = new LoadQueue(slowdown: slowdown);
            _cells = new CellSource(content, _queue, TextWriter.Null);
        }

        public ComposedScene Scene { get; }

        public World NewWorld() => Bind(Add(_game.CreateSceneWorld(Scene, 3, FixedTimestep.DefaultTickRate, path => ParamFile.Load(Path.Combine(Root, path)))));

        public World Bind(World world)
        {
            world.Get<WorldStream>()!.Bind(world, _cells, _game.Focus);
            return world;
        }

        private static World Add(World world)
        {
            world.AddModule(new WorldStream("three_rooms"));
            return world;
        }

        public void Dispose()
        {
            _cells.Dispose();
            _queue.Dispose();
            Directory.Delete(_folder, true);
        }
    }

    private static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "ZEngine.slnx")))
            folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException("repository root");
        return folder;
    }

    private static InputFrame East { get; } = InputFrame.Neutral(EmptyActions.Layout).WithAxis(EmptyActions.MoveX, 1f);

    private static string Run(World world, int ticks)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(East);
        return world.ExportState();
    }

    [Fact]
    public void ThePlayerWalksThroughTheDoorAndTheOtherWandersOnTheFloor()
    {
        using var rooms = new Rooms();
        using var world = rooms.NewWorld();
        var field = world.Get<CreatureField>()!;
        Assert.Equal(field.Find("entity.hero"), _game.PlayerCreature(world));
        var start = field.Creatures[1].Center;
        var farthest = 0f;
        for (var i = 0; i < 1200; i++)
        {
            world.Step(East);
            var other = field.Creatures[1].Center;
            farthest = MathF.Max(farthest, Vector3.Distance(other, start));
            Assert.InRange(other.Y, 0f, 1f);
            Assert.InRange(field.Creatures[0].Center.Y, 0f, 1f);
        }
        Assert.True(_game.Player(world)!.Value.X > 12f, $"player at {_game.Player(world)}");
        Assert.InRange(farthest, 0.5f, 4f);
        Assert.True(field.Creatures[1].Supported);
    }

    [Fact]
    public void SlowLoadingAndAReloadedStateChangeNothing()
    {
        using var rooms = new Rooms();
        using var world = rooms.NewWorld();
        var half = Run(world, 600);
        var expected = Run(world, 600);
        using var slow = new Rooms(slowdown: 10);
        using var late = slow.NewWorld();
        Assert.Equal(half, Run(late, 600));
        Assert.Equal(expected, Run(late, 600));
        using var imported = rooms.Bind(_game.ImportState(half));
        Assert.Equal(half, imported.ExportState());
        Assert.Equal(expected, Run(imported, 600));
    }

    [Fact]
    public void ACreatureWhoseFloorIsNotLoadedWaits()
    {
        const string far = """

            entity.far.transform.position = 40 0 2
            entity.far.creature.plan = games/Empty/assets/creatures/lizard.params
            entity.far.wander.radius = 2
            """;
        using var rooms = new Rooms(creatures: Creatures + "\n" + far);
        using var world = rooms.NewWorld();
        var field = world.Get<CreatureField>()!;
        var before = field.Creatures[0].Center;
        for (var i = 0; i < 60; i++)
            world.Step(InputFrame.Neutral(EmptyActions.Layout));
        Assert.True(field.IsFrozen(0));
        Assert.False(field.IsFrozen(1));
        Assert.Equal(before, field.Creatures[0].Center);
    }

    [Fact]
    public void TwoPlayersAreRefused()
    {
        using var rooms = new Rooms(creatures: Creatures + "\nentity.other.player.pace = 1\n");
        var error = Assert.Throws<FormatException>(rooms.NewWorld);
        Assert.Contains("entity.other", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryActionIsBoundOnKeyboardAndGamepad()
    {
        var file = ParamFile.Load(Path.Combine(Root, _game.InputMap));
        Assert.Equal(EmptyControls.Look, _game.LookControl);
        foreach (var id in _game.Controls.Select(action => action.Id))
        {
            // The camera is turned with the mouse (right button held, read by the host), not with keys.
            if (id != _game.LookControl)
                Assert.Contains(file.Keys, key => key.StartsWith("key.", StringComparison.Ordinal) && key.EndsWith("." + id, StringComparison.Ordinal));
            Assert.True(file.TryGetString("pad." + id, out _), string.Create(CultureInfo.InvariantCulture, $"no gamepad control for {id}"));
        }
    }
}
