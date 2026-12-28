using System.Collections.Immutable;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// A game whose only thing is a lizard that finds its way through the three rooms (S8 in a streamed world): the cells
/// follow the lizard, the navigation chunks follow the cells, and the lizard heads for the farthest waypoint whose chunk
/// is loaded.
/// </summary>
internal sealed class CrawlGame : IGame
{
    public static readonly Vector3 Start = new(-4f, 0f, 1f);

    /// <summary>On the floor, east through the first door into the corridor.</summary>
    public static readonly ImmutableArray<Vector3> Waypoints = [new(4f, 0f, 0f), new(12f, 0f, 0f), new(20f, 0f, 0f)];

    private static readonly Dictionary<string, string> _scenes = new(StringComparer.Ordinal);

    public static CrawlGame Instance { get; } = new();

    private CrawlGame()
    {
        Modules = new WorldModuleRegistry().RegisterEngineModules();
        Modules.Register(Seeker.ModuleId, (_, world) => new Seeker(world.Get<CreatureField>()!));
    }

    public string Name => "crawl";

    public InputLayout Input { get; } = new([]);

    public WorldModuleRegistry Modules { get; }

    public string AssetRoot => "tests/ZEngine.Tests";

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public World CreateWorld(ulong seed, int tickRate) => CreateWorld(seed, tickRate, new NavBuildParams());

    public World CreateWorld(ulong seed, int tickRate, NavBuildParams build) => CreateWorld(seed, tickRate, build, EngineScenes.Lizard);

    /// <summary>The crawler with a body and grids of its own.</summary>
    public World CreateWorld(ulong seed, int tickRate, NavBuildParams build, CreaturePlan plan, params NavGridParams[] grids)
    {
        var nav = new NavSetup(build, new NavBudgetParams(2000, 400, 100), [0]) { Grids = [.. grids] };
        var field = CreatureField.Create(new CreatureSetup(null, [plan], [new CreatureSpawn(0, new Vector2(Start.X, Start.Z), MathF.PI / 2f, Start.Y)], nav));
        var world = new World(seed, tickRate, Input);
        world.AddModule(field);
        world.AddModule(new Seeker(field));
        world.AddModule(new WorldStream(OpenWorld.ThreeRooms));
        return world;
    }

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException();

    public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input);

    public Vector3? Player(World world) => world.Get<CreatureField>()!.Creatures[0].Center;

    /// <summary>A crawler's world in <paramref name="rooms"/>.</summary>
    public World NewWorld(OpenWorld rooms) => Bind(rooms, CreateWorld(1, FixedTimestep.DefaultTickRate));

    public World Bind(OpenWorld rooms, World world)
    {
        world.Get<WorldStream>()!.Bind(world, rooms.Cells, Player);
        return world;
    }
}

/// <summary>Sends creature 0 toward the farthest waypoint that has a node. No state of its own.</summary>
internal sealed class Seeker : IWorldModule, ICreatureDriver
{
    public const string ModuleId = "crawl.seeker";

    private readonly CreatureField _field;

    public Seeker(CreatureField field)
    {
        _field = field;
        field.Driver = this;
    }

    public string Id => ModuleId;

    public bool Arrived { get; private set; }

    public void Think(CreatureField field, World world, InputFrame input)
    {
        var nav = field.Nav!;
        var desired = NavNode.None;
        for (var k = CrawlGame.Waypoints.Length - 1; k >= 0 && desired.IsNone; k--)
            desired = nav.NodeFor(field.Creatures[0].PlanIndex, CrawlGame.Waypoints[k], Vector3.UnitY);
        nav.Seek(nav.Walkers[0], field.Creatures[0], desired);
        nav.SplitBudget(world.Tick);
    }

    public Vector3 Act(Handle creature, ISurfaceQuery query)
    {
        var nav = _field.Nav!;
        var walker = nav.Walkers[0];
        nav.Expand(walker);
        Arrived = nav.Arrived(walker, _field.Creatures[0], 0.5f);
        return Arrived ? Vector3.Zero : nav.Steer(walker, _field.Creatures[0]);
    }

