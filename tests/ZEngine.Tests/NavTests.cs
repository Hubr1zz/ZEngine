using System.Diagnostics;
using Xunit.Abstractions;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// Shared setup for the engine's creature and S8 navigation tests: scene and body files of the prototype game read as
/// plain data (terrain, plans, spawns, navigation; the game's own components are left out), worlds that hold only a
/// <see cref="CreatureField"/> with creature 0 as the one nav walker and no driver.
/// </summary>
internal static class EngineScenes
{
    public const string LizardFile = "games/Proto/assets/creatures/lizard.params";
    public const string HexapodFile = "games/Proto/assets/creatures/hexapod.params";
    public const string SnakeFile = "games/Proto/assets/creatures/snake.params";

    /// <summary>Turns navigation on in a scene that has none, with the room's settings.</summary>
    public const string Navigation = "entity.terrain.navigation.cell = 0.25";

    /// <summary>Goal point of the platform setup: on the ground beside the platform.</summary>
    public static readonly Vector3 PlatformGoal = new(3f, 0f, 0f);

    public static string Root { get; } = FindRoot();

    public static ParamFile Load(string relative) => ParamFile.Load(Path.Combine(Root, relative));

    public static CreaturePlan Lizard => CreaturePlan.FromFile(Load(LizardFile));

    /// <summary>Scene <paramref name="scene"/> of games/Proto.Tests/Scenes with <paramref name="extra"/> lines changed (<see cref="TestScenes.Edit"/>), without the game's components.</summary>
    public static ComposedScene Scene(string scene, string extra = "")
    {
        var text = File.ReadAllText(Path.Combine(Root, "games", "Proto.Tests", "Scenes", scene + ".scene"));
        return TestScenes.Compose(TestScenes.Edit(text, "-entity.lizard.behavior.\n-entity.lizard.chaser.\n-entity.lizard_goal\n" + extra));
    }

    /// <summary>The engine part of a scene; with navigation, creature 0 is the one walker.</summary>
    public static CreatureSetup Setup(ComposedScene scene)
    {
        var setup = CreatureSetup.FromScene(scene, Load);
        if (setup.Nav == null)
            return setup;
        return setup with { Nav = setup.Nav with { Walkers = [0] } };
    }

    /// <summary>A world of the fake game's layout holding only the field of <paramref name="setup"/> (no driver: the creatures stand still).</summary>
    public static World FieldWorld(CreatureSetup setup, ulong seed = 1)
    {
        var world = new World(seed, FixedTimestep.DefaultTickRate, FakeGame.Instance.Input);
        world.AddModule(CreatureField.Create(setup));
        return world;
    }

    /// <summary>The nav room (floor, a wall, a slab overhead) with <paramref name="extra"/> lines changed.</summary>
    public static World Room(string extra = "") => FieldWorld(Setup(Scene("nav_room", extra)));

    /// <summary>The node of the room's goal point: on the underside of the slab.</summary>
    public static NavNode RoomGoal(NavGraph graph) => graph.Nearest(new Vector3(0f, 2f, 0.4f), Vector3.Zero);

    /// <summary>A body that only walks on ground: no walls, no ceilings.</summary>
    public static CreaturePlan Walker(bool requireReturn = false) => Lizard with
    {
        NavSurfaceUse = [NavUse.Allowed, NavUse.Forbidden, NavUse.Forbidden],
        NavRequireReturn = requireReturn,
    };

    /// <summary>Flat ground with a 3 x 2 x 3 m platform at the origin; creature 0 (the walker) starts on top.</summary>
    public static CreatureSetup Platform(CreaturePlan plan)
    {
        var terrain = new TerrainDesc { Seed = 1, Size = 10f, Cell = 0.5f, Blocks = [new TerrainBlock(new Vector3(0f, 1f, 0f), new Vector3(3f, 2f, 3f))] };
        var nav = new NavSetup(new NavBuildParams(), new NavBudgetParams(100000, 100000, 100000), [0]);
        return new CreatureSetup(terrain, [plan], [new CreatureSpawn(0, Vector2.Zero, 0f)], nav);
    }

