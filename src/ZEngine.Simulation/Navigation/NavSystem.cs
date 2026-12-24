using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>
/// Path search budget per tick, in units of search work (S8; a heap pop, see <see cref="PathField.Expand"/>).
/// <see cref="Expansions"/> is shared by all agents; an agent whose field has not reached it yet asks for
/// <see cref="Urgent"/>, one that is only filling in the rest of the map for <see cref="Background"/>. When the requests
/// exceed the budget every agent gets its proportional share.
/// </summary>
public sealed record NavBudgetParams(int Expansions, int Urgent, int Background)
{
    public void Write(ParamWriter writer, string prefix)
    {
        writer.Set(prefix + "expansions", Expansions);
        writer.Set(prefix + "urgent", Urgent);
        writer.Set(prefix + "background", Background);
    }

    public static NavBudgetParams Read(ParamReader reader, string prefix)
    {
        var budget = new NavBudgetParams(reader.GetInt32(prefix + "expansions"), reader.GetInt32(prefix + "urgent"), reader.GetInt32(prefix + "background"));
        budget.Validate($"{reader.Prefix}{prefix}");
        return budget;
    }

    /// <summary>Throws when a value is out of range; <paramref name="label"/> starts the message.</summary>
    public void Validate(string label)
    {
        if (Expansions is < 1 or > 100_000_000 || Urgent is < 1 or > 100_000_000 || Background is < 0 or > 100_000_000)
            throw new FormatException($"{label}: expansions and urgent must be 1..100000000, background 0..100000000");
    }
}

/// <summary>
/// Navigation part of a scene (S8), its <see cref="NavigationComponent"/>: the build parameters (<see cref="NavBuildParams"/>)
/// and the budget (<see cref="NavBudgetParams"/>). A scene without that component has no navigation.
/// <see cref="Walkers"/> are the creatures that get a path field, as indices into <see cref="CreatureSetup.Spawns"/>; the game
/// chooses them (they are not scene keys of the engine). Creatures that come later say so when they are spawned
/// (<see cref="CreatureField.TrySpawn"/>).
/// </summary>
public sealed record NavSetup(NavBuildParams Build, NavBudgetParams Budget, ImmutableArray<int> Walkers)
{
    public const string Prefix = "nav.";

    /// <summary>The scene's navigation, or null when it has none; the setup has no walkers yet.</summary>
    public static NavSetup? FromScene(ComposedScene scene)
    {
        if (scene.Single<NavigationComponent>() is not { } found)
            return null;
        var nav = found.Component;
        var build = new NavBuildParams { Cell = nav.Cell, Chunk = nav.Chunk, Portal = nav.Portal, GroundMinUp = nav.GroundMinUp, CeilingMaxUp = nav.CeilingMaxUp, FlatDot = nav.FlatDot, MinDrop = nav.MinDrop, MaxDrop = nav.MaxDrop };
        var budget = new NavBudgetParams(nav.BudgetExpansions, nav.BudgetUrgent, nav.BudgetBackground);
        // The chunk length is checked when the ground is known: a streamed world replaces it by its cell.
        (build with { Chunk = build.Cell * 64f }).Validate($"{found.Entity.Id}.navigation");
        budget.Validate($"{found.Entity.Id}.navigation.budget");
        return new NavSetup(build, budget, []);
    }

    /// <summary>Throws unless the walkers are existing creatures in increasing order (so one per creature at most).</summary>
    public void Validate(int creatureCount)
    {
        for (var k = 0; k < Walkers.Length; k++)
        {
            if (Walkers[k] < 0 || Walkers[k] >= creatureCount || (k > 0 && Walkers[k] <= Walkers[k - 1]))
                throw new FormatException($"nav walker {k}: creature must be an existing creature, walkers in increasing creature order");
        }
    }
}

/// <summary>
/// A creature that finds its way on the navigation graph (S8): it owns a <see cref="PathField"/> toward the goal it was
/// last sent to (<see cref="NavSystem.Seek"/>), the place it started from and its share of the search budget. Who it goes
/// after and when it counts as arrived is decided by the game.
/// </summary>
public sealed class NavWalker
{
    internal NavWalker(Handle creature, int planIndex, Vector3 homePosition, Vector3 homeUp, PathField field)
    {
        Creature = creature;
        PlanIndex = planIndex;
        HomePosition = homePosition;
        HomeUp = homeUp;
        Field = field;
    }