    public void Step(World world, InputFrame input)
    {
    }

    public void Write(ParamWriter writer)
    {
    }
}

/// <summary>S8 in a streamed world: chunks come and go with the cells at ticks the state decides, and a creature finds its way across them.</summary>
public sealed class NavStreamTests(ITestOutputHelper output)
{
    private const int Ticks = 2400;

    private static (string State, List<ulong> Hashes) Crawl(World world, long until = Ticks)
    {
        var hashes = new List<ulong>();
        while (world.Tick < until)
        {
            world.Step(InputFrame.Neutral(CrawlGame.Instance.Input));
            hashes.Add(world.ComputeHash());
        }
        return (world.ExportState(), hashes);
    }

    [Fact]
    public void TheLizardFindsItsWayThroughTheDoorAcrossCells()
    {
        using var rooms = OpenWorld.Rooms();
        using var world = CrawlGame.Instance.NewWorld(rooms);
        var nav = world.Nav;
        var lizard = world.Field.Creatures[0];
        Assert.Equal(0, nav.Graph.ChunkCount);
        var changes = 0;
        var version = nav.Graph.Version;
        var stalled = 0;
        var longestStall = 0;
        var last = lizard.Center;
        var chunks = new HashSet<CellId>();
        var slots = new Dictionary<CellId, int>();
        while (world.Tick < 3200 && !world.Get<Seeker>()!.Arrived)
        {
            world.Step(InputFrame.Neutral(CrawlGame.Instance.Input));
            if (nav.Graph.Version != version)
                changes++;
            version = nav.Graph.Version;
            // A chunk is there exactly while its cell is active, and keeps its slot.
            var active = world.Get<WorldStream>()!.Cells.Where(cell => cell.Value.Phase == CellPhase.Active).Select(cell => cell.Key).ToHashSet();
            foreach (var (cell, slot) in nav.Graph.Slots)
            {
                Assert.Contains(cell, active);
                if (slots.TryGetValue(cell, out var known) && chunks.Contains(cell))
                    Assert.Equal(known, slot);
                slots[cell] = slot;
            }
            chunks = [.. nav.Graph.Slots.Select(pair => pair.Key)];
            if (!nav.Walkers[0].At.IsNone)
                Assert.Equal(CellId.Of(nav.Graph.Position(nav.Walkers[0].At) - nav.Graph.Normal(nav.Walkers[0].At) * 0.01f, 16f), nav.Graph.Chunk(nav.Walkers[0].At.Slot)!.Cell);
            stalled = Vector3.Distance(lizard.Center, last) < 1e-4f ? stalled + 1 : 0;
            longestStall = Math.Max(longestStall, stalled);
            last = lizard.Center;
            Assert.True(nav.Granted <= nav.Budget.Expansions);
            Assert.InRange(lizard.Center.Y, 0f, 1f);
        }
        output.WriteLine($"arrived at tick {world.Tick} at {lizard.Center}; the chunk set changed {changes} times, {nav.ChunksBuilt} chunks built, longest stall {longestStall} ticks");
        Assert.True(world.Get<Seeker>()!.Arrived, $"the lizard is at {lizard.Center} after {world.Tick} ticks");
        // From the hall through the door into the corridor: three cells along x.
        Assert.InRange(lizard.Center.X, 19f, 21f);
        Assert.True(changes >= 2, "the chunk set never changed, so this test shows nothing");
        // It keeps walking while chunks come and go: a change costs it a few ticks at most.
        Assert.True(longestStall < 30, $"the lizard stood still for {longestStall} ticks");
    }

