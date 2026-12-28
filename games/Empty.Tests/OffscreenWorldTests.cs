using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Games.Empty.Tests;

/// <summary>
/// The abstract form in the game's ecology world (docs/引擎MVP架构.md 第 3 节): creatures far from the player walk the
/// node graph without a body, get one when the player comes near, and none of it depends on how fast the world loads.
/// </summary>
public sealed class OffscreenWorldTests
{
    private const string WorldPath = "games/Empty/assets/worlds/ecology/ecology.world";

    private static readonly EmptyGame _game = new();

    /// <summary>A committed world (the ecology unless told), opened with a cache folder of its own.</summary>
    internal sealed class Ecology : IDisposable
    {
        private readonly string _cache = Path.Combine(Path.GetTempPath(), "zengine-tests", $"ecology-{Guid.NewGuid():N}");
        private readonly LoadQueue _queue;
        private readonly CellSource _cells;

        public Ecology(int slowdown = 1, string path = WorldPath)
        {
            var registry = new ComponentRegistry();
            CoreComponents.Register(registry);
            RenderComponents.Register(registry);
            AudioComponents.Register(registry);
            SimulationComponents.Register(registry);
            _game.RegisterComponents(registry);
            File = WorldFile.Load(Path.Combine(Root, path));
            Scene = ComposedScene.Load(File, new PrefabLibrary(registry));
            var content = WorldContent.Open(File, Scene, Root, _cache, TextWriter.Null);
            _queue = new LoadQueue(slowdown: slowdown);
            _cells = new CellSource(content, _queue, TextWriter.Null);
        }

        public WorldFile File { get; }

        public ComposedScene Scene { get; }

        public World NewWorld()
        {
            var world = _game.CreateSceneWorld(Scene, File, 3, FixedTimestep.DefaultTickRate, path => ParamFile.Load(Path.Combine(Root, path)));
            world.AddModule(new WorldStream("ecology"));
            return Bind(world);
        }

        public World Bind(World world)
        {
            world.Get<WorldStream>()!.Bind(world, _cells, _game.Focus);
            return world;
        }

        public void Dispose()
        {
            _cells.Dispose();
            _queue.Dispose();
            Directory.Delete(_cache, true);
        }
    }

