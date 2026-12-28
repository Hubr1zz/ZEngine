using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// Paths by body size (docs/S8攀爬导航.md section 11): a wall across a room with a narrow gap, and a wide one farther off
/// or none. The body plans are the lizard's with another <c>nav.radius</c>, walking on ground only unless said otherwise.
/// </summary>
internal static class SizeRooms
{
    public const float Narrow = 0.6f;
    public const float Small = 0.1f;
    public const float Big = 0.45f;

    /// <summary>The start and the goal lie opposite each other, with the narrow gap between them.</summary>
    public static readonly Vector3 Start = new(-3f, 0f, 0f);

    public static readonly Vector3 Goal = new(3f, 0f, 0f);

    public static CreaturePlan Body(float radius, string grid = NavGrid.MainName) => EngineScenes.Walker() with { NavRadius = radius, NavGrid = grid };

    /// <summary>A 12 m room cut in two by a wall at x = 0 with a gap <paramref name="gap"/> wide around z = 0 and, when <paramref name="door"/>, one of 2 m at z = 3.5.</summary>
    public static TerrainDesc Terrain(float gap = Narrow, bool door = true, float thick = 0.5f, float height = 3f)
    {
        var blocks = new List<TerrainBlock>();
        void Wall(float from, float to) => blocks.Add(new TerrainBlock(new Vector3(0f, height / 2f, (from + to) / 2f), new Vector3(thick, height, to - from)));
        Wall(-6f, -gap / 2f);
        Wall(gap / 2f, door ? 2.5f : 6f);
        if (door)
            Wall(4.5f, 6f);
        return new TerrainDesc { Seed = 1, Size = 12f, Cell = 0.5f, Blocks = [.. blocks] };
    }

    public static CreatureSetup Setup(TerrainDesc terrain, CreaturePlan[] plans, float chunk = 16f, params NavGridParams[] grids)
    {
        var nav = new NavSetup(new NavBuildParams { Chunk = chunk }, new NavBudgetParams(100000, 100000, 100000), [.. Enumerable.Range(0, plans.Length)]) { Grids = [.. grids] };
        // Facing the wall, side by side.
        return new CreatureSetup(terrain, [.. plans], [.. plans.Select((_, k) => new CreatureSpawn(k, new Vector2(Start.X - k * 1.2f, Start.Z), MathF.PI / 2f))], nav);
    }

    public static World World(TerrainDesc terrain, params CreaturePlan[] plans) => EngineScenes.FieldWorld(Setup(terrain, plans));

    /// <summary>Whether a point is in the wall's plane, and there in the narrow gap.</summary>
    public static bool InNarrow(Vector3 position) => MathF.Abs(position.X) < 0.25f && MathF.Abs(position.Z) < 1f;

    public static bool InDoor(Vector3 position) => MathF.Abs(position.X) < 0.25f && position.Z is > 2.5f and < 4.5f;
}

/// <summary>Sends every creature to the goal on the other side of the wall and remembers where it went. No state.</summary>
internal sealed class SizeDriver : ICreatureDriver
{
    private readonly CreatureField _field;

    public SizeDriver(World world)
    {
        _field = world.Field;
        _field.Driver = this;
        Paths = [.. _field.Nav!.Walkers.Select(_ => new List<Vector3>())];
        Arrived = new bool[Paths.Length];
    }

    public List<Vector3>[] Paths { get; }

    public bool[] Arrived { get; }

    public void Think(CreatureField field, World world, InputFrame input)
    {
        var nav = field.Nav!;
        for (var k = 0; k < nav.Walkers.Length; k++)
        {
            var creature = field.Creatures[nav.Walkers[k].Creature];
            nav.Seek(nav.Walkers[k], creature, nav.NodeFor(creature.PlanIndex, SizeRooms.Goal, Vector3.UnitY));
            Paths[k].Add(creature.Chunks[0].Position);
        }
        nav.SplitBudget(world.Tick);
    }

    public Vector3 Act(Handle creature, ISurfaceQuery query)
    {
        var nav = _field.Nav!;
        var walker = nav.WalkerOf(creature)!;
        nav.Expand(walker);
        Arrived[creature.Index] = nav.Arrived(walker, _field.Creatures[creature], 0.5f);
        return Arrived[creature.Index] ? Vector3.Zero : nav.Steer(walker, _field.Creatures[creature]);
    }
}