    public Handle Creature { get; }

    /// <summary>Body plan of the creature.</summary>
    internal int PlanIndex { get; }

    /// <summary>Where its head was, and which way was up, when it came into the world: the place it must be able to return to.</summary>
    public Vector3 HomePosition { get; }

    public Vector3 HomeUp { get; }

    /// <summary>The node at <see cref="HomePosition"/>; none while that chunk is not loaded (derived).</summary>
    public NavNode Home { get; internal set; } = NavNode.None;

    public PathField Field { get; internal set; }

    /// <summary>Node under its head as of the last <see cref="NavSystem.Seek"/>, none when it is not near any surface (derived).</summary>
    public NavNode At { get; internal set; } = NavNode.None;

    /// <summary>Search work asked for in the last <see cref="NavSystem.Seek"/>; it is granted in the next tick.</summary>
    public int Request { get; internal set; }

    /// <summary>What the last tick asked for: this tick's budget is split by it (state).</summary>
    public int Pending { get; internal set; }

    /// <summary>Search work granted this tick (derived).</summary>
    public int Grant { get; internal set; }

    /// <summary>Field records read from a state whose chunks are not built yet.</summary>
    internal FieldRecord? Record { get; set; }
}

/// <summary>The two generation records of a <see cref="PathField"/> as the state holds them.</summary>
internal sealed record FieldRecord(NavNode Goal, NavNode Anchor, int Ahead, long Pops, NavNode PreviousGoal, NavNode PreviousAnchor, int PreviousAhead, long PreviousPops)
{
    public static FieldRecord Of(PathField field) => new(field.Goal, field.Anchor, field.Ahead, field.Pops, field.PreviousGoal, field.PreviousAnchor, field.PreviousAhead, field.PreviousPops);
}

/// <summary>
/// Navigation of a <see cref="CreatureField"/> (S8), mechanism only: the <see cref="NavGraph"/> of the chunks the
/// simulation reads at the moment, a <see cref="NavProfile"/> per body plan, the <see cref="NavWalker"/>s and the per-tick
/// search budget. On a <see cref="Terrain"/> the chunks are all there from the start. In a streamed world a chunk is
/// attached in the tick its cell is active in the state of the <see cref="WorldStream"/> and leaves with it
/// (<see cref="Sync"/>); it is built ahead on other threads while the cell is still requested, and the tick waits for a
/// late one, so loading speed never shows in the result. Which cell sits in which slot is state.
/// <para>
/// A driver uses it in two halves. Serial, in creature order: <see cref="Seek"/> for every walker, then
/// <see cref="SplitBudget"/>. Per creature, possibly on a worker: <see cref="Expand"/>, then <see cref="Arrived"/> and
/// <see cref="Steer"/>, which touch only that walker. The budget of a tick is split by what the walkers asked for in the
/// tick before, so the split is known before any of them has thought.
/// </para>
/// </summary>
public sealed class NavSystem
{
    private const string SlotPrefix = NavSetup.Prefix + "slot.";
    private const int CachedTerrains = 16;
    // Chunk length in voxels of a streamed world that is not connected yet (NavSetup.FromScene checks with the same).
    private const int StreamedChunkVoxels = 64;

    // Chunks of terrains built in this process: the same mesh and parameters give the same chunks.
    private static readonly ConcurrentDictionary<ulong, NavChunk[]> TerrainChunks = new();

    private readonly NavWalker?[] _byCreature;
    private readonly NavProfile[] _profiles;
    private readonly bool[] _walkerPlans;
    private readonly bool _streamed;
    private readonly Dictionary<CellId, Task<NavChunk>> _building = [];
    // Cells whose chunk has no node; a pure function of the level, so not state. They take no slot.
    private readonly HashSet<CellId> _empty = [];
    private readonly List<CellId> _leaving = [];
    private readonly List<NavChunk> _arriving = [];
    private List<(int Slot, CellId Cell, ulong Hash)>? _recordedSlots;
    private INavGeometry? _geometry;

    private NavSystem(NavBuildParams build, NavBudgetParams budget, bool streamed, int capacity, ImmutableArray<NavWalker> walkers, NavProfile[] profiles, NavGraph graph)
    {
        Build = build;
        Budget = budget;
        _streamed = streamed;
        _profiles = profiles;
        Graph = graph;
        Walkers = walkers;
        _byCreature = new NavWalker?[capacity];
        _walkerPlans = new bool[profiles.Length];
        foreach (var walker in walkers)
        {
            _byCreature[walker.Creature.Index] = walker;
            _walkerPlans[walker.PlanIndex] = true;
        }
    }