    internal static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var folder = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(Path.Combine(folder, "ZEngine.slnx")))
            folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException("repository root");
        return folder;
    }

    private static InputFrame Still { get; } = InputFrame.Neutral(EmptyActions.Layout);

    private static InputFrame East { get; } = InputFrame.Neutral(EmptyActions.Layout).WithAxis(EmptyActions.MoveX, 1f);

    private const long WalkEnd = 3900;
    internal const long End = 4500;

    // Stands, walks east into the store, stands there: every creature changes form at least once on the way.
    internal static InputFrame InputAt(long tick) => tick is >= 300 and < WalkEnd ? East : Still;

    private static List<ulong> Run(World world, long until)
    {
        var hashes = new List<ulong>();
        while (world.Tick < until)
        {
            world.Step(InputAt(world.Tick));
            hashes.Add(world.ComputeHash());
        }
        return hashes;
    }

    [Fact]
    public void TheGraphHasThePassagesAndThePlacedNodesJoinedWithinEachRoom()
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var offscreen = world.Get<CreatureField>()!.Offscreen!;
        var graph = offscreen.Graph;
        Assert.Equal(["passage.corridor_store", "passage.hall_corridor", "entity.corridor_nook", "entity.corridor_vent", "entity.hall_den", "entity.hall_perch", "entity.store_den_east", "entity.store_den_north", "entity.store_feed"], graph.Nodes.Select(node => node.Id));
        Assert.Equal(OffscreenGraph.PassageTag, graph.Nodes[0].Tag);
        Assert.Equal("den", graph.Nodes[4].Tag);
        // Hall: its door and two places. Corridor: both doors and two places. Store: its door and three places.
        Assert.Equal(3 + 6 + 6, graph.Pairs.Length);
        Assert.True(graph.Length(4, 5) > 0);
        Assert.Equal(-1, graph.Length(4, 2));
        // From the den in the hall to the feeding place in the store: through both doors.
        Assert.Equal(1, graph.NextHop(4, 8));
        Assert.Equal(graph.Length(4, 1) + graph.Length(1, 0) + graph.Length(0, 8), graph.Distance(4, 8));
        Assert.Equal(6f, offscreen.MaterializeRadius);
        Assert.Equal(8f, offscreen.AbstractRadius);
    }

    [Fact]
    public void CreaturesFarFromThePlayerWalkTheGraphWithoutABody()
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var field = world.Get<CreatureField>()!;
        var player = _game.PlayerCreature(world)!.Value;
        var count = field.Creatures.Length;
        Assert.Equal(9, count);
        var start = Enumerable.Range(0, count).Select(field.PositionOf).ToArray();
        var moved = new float[count];
        var wasAbstract = new bool[count];
        for (var tick = 0; tick < 1800; tick++)
        {
            world.Step(Still);
            for (var i = 0; i < count; i++)
            {
                if (field.FormOf(i) == CreatureForm.Gone)
                    continue;
                wasAbstract[i] |= field.FormOf(i) == CreatureForm.Abstract;
                moved[i] = MathF.Max(moved[i], Vector3.Distance(field.PositionOf(i), start[i]));
                // A body is kept exactly while its creature is near the player.
                var distance = Vector3.Distance(field.PositionOf(i), field.PositionOf(player));
                if (field.IsEntity(i))
                    Assert.True(distance <= 8.5f, $"creature {i} keeps a body {distance} m away at tick {tick}");
                else if (tick > 120)
                    Assert.True(distance > 5.5f, $"creature {i} has no body {distance} m away at tick {tick}");
            }
        }
        Assert.True(field.IsEntity(player));
        var far = Enumerable.Range(0, count).Where(i => start[i].X > 12f).ToArray();
        Assert.Equal(6, far.Length);
        Assert.All(far, i => Assert.True(wasAbstract[i]));
        Assert.Contains(far, i => moved[i] > 5f);
    }

    [Fact]
    public void AComingPlayerGivesThemBodiesOnTheFloorAndLeavesTheOthersBehind()
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var field = world.Get<CreatureField>()!;
        var player = _game.PlayerCreature(world)!.Value;
        var hadBody = new bool[field.Creatures.Length];
        var lostBody = new bool[field.Creatures.Length];
        var gotBody = 0;
        while (world.Tick < End)
        {
            var before = Enumerable.Range(0, field.Creatures.Length).Select(field.FormOf).ToArray();
            world.Step(InputAt(world.Tick));
            for (var i = 0; i < before.Length; i++)
            {
                if (!field.IsEntity(i))
                {
                    lostBody[i] |= hadBody[i];
                    continue;
                }
                hadBody[i] = true;
                Assert.InRange(field.Creatures[i].Center.Y, 0f, 1f);
                if (before[i] != CreatureForm.Abstract)
                    continue;
                gotBody++;
                Assert.True(Vector3.Distance(field.Creatures[i].Center, field.PositionOf(player)) <= 6.5f);
            }
        }
        Assert.True(field.PositionOf(player).X > 32f, $"player at {field.PositionOf(player)}");
        Assert.True(gotBody > 0, "no creature got a body");
        // The two that started beside the player in the hall are abstract or gone by now.
        Assert.True(lostBody.Count(lost => lost) >= 2);
        for (var i = 0; i < field.Creatures.Length; i++)
        {
            if (field.IsEntity(i) && i != player.Index)
                Assert.True(field.Creatures[i].Supported, $"creature {i} does not stand");
        }
    }

    [Fact]
    public void TheSameInputsGiveTheSameStatesHoweverSlowlyTheWorldLoads()
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var expected = Run(world, End);
        using var again = ecology.NewWorld();
        Assert.Equal(expected, Run(again, End));
        using var slow = new Ecology(slowdown: 10);
        using var late = slow.NewWorld();
        Assert.Equal(expected, Run(late, End));
        Assert.Equal(world.ExportState(), late.ExportState());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(307)]
    [InlineData(900)]
    [InlineData(1700)]
    [InlineData(3333)]
    public void ASavedStateContinuesTheSame(int split)
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var expected = Run(world, End);
        using var first = ecology.NewWorld();
        Run(first, split);
        var saved = first.ExportState();
        using var slow = new Ecology(slowdown: 10);
        using var loaded = slow.Bind(_game.ImportState(saved));
        Assert.Equal(saved, loaded.ExportState());
        Assert.Equal(expected.Skip(split), Run(loaded, End));
        Assert.Equal(world.ExportState(), loaded.ExportState());
    }

    [Fact]
    public void AReplayReachesTheRecordedHashTwice()
    {
        using var ecology = new Ecology();
        using var world = ecology.NewWorld();
        var recorder = new ReplayRecorder(world.TickRate);
        while (world.Tick < End)
            recorder.Step(world, InputAt(world.Tick));
        var clip = recorder.Export(world, _game).InScene(new ReplayScene(WorldPath, 7));
        var text = clip.ToText();
        for (var run = 0; run < 2; run++)
        {
            using var slow = new Ecology(slowdown: run == 0 ? 1 : 10);
            var parsed = Replay.Parse(_game, text);
            using var replayed = slow.Bind(parsed.CreateStartWorld(_game));
            foreach (var input in parsed.Inputs)
                replayed.Step(input);
            Assert.Equal(clip.EndHash, replayed.ComputeHash());
            Assert.Equal(world.ExportState(), replayed.ExportState());
        }
    }
}