/// <summary>What a node says about how big a body fits on it, and the ways bodies of different sizes find.</summary>
public sealed class NavSizeTests
{
    // Cost of every node from the goal at the finest level, portals included: exact for the links the graph has.
    private static HashSet<(Vector3, Vector3)> Reachable(NavGraph graph, CreaturePlan plan, Vector3 from)
    {
        var costs = new NavCostTable(plan, graph.Voxel);
        var start = graph.NearestFor(costs, from, Vector3.UnitY);
        Assert.True(costs.Legal(graph, start));
        var seen = new HashSet<NavNode> { start };
        var open = new Stack<NavNode>([start]);
        while (open.TryPop(out var node))
        {
            for (var k = 0; k < graph.EdgeCount(node); k++)
            {
                var edge = graph.Edge(node, k);
                if (costs.EdgeCost(graph, node, edge) >= 0 && seen.Add(edge.Target))
                    open.Push(edge.Target);
            }
        }
        return [.. seen.Select(node => (graph.Position(node), graph.Normal(node)))];
    }

    private static long Cost(World world, int plan)
    {
        var nav = world.Nav;
        var graph = nav.GridOf(plan).Graph;
        var from = nav.NodeFor(plan, SizeRooms.Start, Vector3.UnitY);
        var field = new PathField(graph, nav.Profile(plan));
        field.Begin(nav.NodeFor(plan, SizeRooms.Goal, Vector3.UnitY), from, -1);
        while (!field.Exhausted)
            field.Expand(1000);
        return field.Covers(from) ? field.Cost(from) : -1;
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.6f)]
    [InlineData(0.85f)]
    [InlineData(1.1f)]
    [InlineData(1.6f)]
    [InlineData(3f)]
    public void AGapIsAsWideAsItReallyIs(float gap)
    {
        using var world = SizeRooms.World(SizeRooms.Terrain(gap, false), SizeRooms.Body(SizeRooms.Small));
        var graph = world.Nav.Graph;
        var steps = graph.Nodes.Where(node => graph.Normal(node).Y > 0.9f && graph.Position(node).Y < 0.1f && MathF.Abs(graph.Position(node).X) < 0.2f && MathF.Abs(graph.Position(node).Z) < gap / 2f).Max(graph.Clearance);
        var radius = steps * graph.Voxel / NavChunkBuilder.ClearancePerVoxel;
        // Half the gap, rounded down to a step; the widest a node can say is one meter.
        Assert.InRange(radius, MathF.Min(gap / 2f, 1f) - 0.07f, MathF.Min(gap / 2f, 1f) + 0.01f);
    }

    [Fact]
    public void ALowTunnelStopsATallBody()
    {
        // The gap is wide, but a lintel 0.5 m above the floor covers it.
        var terrain = SizeRooms.Terrain(3f, false);
        terrain = terrain with { Blocks = terrain.Blocks.Add(new TerrainBlock(new Vector3(0f, 1.75f, 0f), new Vector3(0.5f, 2.5f, 3f))) };
        using var world = SizeRooms.World(terrain, SizeRooms.Body(0.2f), SizeRooms.Body(0.3f));
        Assert.True(Cost(world, 0) > 0);
        Assert.Equal(-1, Cost(world, 1));
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.25f)]
    public void TheSameGapLetsASmallBodyThroughAndSendsABigOneRound(float thick)
    {
        using var open = SizeRooms.World(SizeRooms.Terrain(thick: thick), SizeRooms.Body(SizeRooms.Small), SizeRooms.Body(SizeRooms.Big));
        using var closed = SizeRooms.World(SizeRooms.Terrain(door: false, thick: thick), SizeRooms.Body(SizeRooms.Small), SizeRooms.Body(SizeRooms.Big));
        // Straight on through the gap: 6 m. Round through the door: about 9 m.
        Assert.InRange(Cost(open, 0), 5_500, 7_000);
        Assert.InRange(Cost(open, 1), 8_000, 11_500);
        Assert.Equal(Cost(open, 0), Cost(closed, 0));
        Assert.Equal(-1, Cost(closed, 1));
    }

    [Fact]
    public void ABigClimberStillGetsRoundTheCornersOfARoom()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        var places = Reachable(graph, EngineScenes.Lizard with { NavRadius = SizeRooms.Big }, new Vector3(-2.6f, 0f, 0.4f));
        var goal = EngineScenes.RoomGoal(graph);
        // Floor, wall, underside of the slab: two inner corners.
        Assert.Contains((graph.Position(goal), graph.Normal(goal)), places);
    }

    [Theory]
    [InlineData(0.1f)]
    [InlineData(0.2f)]
    [InlineData(0.3f)]
    [InlineData(0.45f)]
    [InlineData(0.7f)]
    [InlineData(1f)]
    public void WhereABodyCanGoDoesNotDependOnTheChunks(float radius)
    {
        // Portals keep few of the crossings between two chunks; for every size they must keep a way where there is one.
        // The gap and the door lie on chunk borders of the small chunks, and clutter makes narrow places all over.
        var terrain = SizeRooms.Terrain();
        var blocks = terrain.Blocks.ToBuilder();
        for (var k = 0; k < 14; k++)
            blocks.Add(new TerrainBlock(new Vector3((k * 37 % 90 - 45) / 10f, 0.5f, (k * 53 % 100 - 50) / 10f), new Vector3(0.3f + k % 3 * 0.3f, 1f, 0.3f + k % 4 * 0.25f)));
        terrain = terrain with { Amplitude = 0.15f, Blocks = blocks.ToImmutable() };
        var plan = SizeRooms.Body(radius);
        var climber = EngineScenes.Lizard with { NavRadius = radius };
        using var large = EngineScenes.FieldWorld(SizeRooms.Setup(terrain, [plan], 16f));
        using var small = EngineScenes.FieldWorld(SizeRooms.Setup(terrain, [plan], 4f));
        Dictionary<(Vector3, Vector3), int> Clearances(NavGraph graph) => graph.Nodes.ToDictionary(node => (graph.Position(node), graph.Normal(node)), graph.Clearance);
        var expected = Clearances(large.Nav.Graph);
        var found = Clearances(small.Nav.Graph);
        Assert.Equal(expected.Count, found.Count);
        Assert.All(found, pair => Assert.Equal(expected[pair.Key], pair.Value));
        foreach (var body in (CreaturePlan[])[plan, climber])
        {
            var whole = Reachable(large.Nav.Graph, body, SizeRooms.Start);
            Assert.True(whole.Count > 100, $"{whole.Count} places");
            Assert.True(whole.SetEquals(Reachable(small.Nav.Graph, body, SizeRooms.Start)));
        }
    }

    [Fact]
    public void ChunksDoNotDependOnWhoBuildsThem()
    {
        var setup = SizeRooms.Setup(SizeRooms.Terrain(), [SizeRooms.Body(SizeRooms.Small)], 4f);
        using var world = EngineScenes.FieldWorld(setup);
        var build = world.Nav.Build;
        var (vertices, indices) = world.Field.Terrain.BuildMesh();
        var geometry = new TerrainNavGeometry(vertices, indices, build);
        var cells = geometry.Cells.ToArray();
        ulong[] Run(int threads)
        {
            using var pool = new WorkerPool(threads);
            var hashes = new ulong[cells.Length];
            pool.Run(new HashJob(cells, build, geometry, hashes), cells.Length, 1);
            return hashes;
        }
        Assert.Equal(Run(1), Run(8));
    }

    private readonly struct HashJob(CellId[] cells, NavBuildParams build, INavGeometry geometry, ulong[] hashes) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                hashes[i] = NavChunkBuilder.Build(cells[i], build, geometry).ContentHash;
        }
    }

    [Fact]
    public void BadSizesAndGridsAreRejected()
    {
        var terrain = SizeRooms.Terrain();
        // One meter is the widest the main grid can tell apart.
        using (var fits = SizeRooms.World(terrain, SizeRooms.Body(1f)))
            Assert.Equal(1f, fits.Nav.Grids[0].MaxRadius);
        var tooWide = Assert.Throws<FormatException>(() => SizeRooms.World(terrain, SizeRooms.Body(1.1f)));
        Assert.Contains("navigation_grid", tooWide.Message);
        Assert.Throws<FormatException>(() => SizeRooms.World(terrain, SizeRooms.Body(0.1f, "big")));
        Assert.Throws<FormatException>(() => EngineScenes.FieldWorld(SizeRooms.Setup(terrain, [SizeRooms.Body(0.1f)], 16f, new NavGridParams("main", 0.5f, 4))));
        Assert.Throws<FormatException>(() => EngineScenes.FieldWorld(SizeRooms.Setup(terrain, [SizeRooms.Body(0.1f)], 16f, new NavGridParams("big", 0.5f, 4), new NavGridParams("big", 1f, 4))));
        Assert.Throws<FormatException>(() => EngineScenes.FieldWorld(SizeRooms.Setup(terrain, [SizeRooms.Body(0.1f)], 16f, new NavGridParams("big", 0.3f, 4))));
    }

    [Fact]
    public void ASceneNamesItsGridsAndABodyFileChoosesOne()
    {
        var scene = EngineScenes.Scene("nav_room", "entity.coarse.navigation_grid.name = big\nentity.coarse.navigation_grid.cell = 0.5");
        using var world = EngineScenes.FieldWorld(EngineScenes.Setup(scene));
        Assert.Equal(["main", "big"], world.Nav.Grids.Select(grid => grid.Name));
        Assert.Same(world.Nav.Grids[0], world.Nav.GridOf(0));
        Assert.Equal(2f, world.Nav.Grids[1].MaxRadius);
        Assert.True(world.Nav.Grids[1].Graph.NodeCount * 3 < world.Nav.Grids[0].Graph.NodeCount);
    }
}