    /// <summary>The chunks the simulation reads now. Empty in a streamed world before its first step.</summary>
    public NavGraph Graph { get; private set; }

    /// <summary>The build parameters; in a streamed world <see cref="NavBuildParams.Chunk"/> is the stream's cell once the world is connected.</summary>
    public NavBuildParams Build { get; private set; }

    public NavBudgetParams Budget { get; }

    /// <summary>Walkers in slot order of their creatures; a new array when creatures with one came or went.</summary>
    public ImmutableArray<NavWalker> Walkers { get; private set; }

    /// <summary>Search work asked for (in the tick before) and handed out in the last tick (derived, for metrics).</summary>
    public long Requested { get; private set; }

    public long Granted { get; private set; }

    /// <summary>Chunks built since the world was made (those of a terrain may come from an earlier world of this process). Not state.</summary>
    public int ChunksBuilt { get; private set; }

    /// <summary>Chunks being built ahead for cells that are requested. Not state.</summary>
    public int ChunksBuilding => _building.Count;

    /// <summary>The walker of creature <paramref name="creature"/>, or null (also when the handle is stale).</summary>
    public NavWalker? WalkerOf(Handle creature)
    {
        if (creature.IsNone || creature.Index >= _byCreature.Length || _byCreature[creature.Index] is not { } walker || walker.Creature != creature)
            return null;
        return walker;
    }

    /// <summary>Compiled costs of body plan <paramref name="plan"/>.</summary>
    public NavCostTable Costs(int plan) => _profiles[plan].Costs;

    /// <summary>What navigation derives for body plan <paramref name="plan"/>.</summary>
    public NavProfile Profile(int plan) => _profiles[plan];

    /// <param name="terrain">Null: a streamed world, whose chunks come with its cells.</param>
    /// <param name="slots">Holds one creature per spawn, in spawn order.</param>
    /// <param name="bodies">Their bodies by slot.</param>
    internal static NavSystem Create(NavSetup setup, Terrain? terrain, IReadOnlyList<CreaturePlan> plans, SlotTable slots, Creature?[] bodies)
    {
        setup.Validate(slots.Count);
        // A streamed world replaces the scene's chunk length by its cell when it is connected (Bind). Until then the
        // state holds a length that is valid whatever the scene wrote, so a state exported before the first step reads back.
        var build = terrain == null ? setup.Build with { Chunk = setup.Build.Cell * StreamedChunkVoxels } : setup.Build;
        build.Validate("navigation");
        var profiles = plans.Select(plan => new NavProfile(new NavCostTable(plan, build.Cell))).ToArray();
        var graph = new NavGraph(build.Cell, build.ChunkVoxels);
        var walkers = ImmutableArray.CreateBuilder<NavWalker>(setup.Walkers.Length);
        foreach (var index in setup.Walkers)
            walkers.Add(NewWalker(slots.HandleAt(index), bodies[index]!, graph, profiles));
        var nav = new NavSystem(build, setup.Budget, terrain == null, slots.Capacity, walkers.MoveToImmutable(), profiles, graph);
        if (terrain == null)
            return nav;
        nav.Bind(Geometry(terrain, build));
        foreach (var walker in nav.Walkers)
        {
            if (walker.Home.IsNone)
                throw new FormatException($"nav: creature {walker.Creature.Index} does not start on the navigation graph");
        }
        return nav;
    }

    private static NavWalker NewWalker(Handle handle, Creature creature, NavGraph graph, NavProfile[] profiles) => new(handle, creature.PlanIndex, creature.Chunks[0].Position, creature.Up, new PathField(graph, profiles[creature.PlanIndex]));

    /// <summary>
    /// Serial, at the end of a tick: the creature came into the world and finds its way from now on. One that does not stand
    /// on the graph has no home, so nothing holds it back (as while the chunk of its home is not loaded). Followed by <see cref="WalkersChanged"/>.
    /// </summary>
    internal void AddWalker(Handle handle, Creature creature)
    {
        var walker = NewWalker(handle, creature, Graph, _profiles);
        walker.Home = Graph.Nearest(walker.HomePosition, walker.HomeUp);
        _byCreature[handle.Index] = walker;
        if (_walkerPlans[creature.PlanIndex])
            return;
        _walkerPlans[creature.PlanIndex] = true;
        _profiles[creature.PlanIndex].Warm();
    }