    /// <summary>Flat ground of <paramref name="size"/> m in chunks of <paramref name="chunk"/> m; creature 0 (the walker) starts in the middle.</summary>
    public static CreatureSetup Plain(CreaturePlan plan, float size, float chunk)
    {
        var terrain = new TerrainDesc { Seed = 1, Size = size, Cell = 0.5f };
        var nav = new NavSetup(new NavBuildParams { Chunk = chunk }, new NavBudgetParams(100000, 100000, 100000), [0]);
        return new CreatureSetup(terrain, [plan], [new CreatureSpawn(0, Vector2.Zero, 0f)], nav);
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("repository root (ZEngine.slnx) not found");
    }
}

/// <summary>The creature field of a world and its navigation (engine test worlds hold no other module that matters).</summary>
internal static class EngineWorlds
{
    extension(World world)
    {
        public CreatureField Field => world.Get<CreatureField>() ?? throw new InvalidOperationException("the world has no creature field");

        public NavSystem Nav => world.Field.Nav ?? throw new InvalidOperationException("the creature field has no navigation");

        public HerdBrain Herd => world.Get<HerdBrain>() ?? throw new InvalidOperationException("the world has no herd");
    }

    extension(NavGraph graph)
    {
        /// <summary>The link from <paramref name="from"/> to <paramref name="to"/>, or null.</summary>
        public NavEdge? FindEdge(NavNode from, NavNode to)
        {
            for (var k = 0; k < graph.EdgeCount(from); k++)
            {
                if (graph.Edge(from, k).Target == to)
                    return graph.Edge(from, k);
            }
            return null;
        }

        /// <summary>Content hashes of the chunks in cell order.</summary>
        public ulong[] Hashes() => [.. graph.Slots.Select(pair => graph.Chunk(pair.Value)!.ContentHash)];
    }
}

/// <summary>The chunks of the surface layer built from level geometry: ground, walls, ceilings, corners, edges, and the portals between chunks.</summary>
public sealed class NavChunkTests
{
    private const string LowerWall = "entity.wall.transform.position = 2 0.75 0\nentity.wall.terrain_block.size = 0.5 1.5 6\nentity.wall_ceiling.transform.position = 0.25 1.75 0";