    [Fact]
    public void ALoaderTenTimesSlowerChangesNoTickOfTheCrawl()
    {
        using var fast = OpenWorld.Rooms();
        using var slow = OpenWorld.Rooms(slowdown: 10);
        using var first = CrawlGame.Instance.NewWorld(fast);
        using var second = CrawlGame.Instance.NewWorld(slow);
        var expected = Crawl(first);
        var actual = Crawl(second);
        Assert.Equal(expected.Hashes, actual.Hashes);
        Assert.Equal(expected.State, actual.State);
        Assert.Contains("nav.slot.", expected.State);
        // The lizard is slow, so a loader ten times slower may still keep up; one that is certainly late gives the same ticks.
        using var late = OpenWorld.Rooms(slowdown: 400);
        using var third = CrawlGame.Instance.NewWorld(late);
        var delayed = Crawl(third);
        Assert.Equal(expected.Hashes, delayed.Hashes);
        Assert.True(late.Cells.Waits > 0, "the slow loader was never late, so this test shows nothing");
    }

    [Fact]
    public void TheCrawlCanBeExportedAtAnyTickAndContinued()
    {
        using var rooms = OpenWorld.Rooms();
        using var whole = CrawlGame.Instance.NewWorld(rooms);
        var expected = Crawl(whole, 900).State;
        foreach (var split in (ReadOnlySpan<int>)[0, 1, 2, 130, 421, 700])
        {
            using var first = CrawlGame.Instance.NewWorld(rooms);
            var state = Crawl(first, split).State;
            using var second = CrawlGame.Instance.Bind(rooms, CrawlGame.Instance.ImportState(state));
            Assert.Equal(state, second.ExportState());
            Assert.Equal(expected, Crawl(second, 900).State);
        }
    }

    /// <summary>
    /// The scene's chunk length means nothing in a streamed world, so one that is no valid chunk (160 cells) must not get
    /// into the state: a state exported before the first step (a feedback entry recorded at once) reads back.
    /// </summary>
    [Fact]
    public void AStateExportedBeforeTheFirstStepReadsBackWhateverChunkTheSceneWrote()
    {
        var game = CrawlGame.Instance;
        using var rooms = OpenWorld.Rooms();
        using var whole = game.Bind(rooms, game.CreateWorld(1, FixedTimestep.DefaultTickRate, new NavBuildParams { Chunk = 40f }));
        var start = whole.ExportState();
        using var second = game.Bind(rooms, game.ImportState(start));
        Assert.Equal(start, second.ExportState());
        Assert.Equal(Crawl(whole, 200).State, Crawl(second, 200).State);
        // And the chunk the scene wrote changes nothing once the stream is connected.
        using var plain = game.NewWorld(rooms);
        Assert.Equal(Crawl(plain, 200).State, second.ExportState());
    }

    /// <summary>
    /// A body too wide for the main grid goes the same way on a grid of its own: that grid's chunks follow the cells too,
    /// a late loader changes nothing, and the crawl goes on from a state.
    /// </summary>
    [Fact]
    public void AWideBodyCrawlsOnItsOwnGridWhateverTheLoaderAndTheBreaks()
    {
        var game = CrawlGame.Instance;
        World Wide() => game.CreateWorld(1, FixedTimestep.DefaultTickRate, new NavBuildParams(), EngineScenes.Lizard with { NavRadius = 0.8f, NavGrid = "big" }, new NavGridParams("big", 0.5f, 4));
        using var rooms = OpenWorld.Rooms();
        using var whole = game.Bind(rooms, Wide());
        var expected = Crawl(whole);
        var nav = whole.Nav;
        Assert.Equal(16f, nav.Grids[1].Build.Chunk);
        Assert.NotEmpty(nav.Grids[1].Graph.Slots);
        Assert.All(nav.Grids[1].Graph.Slots, pair => Assert.Equal(CellPhase.Active, whole.Get<WorldStream>()!.Cells[pair.Key].Phase));
        Assert.True(whole.Field.Creatures[0].Chunks[0].Position.X > 1f, $"through the door by now, not at {whole.Field.Creatures[0].Chunks[0].Position}");
        using var late = OpenWorld.Rooms(slowdown: 400);
        using var second = game.Bind(late, Wide());
        Assert.Equal(expected.Hashes, Crawl(second).Hashes);
        Assert.True(late.Cells.Waits > 0, "the slow loader was never late, so this test shows nothing");
        foreach (var split in (ReadOnlySpan<int>)[0, 1, 421])
        {
            using var first = game.Bind(rooms, Wide());
            var state = Crawl(first, split).State;
            using var resumed = game.Bind(rooms, game.ImportState(state));
            Assert.Equal(state, resumed.ExportState());
            Assert.Equal(expected.Hashes[899], Crawl(resumed, 900).Hashes[^1]);
        }
        // Cells of 16 m are too short for voxels of 1 m.
        using var coarse = game.Bind(rooms, game.CreateWorld(1, FixedTimestep.DefaultTickRate, new NavBuildParams(), EngineScenes.Lizard, new NavGridParams("huge", 1f, 4)));
        Assert.Throws<FormatException>(() => Crawl(coarse, 2));
    }