    /// <summary>Serial, at the end of a tick: the creature left the world. True when it had a walker; then followed by <see cref="WalkersChanged"/>.</summary>
    internal bool RemoveWalker(Handle handle)
    {
        if (WalkerOf(handle) == null)
            return false;
        _byCreature[handle.Index] = null;
        return true;
    }

    internal void WalkersChanged() => Walkers = [.. _byCreature.OfType<NavWalker>()];

    private static TerrainNavGeometry Geometry(Terrain terrain, NavBuildParams build)
    {
        var (vertices, indices) = terrain.BuildMesh();
        return new TerrainNavGeometry(vertices, indices, build);
    }

    // Connects the geometry. A system read from state then gets the chunks its slot table names; a new one on a
    // terrain gets them all; a new one in a streamed world gets them cell by cell (Sync).
    private void Bind(INavGeometry geometry)
    {
        _geometry = geometry;
        if (_streamed)
        {
            Build = Build with { Chunk = geometry.ChunkSize };
            Build.Validate("navigation (in a streamed world a chunk is a cell of the stream)");
        }
        Graph = new NavGraph(Build.Cell, Build.ChunkVoxels);
        var build = Build;
        if (_recordedSlots is { } recorded)
        {
            var chunks = BuildAll(recorded.Select(slot => slot.Cell).ToArray(), geometry, build);
            for (var k = 0; k < recorded.Count; k++)
            {
                if (chunks[k].ContentHash != recorded[k].Hash)
                    throw new FormatException($"state: {SlotPrefix}{recorded[k].Slot} names chunk {recorded[k].Cell} as {ParamWriter.FormatHex(recorded[k].Hash)}, but the level gives {ParamWriter.FormatHex(chunks[k].ContentHash)}: the state was recorded with other geometry or another navigation build");
                Graph.Restore(recorded[k].Slot, chunks[k]);
            }
            Graph.Relink();
        }
        else if (geometry is TerrainNavGeometry terrain)
        {
            // Chunks without a node (the air over flat ground) take no slot.
            Graph.Change([], [.. BuildAll([.. terrain.Cells], geometry, build).Where(chunk => chunk.NodeCount > 0)]);
        }
        _recordedSlots = null;
        GraphChanged();
    }

    private NavChunk[] BuildAll(CellId[] cells, INavGeometry geometry, NavBuildParams build)
    {
        if (geometry is not TerrainNavGeometry terrain)
        {
            ChunksBuilt += cells.Length;
            return BuildChunks(cells, geometry, build);
        }
        var key = terrain.Key(build);
        if (TerrainChunks.TryGetValue(key, out var all) && cells.All(cell => all.Any(chunk => chunk.Cell == cell)))
            return [.. cells.Select(cell => all.First(chunk => chunk.Cell == cell))];
        ChunksBuilt += cells.Length;
        var built = BuildChunks(cells, geometry, build);
        if (TerrainChunks.Count >= CachedTerrains)
            TerrainChunks.Clear();
        if (cells.SequenceEqual(terrain.Cells))
            TerrainChunks[key] = built;
        return built;
    }

    private static NavChunk[] BuildChunks(CellId[] cells, INavGeometry geometry, NavBuildParams build)
    {
        var built = new NavChunk[cells.Length];
        WorkerPool.Shared.Run(new BuildJob(cells, geometry, build, built), cells.Length, 1);
        return built;
    }