    [Fact]
    public void RoomHasGroundWallAndCeilingNodesOnTheRealSurface()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        var terrain = world.Field.Terrain;
        // The 12 m room around the origin lies in all eight 16 m chunks that meet there.
        Assert.Equal(8, graph.ChunkCount);
        var counts = new int[3];
        foreach (var node in graph.Nodes)
        {
            counts[(int)graph.Class(node)]++;
            var position = graph.Position(node);
            Assert.True(MathF.Abs(terrain.SignedDistance(position)) < 1e-4f, $"node {node} at {position} is off the surface");
            Assert.True(terrain.SignedDistance(position + graph.Normal(node) * 0.05f) > 0.04f, $"node {node} at {position} does not face open space");
            if (graph.Class(node) != SurfaceClass.Ceiling)
                continue;
            // The only ceiling is the underside of the slab (y = 2), clear of the wall it rests on.
            Assert.Equal(2f, position.Y);
            Assert.InRange(position.X, -1.75f, 1.75f);
            Assert.Equal(-Vector3.UnitY, graph.Normal(node));
        }
        Assert.True(counts[0] > 2000 && counts[1] > 400 && counts[2] > 200, $"ground {counts[0]}, wall {counts[1]}, ceiling {counts[2]}");
        // Floor under the wall block is buried: no node there.
        Assert.DoesNotContain(graph.Nodes, node => graph.Position(node) is { Y: 0f, X: > 1.8f and < 2.2f, Z: > -2.9f and < 2.9f });
    }

    [Fact]
    public void LinksAreSymmetricCornersAreClassifiedAndChunksMeetAtPortals()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        var kinds = new int[4];
        var floorToWall = false;
        var wallToCeiling = false;
        var wallToTop = false;
        var crossings = 0;
        foreach (var node in graph.Nodes)
        {
            var count = graph.EdgeCount(node);
            Assert.InRange(count, 2, 16);
            for (var k = 0; k < count; k++)
            {
                var edge = graph.Edge(node, k);
                var to = edge.Target;
                // Every chunk of a terrain is attached, so every crossing finds its other side.
                Assert.False(to.IsNone, $"link {k} of {node} leads nowhere");
                kinds[(int)edge.Kind]++;
                Assert.InRange(edge.Length, (int)(Vector3.Distance(graph.Position(node), graph.Position(to)) * 1000f), 4100);
                var back = graph.FindEdge(to, node);
                Assert.True(back != null, $"link {node} -> {to} has no way back");
                Assert.Equal(edge.Kind, back.Value.Kind);
                Assert.Equal(edge.Length, back.Value.Length);
                if (to.Slot != node.Slot)
                {
                    crossings++;
                    Assert.True(graph.Chunk(node.Slot)!.IsPortal(node.Index) && graph.Chunk(to.Slot)!.IsPortal(to.Index));
                }
                var (from, target) = (graph.Class(node), graph.Class(to));
                floorToWall |= edge.Kind == LinkKind.Concave && from == SurfaceClass.Ground && target == SurfaceClass.Wall;
                wallToCeiling |= edge.Kind == LinkKind.Concave && from == SurfaceClass.Wall && target == SurfaceClass.Ceiling;
                wallToTop |= edge.Kind == LinkKind.Convex && from == SurfaceClass.Wall && target == SurfaceClass.Ground;
                if (from == target && from != SurfaceClass.Wall)
                    Assert.Equal(LinkKind.Surface, edge.Kind);
            }
        }
        Assert.True(floorToWall && wallToCeiling && wallToTop, $"floor-wall {floorToWall}, wall-ceiling {wallToCeiling}, wall-top {wallToTop}");
        Assert.Equal(0, kinds[(int)LinkKind.Drop]);
        Assert.True(crossings >= 40 && graph.PortalCount >= 40 && graph.PortalCount <= crossings, $"{crossings} crossings, {graph.PortalCount} portal nodes");
    }

    [Fact]
    public void BumpyGroundIsOneWalkableSurface()
    {
        using var world = EngineScenes.FieldWorld(EngineScenes.Setup(EngineScenes.Scene("lizard_bumpy", EngineScenes.Navigation)));
        var graph = world.Nav.Graph;
        var terrain = world.Field.Terrain;
        Assert.True(graph.NodeCount > 2000);
        foreach (var node in graph.Nodes)
        {
            Assert.Equal(SurfaceClass.Ground, graph.Class(node));
            Assert.True(MathF.Abs(terrain.SignedDistance(graph.Position(node))) < 1e-3f);
            Assert.True(Vector3.Dot(graph.Normal(node), terrain.HeightAndNormal(graph.Position(node).X, graph.Position(node).Z).Normal) > 0.9f);
        }
        var reach = NavReachability.Compute(graph, new NavCostTable(EngineScenes.Walker(), graph.Voxel));
        Assert.Equal(1, reach.SetCount);
        Assert.Equal(graph.NodeCount, reach.SetSize(1));
    }

    [Fact]
    public void NearestPrefersTheFaceTheBodyStandsOn()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        // In the corner of floor and wall, 10 cm from both.
        var corner = new Vector3(1.65f, 0.1f, 0.4f);
        Assert.Equal(SurfaceClass.Ground, graph.Class(graph.Nearest(corner, Vector3.UnitY)));
        Assert.Equal(SurfaceClass.Wall, graph.Class(graph.Nearest(corner, -Vector3.UnitX)));
        Assert.True(graph.Nearest(new Vector3(-4f, 1.2f, 4f), Vector3.UnitY).IsNone);
    }

    [Fact]
    public void ChunkBytesRoundTripAndDamagedBytesAreRejected()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        foreach (var (_, slot) in graph.Slots)
        {
            var chunk = graph.Chunk(slot)!;
            var bytes = chunk.ToBytes();
            var copy = NavChunk.FromBytes(bytes);
            Assert.Equal(bytes, copy.ToBytes());
            Assert.Equal(chunk.ContentHash, copy.ContentHash);
            Assert.Throws<InvalidDataException>(() => NavChunk.FromBytes(bytes[..(bytes.Length / 2)]));
            Assert.Throws<InvalidDataException>(() => NavChunk.FromBytes([.. bytes, 0]));
        }
    }

    [Fact]
    public void AChunkIsAFunctionOfTheGeometryAroundItAlone()
    {
        using var world = EngineScenes.Room();
        var nav = world.Nav;
        var (vertices, indices) = world.Field.Terrain.BuildMesh();
        var geometry = new TerrainNavGeometry(vertices, indices, nav.Build);
        // Built one by one, in any order: the same chunks the world got.
        foreach (var (cell, slot) in nav.Graph.Slots.Reverse())
            Assert.Equal(nav.Graph.Chunk(slot)!.ContentHash, NavChunkBuilder.Build(cell, nav.Build, geometry).ContentHash);
    }

    [Fact]
    public void ChangedGeometryGivesNewChunksAndUnchangedGeometryTheSame()
    {
        ulong[] original;
        using (var first = EngineScenes.Room())
            original = first.Nav.Graph.Hashes();
        using (var again = EngineScenes.Room())
        {
            Assert.Equal(0, again.Nav.ChunksBuilt);
            Assert.Equal(original, again.Nav.Graph.Hashes());
        }
        // The wall and the slab on it come down by half a meter: nobody tells navigation, the next world builds anew.
        using var changed = EngineScenes.Room(LowerWall);
        var graph = changed.Nav.Graph;
        Assert.NotEqual(original, graph.Hashes());
        var ceilings = graph.Nodes.Where(node => graph.Class(node) == SurfaceClass.Ceiling).ToArray();
        Assert.NotEmpty(ceilings);
        Assert.All(ceilings, node => Assert.Equal(1.5f, graph.Position(node).Y));
    }

    [Fact]
    public void BuildParametersDecideTheChunks()
    {
        using var coarse = EngineScenes.Room("entity.terrain.navigation.cell = 0.5");
        using var fine = EngineScenes.Room();
        using var small = EngineScenes.Room("entity.terrain.navigation.chunk = 4");
        Assert.True(fine.Nav.Graph.NodeCount > coarse.Nav.Graph.NodeCount * 3);
        Assert.Equal(fine.Nav.Graph.NodeCount, small.Nav.Graph.NodeCount);
        Assert.True(small.Nav.Graph.ChunkCount > 10 && small.Nav.Graph.PortalCount > fine.Nav.Graph.PortalCount * 3 / 2, $"{small.Nav.Graph.ChunkCount} chunks, {small.Nav.Graph.PortalCount} against {fine.Nav.Graph.PortalCount} portal nodes");
        Assert.Throws<FormatException>(() => EngineScenes.Room("entity.terrain.navigation.chunk = 3.9"));
    }
}