    [Fact]
    public void EditedSolidsGiveNewChunksWithoutAnybodyAsking()
    {
        using var folder = new WorldFolder();
        var top = new Vector3(-5.2f, 1.2f, -5f);
        Dictionary<CellId, ulong> before;
        using (var rooms = folder.Open())
        {
            using var world = CrawlGame.Instance.NewWorld(rooms);
            Crawl(world, 2);
            var graph = world.Nav.Graph;
            before = graph.Slots.ToDictionary(pair => pair.Key, pair => graph.Chunk(pair.Value)!.ContentHash);
            Assert.Equal(1.2f, graph.Position(graph.Nearest(top, Vector3.UnitY)).Y);
        }
        // The crate grows to 2 m: the next world that loads the cell gets a chunk with the new top, the others stay.
        folder.Replace("hall.scene", "entity.hall_crate_1.collider.size = 1.2 1.2 1.2", "entity.hall_crate_1.collider.size = 1.2 2.8 1.2");
        using var edited = folder.Open();
        using var again = CrawlGame.Instance.NewWorld(edited);
        Crawl(again, 2);
        var changed = again.Nav.Graph;
        Assert.DoesNotContain(changed.Nodes, node => changed.Class(node) == SurfaceClass.Ground && Vector3.Distance(changed.Position(node), top) < 0.5f);
        Assert.Equal(2f, changed.Position(changed.Nearest(top with { Y = 2f }, Vector3.UnitY)).Y);
        var after = changed.Slots.ToDictionary(pair => pair.Key, pair => changed.Chunk(pair.Value)!.ContentHash);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        var different = before.Keys.Where(cell => before[cell] != after[cell]).ToArray();
        // The crate is centered at 0.6 m, so it also grew down through the floor into the cell below.
        Assert.Equal([new CellId(-1, -1, -1), new CellId(-1, 0, -1)], different.Order());
    }

    [Fact]
    public void AReplayOfTheCrawlReachesTheRecordedHashWithASlowLoader()
    {
        var game = CrawlGame.Instance;
        var scene = new ReplayScene(OpenWorld.ThreeRooms, 7);
        using var recording = OpenWorld.Rooms();
        using var world = game.NewWorld(recording);
        var recorder = new ReplayRecorder(world.TickRate);
        while (world.Tick < 600)
            recorder.Step(world, InputFrame.Neutral(game.Input));
        var clip = recorder.Export(world, game).InScene(scene);
        using var slow = OpenWorld.Rooms(slowdown: 10);
        var parsed = Replay.Parse(game, clip.ToText());
        using var again = game.Bind(slow, parsed.CreateStartWorld(game));
        foreach (var input in parsed.Inputs)
            again.Step(input);
        Assert.Equal(clip.EndHash, again.ComputeHash());
        Assert.Equal(world.ExportState(), again.ExportState());
    }
}