    /// <summary>Builds the chunks of cells [start, end), each into its own place.</summary>
    private readonly struct BuildJob(CellId[] cells, INavGeometry geometry, NavBuildParams build, NavChunk[] built) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                built[i] = NavChunkBuilder.Build(cells[i], build, geometry);
        }
    }

    /// <summary>
    /// Serial, at the start of the creatures' step: makes the chunk set that of the active cells in the stream's state
    /// (cells in cell order), and starts building the chunks of requested cells. Returns true when the set changed; every
    /// path field is then forgotten, and <see cref="NavGraph.Detached"/> lists the slots whose nodes are gone.
    /// </summary>
    internal bool Sync(WorldStream stream)
    {
        if (!_streamed)
            return false;
        if (_geometry == null)
        {
            if (stream.Source is not { } source)
                return false;
            Bind(new StreamNavGeometry(source, NavChunkBuilder.Margin, Build.Cell));
        }
        var geometry = _geometry!;
        var build = Build;
        _leaving.Clear();
        _arriving.Clear();
        foreach (var cell in Graph.Slots.Select(pair => pair.Key))
        {
            if (!(stream.Cells.TryGetValue(cell, out var state) && state.Phase == CellPhase.Active))
                _leaving.Add(cell);
        }
        foreach (var (cell, state) in stream.Cells)
        {
            if (state.Phase == CellPhase.Released || Graph.SlotOf(cell) >= 0 || _building.ContainsKey(cell) || _empty.Contains(cell) || !geometry.Contains(cell))
                continue;
            // Work that is collected ticks later cannot go through WorkerPool.Run, which blocks its caller. It runs on the system
            // thread pool, outside the CPU budget; whether that stays is open (docs/性能与资源设计.md, section 8).
#pragma warning disable RS0030
            _building.Add(cell, Task.Run(() => NavChunkBuilder.Build(cell, build, geometry)));
#pragma warning restore RS0030
            ChunksBuilt++;
        }
        foreach (var cell in _building.Keys.ToArray())
        {
            if (!stream.Cells.TryGetValue(cell, out var state) || state.Phase == CellPhase.Released)
                _building.Remove(cell);
        }
        foreach (var (cell, state) in stream.Cells)
        {
            if (state.Phase != CellPhase.Active || !_building.Remove(cell, out var task))
                continue;
            // The tick waits for a chunk that is not ready: when it arrives is decided by the state alone.
            var chunk = task.GetAwaiter().GetResult();
            if (chunk.NodeCount > 0)
                _arriving.Add(chunk);
            else
                _empty.Add(cell);
        }
        if (!Graph.Change(_leaving, _arriving))
            return false;
        GraphChanged();
        return true;
    }

    // The chunk set is new: tables per plan follow, every field starts over (or is replayed from its record).
    private void GraphChanged()
    {
        for (var plan = 0; plan < _profiles.Length; plan++)
        {
            for (var slot = 0; slot < NavNode.MaxSlots; slot++)
                _profiles[plan].Set(slot, Graph.Chunk(slot), _walkerPlans[plan]);
        }
        foreach (var walker in Walkers)
        {
            var profile = _profiles[walker.PlanIndex];
            if (walker.Record is { } record)
                walker.Field = PathField.Restore(Graph, profile, record.PreviousGoal, record.PreviousAnchor, record.PreviousAhead, record.PreviousPops, record.Goal, record.Anchor, record.Ahead, record.Pops);
            else
                walker.Field.Reset(Graph, profile);
            walker.Record = null;
            walker.Home = Graph.Nearest(walker.HomePosition, walker.HomeUp);
            walker.At = NavNode.None;
        }
    }

    /// <summary>A body plan was replaced (hot reload): its costs are recompiled and the fields computed with the old ones are dropped.</summary>
    internal void PlanChanged(int index, CreaturePlan plan)
    {
        var profile = _profiles[index] = new NavProfile(new NavCostTable(plan, Build.Cell));
        for (var slot = 0; slot < NavNode.MaxSlots; slot++)
            profile.Set(slot, Graph.Chunk(slot), _walkerPlans[index]);
        foreach (var walker in Walkers)
        {
            if (walker.PlanIndex != index)
                continue;
            walker.Field.Reset(Graph, profile);
            walker.Record = null;
        }
    }

    /// <summary>Serial: the creature changed form (it lost its body or got a new one somewhere else), so its walker starts over.</summary>
    internal void Restart(int slot)
    {
        if (_byCreature[slot] is not { } walker)
            return;
        walker.Field.Reset(Graph, _profiles[walker.PlanIndex]);
        walker.Record = null;
        walker.At = NavNode.None;
        walker.Request = 0;
        walker.Pending = 0;
        walker.Grant = 0;
    }

    /// <summary>
    /// Serial: sends <paramref name="walker"/> (on <paramref name="creature"/>) toward <paramref name="desired"/> (none,
    /// or a node that is gone: nowhere) and records how much search it asks for. A plan with
    /// <see cref="CreaturePlan.NavRequireReturn"/> refuses goals it could not come back from, as far as the loaded chunks
    /// tell (a creature whose home is not loaded is not held back).
    /// </summary>
    public void Seek(NavWalker walker, Creature creature, NavNode desired)
    {
        var graph = Graph;
        var field = walker.Field;
        var at = walker.At = graph.Nearest(creature.Chunks[0].Position, creature.Up);
        if (!graph.Contains(desired))
            desired = NavNode.None;
        if (!desired.IsNone && creature.Plan.NavRequireReturn && !walker.Home.IsNone && !_profiles[creature.PlanIndex].Reachability(graph).RoundTrip(walker.Home, desired))
            desired = NavNode.None;
        if (!desired.IsNone && !at.IsNone)
        {
            // A new generation starts at once when the running one can never serve the creature (no goal, or the
            // creature stands in a chunk it does not search node by node). Otherwise a new goal, or a chunk ahead that
            // is not searched node by node, waits until the running generation has reached the creature (or ran dry),
            // so a goal that moves every tick cannot starve the search: the field in use lags by one generation at most.
            if (field.Goal.IsNone || !field.IsFine(at.Slot))
            {
                field.Begin(desired, at, -1);
            }
            else if (field.Current(at) || field.Exhausted)
            {
                var exit = field.Exit(at);
                var ahead = exit.IsNone ? -1 : exit.Slot;
                if (desired != field.Goal || (ahead >= 0 && !field.IsFine(ahead)))
                    field.Begin(desired, at, ahead);
            }
        }
        walker.Request = 0;
        if (!field.Goal.IsNone && !field.Exhausted)
            walker.Request = field.Current(at) ? Budget.Background : Budget.Urgent;
    }

    /// <summary>
    /// Serial, after every <see cref="Seek"/> of the tick: grants each walker what it asked for in the tick before, or its
    /// proportional share when those requests exceed the budget; this tick's requests wait for the next.
    /// </summary>
    public void SplitBudget(long tick)
    {
        long requested = 0;
        foreach (var walker in Walkers)
            requested += walker.Pending;
        Requested = requested;
        Granted = Math.Min(requested, Budget.Expansions);
        if (requested <= Budget.Expansions)
        {
            foreach (var walker in Walkers)
                walker.Grant = walker.Pending;
        }
        else
        {
            long given = 0;
            foreach (var walker in Walkers)
            {
                walker.Grant = (int)(walker.Pending * (long)Budget.Expansions / requested);
                given += walker.Grant;
            }
            // The rounding remainder goes round, one unit each, starting at a different walker every tick.
            var start = (int)(tick % Walkers.Length);
            for (var k = 0; k < Walkers.Length && given < Budget.Expansions; k++)
            {
                var walker = Walkers[(start + k) % Walkers.Length];
                if (walker.Grant >= walker.Pending)
                    continue;
                walker.Grant++;
                given++;
            }
        }
        foreach (var walker in Walkers)
            walker.Pending = walker.Request;
    }

    /// <summary>Per creature: spends the walker's granted search work.</summary>
    public void Expand(NavWalker walker) => walker.Field.Expand(walker.Grant);

    /// <summary>
    /// Per creature: the head is on the field's goal node, or within <paramref name="radius"/> of it and on its side of the
    /// geometry (a node on the far face of a thin wall is also close). False while the walker has no goal or no node.
    /// </summary>
    public bool Arrived(NavWalker walker, Creature creature, float radius)
    {
        var goal = walker.Field.Goal;
        if (goal.IsNone || walker.At.IsNone)
            return false;
        return walker.At == goal || (Vector3.Distance(creature.Chunks[0].Position, Graph.Position(goal)) < radius && Vector3.Dot(Graph.Normal(goal), creature.Up) > 0.5f);
    }

    /// <summary>Per creature: the wish along the field, a little ahead, in the plane the body stands on; zero without a goal or a way.</summary>
    public Vector3 Steer(NavWalker walker, Creature creature)
    {
        var graph = Graph;
        var field = walker.Field;
        var at = walker.At;
        if (field.Goal.IsNone || at.IsNone)
            return Vector3.Zero;
        var plan = creature.Plan;
        var head = creature.Chunks[0].Position;
        // Look ahead along the chain, but not past the first node on another face: the body must turn onto that face
        // (S3's corner and edge transitions) before it can steer on it. Nor past a node the field reached only over a
        // portal table: its next node is a portal far away. A body that strayed off the field first steps back onto it.
        var node = at;
        if (!field.Walkable(at))
        {
            node = Rejoin(field, Costs(creature.PlanIndex), at);
            if (node.IsNone)
                return Vector3.Zero;
        }
        else
        {
            var traveled = 0f;
            var facing = graph.Normal(at);
            while (traveled < plan.NavLookahead)
            {
                var next = field.Next(node);
                if (next.IsNone || !field.Covers(next))
                    break;
                traveled += Vector3.Distance(graph.Position(node), graph.Position(next));
                node = next;
                if (Vector3.Dot(graph.Normal(node), facing) < 0.5f || !field.Walkable(node))
                    break;
            }
            if (node == at)
                return Vector3.Zero;
        }
        // Steer from the point under the head to the node, both on the surface: at an inner corner that keeps pushing
        // into the next face until the feet grip it, where a point at ride height would already count as reached.
        var up = creature.Up;
        var toward = graph.Position(node) - (head - up * plan.Chunks[0].RideHeight);
        var tangent = toward - up * Vector3.Dot(toward, up);
        if (tangent.LengthSquared() < 1e-6f)
        {
            // The steering point is straight above or below the body's plane (just around an edge): use the link itself.
            toward = graph.Position(node) - graph.Position(at);
            tangent = toward - up * Vector3.Dot(toward, up);
        }
        return Direction(tangent);
    }

    /// <summary>The neighbor of <paramref name="at"/> the field covers that is cheapest to continue from, or none.</summary>
    private NavNode Rejoin(PathField field, NavCostTable costs, NavNode at)
    {
        var best = NavNode.None;
        var bestCost = long.MaxValue;
        var count = Graph.EdgeCount(at);
        for (var k = 0; k < count; k++)
        {
            var edge = Graph.Edge(at, k);
            var step = costs.EdgeCost(Graph, at, edge);
            if (step < 0 || !field.Covers(edge.Target) || step + field.Cost(edge.Target) >= bestCost)
                continue;
            best = edge.Target;
            bestCost = step + field.Cost(edge.Target);
        }
        return best;
    }

    private static Vector3 Direction(Vector3 value) => value.LengthSquared() < 1e-10f ? Vector3.Zero : Vector3.Normalize(value);

    internal void Write(ParamWriter writer)
    {
        Build.Write(writer, NavSetup.Prefix);
        Budget.Write(writer, NavSetup.Prefix + "budget.");
        if (_recordedSlots is { } recorded)
        {
            foreach (var (slot, cell, hash) in recorded)
                writer.Set(SlotPrefix + slot.ToString(CultureInfo.InvariantCulture), $"{cell} {ParamWriter.FormatHex(hash)}");
        }
        else
        {
            foreach (var (cell, slot) in Graph.Slots)
                writer.Set(SlotPrefix + slot.ToString(CultureInfo.InvariantCulture), $"{cell} {ParamWriter.FormatHex(Graph.Chunk(slot)!.ContentHash)}");
        }
        writer.Set(NavSetup.Prefix + "walker_count", Walkers.Length);
        for (var k = 0; k < Walkers.Length; k++)
        {
            var walker = Walkers[k];
            var prefix = $"{NavSetup.Prefix}walker.{k}.";
            var record = walker.Record ?? FieldRecord.Of(walker.Field);
            writer.Set(prefix + "creature", walker.Creature.ToString());
            TerrainDesc.WriteVector(writer, prefix + "home", walker.HomePosition);
            TerrainDesc.WriteVector(writer, prefix + "home_up", walker.HomeUp);
            writer.Set(prefix + "request", walker.Pending);
            writer.Set(prefix + "field.goal", record.Goal.ToString());
            writer.Set(prefix + "field.anchor", record.Anchor.ToString());
            writer.Set(prefix + "field.ahead", record.Ahead);
            writer.Set(prefix + "field.pops", record.Pops);
            writer.Set(prefix + "field.previous_goal", record.PreviousGoal.ToString());
            writer.Set(prefix + "field.previous_anchor", record.PreviousAnchor.ToString());
            writer.Set(prefix + "field.previous_ahead", record.PreviousAhead);
            writer.Set(prefix + "field.previous_pops", record.PreviousPops);
        }
    }

    /// <summary>
    /// A node reference read from state: <c>none</c> (when <paramref name="allowNone"/>) or <c>slot.node</c>. Whether the
    /// node exists cannot be told here in a streamed world, whose chunks are built when the world is connected; a
    /// reference to a node that is gone is treated as none by <see cref="Seek"/> and <see cref="NavGraph.Contains"/>.
    /// </summary>
    public static NavNode ReadNode(ParamReader reader, string key, bool allowNone)
    {
        if (!NavNode.TryParse(reader.GetString(key), out var node) || (node.IsNone && !allowNone))
            throw new FormatException($"state: {reader.Prefix}{key} is not a navigation node (slot.node{(allowNone ? " or none" : "")})");
        return node;
    }

    /// <summary>
    /// Reads what <see cref="Write"/> wrote. On a terrain the chunks the slot table names are rebuilt at once and must
    /// match the recorded hashes, since every node reference in the state counts into them, and the path fields are
    /// replayed from their records; in a streamed world both happen when the world is connected.
    /// </summary>
    internal static NavSystem Read(ParamReader reader, Terrain? terrain, IReadOnlyList<CreaturePlan> plans, SlotTable creatures, Creature?[] bodies)
    {
        var build = NavBuildParams.Read(reader, NavSetup.Prefix);
        var budget = NavBudgetParams.Read(reader, NavSetup.Prefix + "budget.");
        var slots = new List<(int Slot, CellId Cell, ulong Hash)>();
        foreach (var key in reader.Keys.Where(key => key.StartsWith(SlotPrefix, StringComparison.Ordinal)))
        {
            var parts = reader.GetString(key).Split(' ');
            if (!int.TryParse(key.AsSpan(SlotPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || slot >= NavNode.MaxSlots || parts.Length != 2 || !CellId.TryParse(parts[0], out var cell) || !parts[1].StartsWith("0x", StringComparison.Ordinal) || !ulong.TryParse(parts[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash))
                throw new FormatException($"key '{reader.Prefix}{key}' must be {SlotPrefix}<slot> = <x>_<y>_<z> 0x<chunk hash>");
            slots.Add((slot, cell, hash));
        }
        slots.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        if (slots.Select(slot => slot.Slot).Distinct().Count() != slots.Count || slots.Select(slot => slot.Cell).Distinct().Count() != slots.Count)
            throw new FormatException($"state: {SlotPrefix}* names a slot or a cell twice");
        var count = reader.GetInt32(NavSetup.Prefix + "walker_count");
        if (count < 0 || count > creatures.Count)
            throw new FormatException($"state: {NavSetup.Prefix}walker_count must be 0..{creatures.Count}");
        var profiles = plans.Select(plan => new NavProfile(new NavCostTable(plan, build.Cell))).ToArray();
        var graph = new NavGraph(build.Cell, build.ChunkVoxels);
        var walkers = ImmutableArray.CreateBuilder<NavWalker>(count);
        for (var k = 0; k < count; k++)
        {
            var prefix = $"{NavSetup.Prefix}walker.{k}.";
            if (!Handle.TryParse(reader.GetString(prefix + "creature"), out var creature) || !creatures.IsAlive(creature) || (k > 0 && creature.Index <= walkers[k - 1].Creature.Index))
                throw new FormatException($"state: {reader.Prefix}{prefix}creature must be the handle of a creature that is alive, walkers in slot order");
            var plan = bodies[creature.Index]!.PlanIndex;
            var walker = new NavWalker(creature, plan, TerrainDesc.ReadVector(reader, prefix + "home"), TerrainDesc.ReadVector(reader, prefix + "home_up"), new PathField(graph, profiles[plan]))
            {
                Pending = reader.GetInt32(prefix + "request"),
                Record = new FieldRecord(ReadNode(reader, prefix + "field.goal", true), ReadNode(reader, prefix + "field.anchor", true), reader.GetInt32(prefix + "field.ahead"), reader.GetInt64(prefix + "field.pops"), ReadNode(reader, prefix + "field.previous_goal", true), ReadNode(reader, prefix + "field.previous_anchor", true), reader.GetInt32(prefix + "field.previous_ahead"), reader.GetInt64(prefix + "field.previous_pops")),
            };
            if (walker.Pending < 0)
                throw new FormatException($"state: {prefix}request must not be negative");
            walkers.Add(walker);
        }
        var nav = new NavSystem(build, budget, terrain == null, creatures.Capacity, walkers.MoveToImmutable(), profiles, graph) { _recordedSlots = slots };
        if (terrain != null)
            nav.Bind(Geometry(terrain, build));
        return nav;
    }
}