/// <summary>Costs per body plan, the two-level backward incremental search, and reachability.</summary>
public sealed class PathFieldTests
{
    private static (long Cost, List<NavNode> Path) Solve(NavGraph graph, CreaturePlan plan, NavNode from, NavNode goal)
    {
        var field = new PathField(graph, NavProfile.Create(graph, new NavCostTable(plan, graph.Voxel)));
        var path = new List<NavNode>();
        var at = from;
        long cost = -1;
        // What NavSystem.Seek does: a new generation whenever the way leaves the chunks searched node by node.
        for (var generation = 0; generation < 200; generation++)
        {
            var exit = field.Exit(at);
            field.Begin(goal, at, exit.IsNone ? -1 : exit.Slot);
            while (!field.Exhausted)
                field.Expand(500);
            if (!field.Covers(at))
                return (-1, path);
            if (generation == 0)
                cost = field.Cost(at);
            Assert.True(field.Walkable(at));
            while (at != goal && field.IsFine(field.Next(at).Slot))
            {
                path.Add(at);
                at = field.Next(at);
            }
            if (at != goal)
                continue;
            path.Add(at);
            return (cost, path);
        }
        throw new InvalidOperationException("the way never arrives");
    }

    // Plain Bellman-Ford relaxation over every link to a fixed point.
    private static Dictionary<NavNode, long> Reference(NavGraph graph, NavCostTable costs, NavNode goal)
    {
        var reference = new Dictionary<NavNode, long> { [goal] = 0 };
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var node in graph.Nodes)
            {
                for (var k = 0; k < graph.EdgeCount(node); k++)
                {
                    var edge = graph.Edge(node, k);
                    var step = costs.EdgeCost(graph, node, edge);
                    if (step < 0 || !reference.TryGetValue(edge.Target, out var beyond) || (reference.TryGetValue(node, out var known) && beyond + step >= known))
                        continue;
                    reference[node] = beyond + step;
                    changed = true;
                }
            }
        }
        return reference;
    }

    [Fact]
    public void RouteToTheCeilingGoesFloorWallCeilingAndCostsFollowThePlan()
    {
        using var world = EngineScenes.Room();
        var nav = world.Field.Nav!;
        var graph = nav.Graph;
        var agent = nav.Walkers[0];
        var goal = EngineScenes.RoomGoal(graph);
        var (cost, path) = Solve(graph, EngineScenes.Lizard, agent.Home, goal);
        Assert.Equal(goal, path[^1]);
        var classes = path.Select(graph.Class).ToArray();
        var firstWall = Array.IndexOf(classes, SurfaceClass.Wall);
        var firstCeiling = Array.IndexOf(classes, SurfaceClass.Ceiling);
        Assert.True(firstWall > 0 && firstCeiling > firstWall, string.Join(' ', classes));
        Assert.All(classes[..firstWall], kind => Assert.Equal(SurfaceClass.Ground, kind));
        Assert.All(classes[firstCeiling..], kind => Assert.Equal(SurfaceClass.Ceiling, kind));
        // About 4 m of floor, 2 m of wall at 1.3, 1.9 m of ceiling at 2, two inner corners at 0.15 m: around 10.9 m.
        Assert.InRange(cost, 10_000, 12_500);
        // Dearer walls make the same route dearer; a plan that dislikes ceilings pays the penalty exactly once per ceiling link.
        var (dearWalls, _) = Solve(graph, EngineScenes.Lizard with { NavSurfaceCost = [1f, 3f, 2f] }, agent.Home, goal);
        Assert.True(dearWalls > cost + 2_500);
        var (unwanted, unwantedPath) = Solve(graph, EngineScenes.Lizard with { NavSurfaceUse = [NavUse.Allowed, NavUse.Allowed, NavUse.Unwanted] }, agent.Home, goal);
        var ceilingLinks = unwantedPath.Skip(1).Count(node => graph.Class(node) == SurfaceClass.Ceiling);
        Assert.Equal(ceilingLinks, unwanted / NavCostTable.UnwantedPenalty);
        Assert.True(ceilingLinks <= classes.Count(kind => kind == SurfaceClass.Ceiling));
        var (forbidden, _) = Solve(graph, EngineScenes.Lizard with { NavSurfaceUse = [NavUse.Allowed, NavUse.Allowed, NavUse.Forbidden] }, agent.Home, goal);
        Assert.Equal(-1, forbidden);
        var (tooTall, _) = Solve(graph, EngineScenes.Lizard with { NavClearance = 2.5f }, agent.Home, goal);
        Assert.Equal(-1, tooTall);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(4)]
    public void BothLevelsGiveExactShortestPathsWhateverTheBudgetSplit(int chunk)
    {
        using var world = EngineScenes.Room($"entity.terrain.navigation.chunk = {chunk}");
        var graph = world.Nav.Graph;
        var profile = world.Nav.Profile(0);
        var goal = EngineScenes.RoomGoal(graph);
        var anchor = world.Nav.Walkers[0].Home;
        var reference = Reference(graph, profile.Costs, goal);
        var whole = new PathField(graph, profile);
        whole.Begin(goal, anchor, -1);
        whole.Expand(long.MaxValue);
        var pieces = new PathField(graph, profile);
        pieces.Begin(goal, anchor, -1);
        for (var budget = 1; !pieces.Exhausted; budget = budget % 7 + 1)
            pieces.Expand(budget);
        Assert.Equal(whole.Pops, pieces.Pops);
        var walkable = 0;
        var overPortals = 0;
        foreach (var node in graph.Nodes)
        {
            // In the chunks of the goal and of the creature every node is reached; elsewhere the portal nodes alone.
            var expected = whole.IsFine(node.Slot) || graph.Chunk(node.Slot)!.IsPortal(node.Index);
            Assert.Equal(expected, whole.Covers(node));
            if (!expected)
                continue;
            Assert.Equal(reference[node], whole.Cost(node));
            Assert.Equal(whole.Cost(node), pieces.Cost(node));
            Assert.Equal(whole.Next(node), pieces.Next(node));
            Assert.Equal(whole.IsFine(node.Slot), whole.Walkable(node));
            if (whole.Walkable(node))
                walkable++;
            else
                overPortals++;
        }
        Assert.True(walkable > 100, $"{walkable} nodes reached node by node");
        Assert.True(overPortals > 0);
    }

    [Fact]
    public void AWayThroughManyChunksIsFoundChunkByChunkAndIsNearlyStraight()
    {
        using var world = EngineScenes.FieldWorld(EngineScenes.Plain(EngineScenes.Walker(), 40f, 4f));
        var graph = world.Nav.Graph;
        Assert.Equal(100, graph.ChunkCount);
        var from = graph.Nearest(new Vector3(-19f, 0f, -17f), Vector3.UnitY);
        var goal = graph.Nearest(new Vector3(18f, 0f, 13f), Vector3.UnitY);
        var (cost, path) = Solve(graph, EngineScenes.Walker(), from, goal);
        Assert.Equal(Reference(graph, new NavCostTable(EngineScenes.Walker(), graph.Voxel), goal)[from], cost);
        Assert.Equal(goal, path[^1]);
        Assert.All(path.Zip(path.Skip(1)), link => Assert.True(graph.FindEdge(link.First, link.Second) != null));
        // Chunks are crossed at one portal per four voxels of boundary, so the way bends a little toward them.
        var straight = Vector3.Distance(graph.Position(from), graph.Position(goal)) * 1000f;
        Assert.InRange(cost, straight, straight * 1.15f);
    }

    [Fact]
    public void TheSearchHeadsForTheCreatureFirst()
    {
        using var world = EngineScenes.Room();
        var graph = world.Nav.Graph;
        var agent = world.Nav.Walkers[0];
        var field = new PathField(graph, world.Nav.Profile(0));
        // Across open floor, 5 m apart: the wave should run along the line between them, not flood the room.
        field.Begin(graph.Nearest(new Vector3(-5f, 0f, -4f), Vector3.UnitY), agent.Home, -1);
        while (!field.Current(agent.Home))
            Assert.True(field.Expand(1) >= 1);
        var reached = field.Pops;
        var found = field.Cost(agent.Home);
        field.Expand(long.MaxValue);
        Assert.True(reached < field.Pops / 4, $"reached the creature after {reached} of {field.Pops} pops");
        Assert.InRange(field.Cost(agent.Home), found * 98 / 100, found);
    }

    [Fact]
    public void PreviousGenerationStaysUsableUntilTheNewOneArrivesAndRestoreRebuildsBoth()
    {
        using var world = EngineScenes.Room("entity.terrain.navigation.chunk = 4");
        var graph = world.Nav.Graph;
        var profile = world.Nav.Profile(0);
        var agent = world.Nav.Walkers[0];
        var goal = EngineScenes.RoomGoal(graph);
        var other = graph.Nearest(new Vector3(-4f, 0f, 4f), Vector3.UnitY);
        var field = new PathField(graph, profile);
        field.Begin(goal, agent.Home, -1);
        while (!field.Current(agent.Home))
            field.Expand(50);
        var oldNext = field.Next(agent.Home);
        var ahead = field.Exit(agent.Home).Slot;
        Assert.NotEqual(agent.Home.Slot, ahead);
        field.Begin(other, agent.Home, ahead);
        field.Expand(5);
        Assert.False(field.Current(agent.Home));
        Assert.True(field.Walkable(agent.Home), "the old generation must still lead somewhere");
        Assert.Equal(oldNext, field.Next(agent.Home));
        Assert.Equal(3, field.FineSlots.Length);
        var restored = PathField.Restore(graph, profile, field.PreviousGoal, field.PreviousAnchor, field.PreviousAhead, field.PreviousPops, field.Goal, field.Anchor, field.Ahead, field.Pops);
        for (var step = 0; step < 40; step++)
        {
            foreach (var node in graph.Nodes)
            {
                Assert.Equal(field.Covers(node), restored.Covers(node));
                Assert.Equal(field.Current(node), restored.Current(node));
                Assert.Equal(field.Walkable(node), restored.Walkable(node));
                if (!field.Covers(node))
                    continue;
                Assert.Equal(field.Cost(node), restored.Cost(node));
                Assert.Equal(field.Next(node), restored.Next(node));
                Assert.Equal(field.Exit(node), restored.Exit(node));
            }
            Assert.Equal(field.Expand(37), restored.Expand(37));
        }
        // A third generation retires the first: its leftovers no longer count.
        field.Begin(goal, agent.Home, -1);
        Assert.Equal(1, graph.Nodes.Count(field.Current));
        Assert.Throws<FormatException>(() => PathField.Restore(graph, profile, NavNode.None, NavNode.None, -1, 0, goal, agent.Home, -1, 10_000_000));
        Assert.Throws<FormatException>(() => PathField.Restore(graph, profile, goal, agent.Home, -1, 3, NavNode.None, NavNode.None, -1, 0));
        Assert.Throws<FormatException>(() => PathField.Restore(graph, profile, NavNode.None, NavNode.None, -1, 0, goal, agent.Home, 4000, 1));
        Assert.Throws<FormatException>(() => PathField.Restore(graph, profile, NavNode.None, NavNode.None, -1, 0, new NavNode(0, 200_000), agent.Home, -1, 1));
    }

    [Fact]
    public void AWalkerCannotLeaveItsPlatformAndAClimberGoesEverywhere()
    {
        using var world = EngineScenes.FieldWorld(EngineScenes.Platform(EngineScenes.Walker()));
        var nav = world.Field.Nav!;
        var graph = nav.Graph;
        var agent = nav.Walkers[0];
        var goal = graph.Nearest(EngineScenes.PlatformGoal, Vector3.Zero);
        Assert.Equal(2f, graph.Position(agent.Home).Y);
        Assert.Equal(0f, graph.Position(goal).Y);
        // No drops in phase 1: the ground is another world for a body that cannot climb.
        var reach = nav.Profile(0).Reachability(graph);
        Assert.False(reach.CanReach(agent.Home, goal));
        Assert.False(reach.RoundTrip(agent.Home, goal));
        var top = graph.Nodes.Where(node => graph.Position(node).Y == 2f).ToArray();
        Assert.Equal(144, top.Length);
        Assert.All(top, node => Assert.True(reach.RoundTrip(agent.Home, node)));
        Assert.Equal(top.Length, reach.SetSize(reach.SetOf(agent.Home)));
        Assert.Equal(0, reach.SetOf(graph.Nodes.First(node => graph.Class(node) == SurfaceClass.Wall)));
        Assert.Equal(-1, Solve(graph, EngineScenes.Walker(), agent.Home, goal).Cost);
        var climber = NavReachability.Compute(graph, new NavCostTable(EngineScenes.Lizard, graph.Voxel));
        Assert.Equal(graph.NodeCount, climber.SetSize(climber.SetOf(agent.Home)));
        Assert.True(climber.RoundTrip(agent.Home, goal));
        var (_, climbed) = Solve(graph, EngineScenes.Lizard, agent.Home, goal);
        Assert.Contains(climbed, node => graph.Class(node) == SurfaceClass.Wall);
    }
}