/// <summary>Creatures of different sizes on their way, and that nothing about it depends on threads or on a break in between.</summary>
public sealed class NavSizeWalkTests
{
    private const int Ticks = 1500;

    // A small body on the main grid, a big one on it, and one too big for it on a grid of its own.
    private static World Crowd(bool door = true) => EngineScenes.FieldWorld(SizeRooms.Setup(SizeRooms.Terrain(door: door), [SizeRooms.Body(SizeRooms.Small), SizeRooms.Body(SizeRooms.Big), SizeRooms.Body(0.8f, "big")], 8f, new NavGridParams("big", 0.5f, 4)));

    private static void Run(World world, int ticks)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(InputFrame.Neutral(FakeGame.Instance.Input));
    }

    [Fact]
    public void TheSmallOneTakesTheGapTheBigOnesTheDoor()
    {
        using var world = Crowd();
        var driver = new SizeDriver(world);
        Run(world, Ticks);
        Assert.Equal([true, true, true], driver.Arrived);
        Assert.Contains(driver.Paths[0], SizeRooms.InNarrow);
        Assert.DoesNotContain(driver.Paths[0], SizeRooms.InDoor);
        for (var k = 1; k < 3; k++)
        {
            Assert.DoesNotContain(driver.Paths[k], SizeRooms.InNarrow);
            Assert.Contains(driver.Paths[k], SizeRooms.InDoor);
        }
    }

    [Fact]
    public void WithoutADoorTheBigOnesKnowThereIsNoWay()
    {
        using var world = Crowd(false);
        var driver = new SizeDriver(world);
        Run(world, Ticks);
        Assert.Equal([true, false, false], driver.Arrived);
        for (var k = 1; k < 3; k++)
        {
            var walker = world.Nav.Walkers[k];
            Assert.True(walker.Field.Exhausted && !walker.Field.Covers(walker.At));
            Assert.InRange(Vector3.Distance(driver.Paths[k][0], driver.Paths[k][^1]), 0f, 0.5f);
        }
    }

    [Fact]
    public void ThreadsAndABreakInBetweenChangeNothing()
    {
        string Straight(int threads)
        {
            using var world = Crowd();
            _ = new SizeDriver(world);
            world.Field.Parallelism = threads;
            Run(world, 600);
            return world.ExportState();
        }
        var single = Straight(1);
        Assert.Equal(single, Straight(8));
        Assert.Contains("nav.grid_count = 1", single);
        Assert.Contains("nav.grid.1.name = big", single);
        using var half = Crowd();
        _ = new SizeDriver(half);
        Run(half, 250);
        using var resumed = FakeGame.Instance.ImportState(half.ExportState());
        _ = new SizeDriver(resumed);
        Run(resumed, 350);
        Assert.Equal(single, resumed.ExportState());
    }
}