/// <summary>Cost of building the room's chunks and of searching them (docs/S8攀爬导航.md); the numbers go to the test output.</summary>
public sealed class NavBuildCostTests(ITestOutputHelper output)
{
    [Fact]
    public void BuildAndSearchCosts()
    {
        using var world = EngineScenes.Room();
        var field = world.Field;
        var nav = field.Nav!;
        var graph = nav.Graph;
        var (vertices, indices) = field.Terrain.BuildMesh();
        var geometry = new TerrainNavGeometry(vertices, indices, nav.Build);
        var cells = geometry.Cells.ToArray();
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++)
        {
            foreach (var cell in cells)
                NavChunkBuilder.Build(cell, nav.Build, geometry);
        }
        var build = timer.Elapsed.TotalMilliseconds / 3d / cells.Length;
        timer.Restart();
        foreach (var (_, slot) in graph.Slots)
            NavProfile.Bake(graph.Chunk(slot)!, nav.Costs(0));
        var bake = timer.Elapsed.TotalMilliseconds / cells.Length;
        var path = new PathField(graph, nav.Profile(0));
        var nodes = graph.Nodes.ToArray();
        long pops = 0;
        timer.Restart();
        for (var i = 0; i < 20; i++)
        {
            path.Begin(nodes[i * 977 % nodes.Length], nodes[(i * 131 + 7) % nodes.Length], -1);
            path.Expand(long.MaxValue);
            pops += path.Pops;
        }
        var perPop = timer.Elapsed.TotalMilliseconds * 1e6d / pops;
        var bytes = graph.Slots.Sum(pair => graph.Chunk(pair.Value)!.ToBytes().Length);
        output.WriteLine($"graph: {graph.ChunkCount} chunks, {graph.NodeCount} nodes, {graph.PortalCount} portal nodes, {bytes / 1024} KiB; a chunk is built in {build:F1} ms and its portal table in {bake:F1} ms; search: {perPop:F0} ns per pop over {pops} pops");
        Assert.True(build < 2_000d);
        Assert.True(perPop < 20_000d);
    }
}
