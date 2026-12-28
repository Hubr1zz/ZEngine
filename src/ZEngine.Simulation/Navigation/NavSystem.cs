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

    /// <summary>Most grids besides the main one.</summary>
    public const int MaxGrids = 8;

    /// <summary>The grids besides the main one, by name (the scene's <see cref="NavigationGridComponent"/>s).</summary>
    public ImmutableArray<NavGridParams> Grids { get; init; } = [];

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
        var grids = scene.Each<NavigationGridComponent>().Select(item => new NavGridParams(item.Component.Name, item.Component.Cell, item.Component.Portal)).OrderBy(grid => grid.Name, StringComparer.Ordinal).ToImmutableArray();
        return new NavSetup(build, budget, []) { Grids = grids };
    }

    /// <summary>Throws unless the walkers are existing creatures in increasing order (so one per creature at most).</summary>
    public void Validate(int creatureCount)
    {
        for (var k = 0; k < Walkers.Length; k++)
        {
            if (Walkers[k] < 0 || Walkers[k] >= creatureCount || (k > 0 && Walkers[k] <= Walkers[k - 1]))
                throw new FormatException($"nav walker {k}: creature must be an existing creature, walkers in increasing creature order");
        }
        ValidateGrids(Grids);
    }

    internal static void ValidateGrids(IReadOnlyList<NavGridParams> grids)
    {
        if (grids.Count > MaxGrids)
            throw new FormatException($"navigation_grid: at most {MaxGrids}");
        for (var k = 0; k < grids.Count; k++)
        {
            if (!NavGridParams.IsValidName(grids[k].Name) || grids[k].Name == NavGrid.MainName)
                throw new FormatException($"navigation_grid: name '{grids[k].Name}' must be 1..32 lowercase letters, digits or '_', and not {NavGrid.MainName}");
            if (k > 0 && string.CompareOrdinal(grids[k - 1].Name, grids[k].Name) >= 0)
                throw new FormatException($"navigation_grid: name '{grids[k].Name}' is there twice or out of order");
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

    /// <summary>The graph, and its version, <see cref="Field"/> is on.</summary>
    internal NavGraph? Graph { get; set; }

    internal int GraphVersion { get; set; }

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
/// Navigation of a <see cref="CreatureField"/> (S8), mechanism only: one or more <see cref="NavGrid"/>s with the chunks the
/// simulation reads at the moment, a <see cref="NavProfile"/> per body plan on the plan's grid, the <see cref="NavWalker"/>s and the per-tick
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
    private const string SlotPrefix = "slot.";
    private const int CachedTerrains = 16;
    // Chunk length in voxels of a streamed world that is not connected yet (NavSetup.FromScene checks with the same).
    private const int StreamedChunkVoxels = 64;

    // Chunks of terrains built in this process: the same mesh and parameters give the same chunks.
    private static readonly ConcurrentDictionary<ulong, NavChunk[]> TerrainChunks = new();

    private readonly NavWalker?[] _byCreature;
    private readonly NavProfile[] _profiles;
    private readonly bool[] _walkerPlans;
    private readonly NavGrid[] _planGrids;
    private readonly bool _streamed;
    private readonly List<CellId> _leaving = [];
    private readonly List<NavChunk> _arriving = [];

    private NavSystem(ImmutableArray<NavGrid> grids, NavBudgetParams budget, bool streamed, int capacity, ImmutableArray<NavWalker> walkers, NavProfile[] profiles, NavGrid[] planGrids)
    {
        Grids = grids;
        Budget = budget;
        _streamed = streamed;
        _profiles = profiles;
        _planGrids = planGrids;
        Walkers = walkers;
        _byCreature = new NavWalker?[capacity];
        _walkerPlans = new bool[profiles.Length];
        foreach (var walker in walkers)
        {
            _byCreature[walker.Creature.Index] = walker;
            _walkerPlans[walker.PlanIndex] = true;
        }
    }

    /// <summary>The main grid, then the others by name.</summary>
    public ImmutableArray<NavGrid> Grids { get; }

    /// <summary>The graph of the main grid. A creature may use another one: <see cref="GridOf"/>.</summary>
    public NavGraph Graph => Grids[0].Graph;

    /// <summary>The build parameters of the main grid.</summary>
    public NavBuildParams Build => Grids[0].Build;

    public NavBudgetParams Budget { get; }

    /// <summary>Walkers in slot order of their creatures; a new array when creatures with one came or went.</summary>
    public ImmutableArray<NavWalker> Walkers { get; private set; }

    /// <summary>Search work asked for (in the tick before) and handed out in the last tick (derived, for metrics).</summary>
    public long Requested { get; private set; }

    public long Granted { get; private set; }

    /// <summary>Chunks built since the world was made (those of a terrain may come from an earlier world of this process). Not state.</summary>
    public int ChunksBuilt { get; private set; }

    /// <summary>Chunks being built ahead for cells that are requested. Not state.</summary>
    public int ChunksBuilding => Grids.Sum(grid => grid.Building.Count);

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

    /// <summary>The grid creatures of body plan <paramref name="plan"/> find their way on; their nodes are nodes of its graph.</summary>
    public NavGrid GridOf(int plan) => _planGrids[plan];

    /// <summary>The grid <paramref name="walker"/> finds its way on.</summary>
    public NavGrid GridOf(NavWalker walker) => _planGrids[walker.PlanIndex];

    /// <summary>
    /// The node of its grid a creature of body plan <paramref name="plan"/> should go to for the surface at
    /// <paramref name="position"/>: the nearest one it is not too wide for, or, when there is none within two voxels, the
    /// nearest one (it then finds no way there). <paramref name="up"/> as in <see cref="NavGraph.Nearest"/>.
    /// </summary>
    public NavNode NodeFor(int plan, Vector3 position, Vector3 up) => GridOf(plan).Graph.NearestFor(Costs(plan), position, up);

    /// <summary>
    /// <paramref name="node"/>, a node of the grid of body plan <paramref name="from"/>, for a creature of body plan
    /// <paramref name="plan"/>: the node itself when it is of the same grid and wide enough, else <see cref="NodeFor"/> its place.
    /// </summary>
    public NavNode Translate(int from, NavNode node, int plan)
    {
        var graph = GridOf(from).Graph;
        if (!graph.Contains(node) || (GridOf(plan) == GridOf(from) && Costs(plan).Fits(graph.Clearance(node))))
            return node;
        return NodeFor(plan, graph.Position(node), graph.Normal(node));
    }

    /// <summary>Whether body plan <paramref name="index"/> may become <paramref name="plan"/> while the world runs: it stays on its grid, where it is not too big.</summary>
    internal bool Accepts(int index, CreaturePlan plan) => GridOf(index).Name == plan.NavGrid && plan.NavRadius <= GridOf(index).MaxRadius;

    // The grid a plan names, which must be there and be coarse enough for the body.
    private static NavGrid Choose(ImmutableArray<NavGrid> grids, CreaturePlan plan)
    {
        var grid = grids.FirstOrDefault(grid => grid.Name == plan.NavGrid) ?? throw new FormatException($"creature plan '{plan.Name}': nav.grid = {plan.NavGrid}, but the scene has no navigation_grid of that name (it has {string.Join(", ", grids.Select(grid => grid.Name))})");
        if (plan.NavRadius > grid.MaxRadius)
            throw new FormatException($"creature plan '{plan.Name}': nav.radius = {ParamWriter.FormatFloat(plan.NavRadius)} m is more than the grid '{grid.Name}' can tell apart ({ParamWriter.FormatFloat(grid.MaxRadius)} m, {NavClearance.MaxVoxels} voxels); give it a navigation_grid with larger cells");
        return grid;
    }

    // The main grid and the others over it.
    private static ImmutableArray<NavGrid> MakeGrids(NavBuildParams build, IReadOnlyList<NavGridParams> others)
    {
        var grids = ImmutableArray.CreateBuilder<NavGrid>(others.Count + 1);
        grids.Add(new NavGrid(NavGrid.MainName, build));
        foreach (var other in others)
            grids.Add(new NavGrid(other.Name, other.Over(build)));
        return grids.MoveToImmutable();
    }

    /// <param name="terrain">Null: a streamed world, whose chunks come with its cells.</param>
    /// <param name="slots">Holds one creature per spawn, in spawn order.</param>
    /// <param name="bodies">Their bodies by slot.</param>
    internal static NavSystem Create(NavSetup setup, Terrain? terrain, IReadOnlyList<CreaturePlan> plans, SlotTable slots, Creature?[] bodies)
    {
        setup.Validate(slots.Count);
        // A streamed world replaces the scene's chunk length by its cell when it is connected (Bind). Until then the
        // state holds a length that is valid whatever the scene wrote, so a state exported before the first step reads back.
        var grids = MakeGrids(setup.Build, setup.Grids);
        foreach (var grid in grids)
        {
            if (terrain == null)
                grid.Build = grid.Build with { Chunk = grid.Build.Cell * StreamedChunkVoxels };
            grid.Build.Validate(LabelOf(grid));
            grid.Graph = new NavGraph(grid.Build.Cell, grid.Build.ChunkVoxels);
        }
        var planGrids = plans.Select(plan => Choose(grids, plan)).ToArray();
        var profiles = plans.Select((plan, i) => new NavProfile(new NavCostTable(plan, planGrids[i].Build.Cell))).ToArray();
        var walkers = ImmutableArray.CreateBuilder<NavWalker>(setup.Walkers.Length);
        foreach (var index in setup.Walkers)
            walkers.Add(NewWalker(slots.HandleAt(index), bodies[index]!, planGrids, profiles));
        var nav = new NavSystem(grids, setup.Budget, terrain == null, slots.Capacity, walkers.MoveToImmutable(), profiles, planGrids);
        if (terrain == null)
            return nav;
        nav.BindAll(terrain);
        foreach (var walker in nav.Walkers)
        {
            if (walker.Home.IsNone)
                throw new FormatException($"nav: creature {walker.Creature.Index} does not start on the navigation graph");
        }
        return nav;
    }

    private static string LabelOf(NavGrid grid) => grid.Name == NavGrid.MainName ? "navigation" : $"navigation_grid {grid.Name}";

    private static NavWalker NewWalker(Handle handle, Creature creature, NavGrid[] planGrids, NavProfile[] profiles) => NewWalker(handle, creature.PlanIndex, creature.Chunks[0].Position, creature.Up, planGrids[creature.PlanIndex].Graph, profiles);

    private static NavWalker NewWalker(Handle handle, int plan, Vector3 home, Vector3 homeUp, NavGraph graph, NavProfile[] profiles) => new(handle, plan, home, homeUp, new PathField(graph, profiles[plan])) { Graph = graph, GraphVersion = graph.Version };

    /// <summary>
    /// Serial, at the end of a tick: the creature came into the world and finds its way from now on. One that does not stand
    /// on the graph has no home, so nothing holds it back (as while the chunk of its home is not loaded). Followed by <see cref="WalkersChanged"/>.
    /// </summary>
    internal void AddWalker(Handle handle, Creature creature)
    {
        var walker = NewWalker(handle, creature, _planGrids, _profiles);
        walker.Home = NodeFor(walker.PlanIndex, walker.HomePosition, walker.HomeUp);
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

    private void BindAll(Terrain terrain)
    {
        var (vertices, indices) = terrain.BuildMesh();
        foreach (var grid in Grids)
            Bind(grid, new TerrainNavGeometry(vertices, indices, grid.Build));
        GraphsChanged();
    }

    // Connects the geometry. A system read from state then gets the chunks its slot tables name; a new one on a
    // terrain gets them all; a new one in a streamed world gets them cell by cell (Sync). Followed by GraphsChanged.
    private void Bind(NavGrid grid, INavGeometry geometry)
    {
        grid.Geometry = geometry;
        if (_streamed)
        {
            grid.Build = grid.Build with { Chunk = geometry.ChunkSize };
            grid.Build.Validate($"{LabelOf(grid)} (in a streamed world a chunk is a cell of the stream)");
            // A voxel of the margin must still find the surfaces around it in the cells next to its own.
            if (!(geometry.Range >= NavChunkBuilder.Margin * grid.Build.Cell))
                throw new FormatException($"{LabelOf(grid)}: a stream cell must be at least {2 * NavChunkBuilder.Margin} voxels long (stream.cell = {ParamWriter.FormatFloat(geometry.ChunkSize)}, cell = {ParamWriter.FormatFloat(grid.Build.Cell)})");
        }
        var graph = grid.Graph = new NavGraph(grid.Build.Cell, grid.Build.ChunkVoxels);
        if (grid.RecordedSlots is { } recorded)
        {
            var chunks = BuildAll(recorded.Select(slot => slot.Cell).ToArray(), geometry, grid.Build);
            for (var k = 0; k < recorded.Count; k++)
            {
                if (chunks[k].ContentHash != recorded[k].Hash)
                    throw new FormatException($"state: {PrefixOf(Grids.IndexOf(grid))}{SlotPrefix}{recorded[k].Slot} names chunk {recorded[k].Cell} as {ParamWriter.FormatHex(recorded[k].Hash)}, but the level gives {ParamWriter.FormatHex(chunks[k].ContentHash)}: the state was recorded with other geometry or another navigation build");
                graph.Restore(recorded[k].Slot, chunks[k]);
            }
            graph.Relink();
        }
        else if (geometry is TerrainNavGeometry terrain)
        {
            // Chunks without a node (the air over flat ground) take no slot.
            graph.Change([], [.. BuildAll([.. terrain.Cells], geometry, grid.Build).Where(chunk => chunk.NodeCount > 0)]);
        }
        grid.RecordedSlots = null;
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
        if (Grids[0].Geometry == null)
        {
            if (stream.Source is not { } source)
                return false;
            foreach (var grid in Grids)
                Bind(grid, new StreamNavGeometry(source, NavChunkBuilder.Margin, grid.Build.Cell));
            GraphsChanged();
        }
        var changed = false;
        foreach (var grid in Grids)
            changed |= Sync(grid, stream);
        if (changed)
            GraphsChanged();
        return changed;
    }

    private bool Sync(NavGrid grid, WorldStream stream)
    {
        var graph = grid.Graph;
        var geometry = grid.Geometry!;
        var build = grid.Build;
        _leaving.Clear();
        _arriving.Clear();
        foreach (var cell in graph.Slots.Select(pair => pair.Key))
        {
            if (!(stream.Cells.TryGetValue(cell, out var state) && state.Phase == CellPhase.Active))
                _leaving.Add(cell);
        }
        foreach (var (cell, state) in stream.Cells)
        {
            if (state.Phase == CellPhase.Released || graph.SlotOf(cell) >= 0 || grid.Building.ContainsKey(cell) || grid.Empty.Contains(cell) || !geometry.Contains(cell))
                continue;
            // Work that is collected ticks later cannot go through WorkerPool.Run, which blocks its caller. It runs on the system
            // thread pool, outside the CPU budget; whether that stays is open (docs/性能与资源设计.md, section 8).
#pragma warning disable RS0030
            grid.Building.Add(cell, Task.Run(() => NavChunkBuilder.Build(cell, build, geometry)));
#pragma warning restore RS0030
            ChunksBuilt++;
        }
        foreach (var cell in grid.Building.Keys.ToArray())
        {
            if (!stream.Cells.TryGetValue(cell, out var state) || state.Phase == CellPhase.Released)
                grid.Building.Remove(cell);
        }
        foreach (var (cell, state) in stream.Cells)
        {
            if (state.Phase != CellPhase.Active || !grid.Building.Remove(cell, out var task))
                continue;
            // The tick waits for a chunk that is not ready: when it arrives is decided by the state alone.
            var chunk = task.GetAwaiter().GetResult();
            if (chunk.NodeCount > 0)
                _arriving.Add(chunk);
            else
                grid.Empty.Add(cell);
        }
        return graph.Change(_leaving, _arriving);
    }

    // Chunk sets are new: tables per plan follow, every field on a graph that changed starts over (or is replayed from its record).
    private void GraphsChanged()
    {
        for (var plan = 0; plan < _profiles.Length; plan++)
            Fill(plan);
        foreach (var walker in Walkers)
        {
            var graph = GridOf(walker.PlanIndex).Graph;
            if (walker.GraphVersion == graph.Version && walker.Graph == graph)
                continue;
            walker.Graph = graph;
            walker.GraphVersion = graph.Version;
            var profile = _profiles[walker.PlanIndex];
            if (walker.Record is { } record)
                walker.Field = PathField.Restore(graph, profile, record.PreviousGoal, record.PreviousAnchor, record.PreviousAhead, record.PreviousPops, record.Goal, record.Anchor, record.Ahead, record.Pops);
            else
                walker.Field.Reset(graph, profile);
            walker.Record = null;
            walker.Home = NodeFor(walker.PlanIndex, walker.HomePosition, walker.HomeUp);
            walker.At = NavNode.None;
        }
    }

    private void Fill(int plan)
    {
        var graph = GridOf(plan).Graph;
        for (var slot = 0; slot < NavNode.MaxSlots; slot++)
            _profiles[plan].Set(slot, graph.Chunk(slot), _walkerPlans[plan]);
    }

    /// <summary>A body plan was replaced (hot reload): its costs are recompiled and the fields computed with the old ones are dropped.</summary>
    internal void PlanChanged(int index, CreaturePlan plan)
    {
        var profile = _profiles[index] = new NavProfile(new NavCostTable(plan, GridOf(index).Build.Cell));
        Fill(index);
        foreach (var walker in Walkers)
        {
            if (walker.PlanIndex != index)
                continue;
            walker.Field.Reset(GridOf(index).Graph, profile);
            walker.Record = null;
        }
    }

    /// <summary>Serial: the creature changed form (it lost its body or got a new one somewhere else), so its walker starts over.</summary>
    internal void Restart(int slot)
    {
        if (_byCreature[slot] is not { } walker)
            return;
        walker.Field.Reset(GridOf(walker.PlanIndex).Graph, _profiles[walker.PlanIndex]);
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
        var graph = GridOf(walker.PlanIndex).Graph;
        var field = walker.Field;
        var at = walker.At = NodeFor(walker.PlanIndex, creature.Chunks[0].Position, creature.Up);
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
        var graph = GridOf(walker.PlanIndex).Graph;
        return walker.At == goal || (Vector3.Distance(creature.Chunks[0].Position, graph.Position(goal)) < radius && Vector3.Dot(graph.Normal(goal), creature.Up) > 0.5f);
    }

    /// <summary>Per creature: the wish along the field, a little ahead, in the plane the body stands on; zero without a goal or a way.</summary>
    public Vector3 Steer(NavWalker walker, Creature creature)
    {
        var graph = GridOf(walker.PlanIndex).Graph;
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
            node = Rejoin(graph, field, Costs(creature.PlanIndex), at);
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
    private static NavNode Rejoin(NavGraph graph, PathField field, NavCostTable costs, NavNode at)
    {
        var best = NavNode.None;
        var bestCost = long.MaxValue;
        var count = graph.EdgeCount(at);
        for (var k = 0; k < count; k++)
        {
            var edge = graph.Edge(at, k);
            var step = costs.EdgeCost(graph, at, edge);
            if (step < 0 || !field.Covers(edge.Target) || step + field.Cost(edge.Target) >= bestCost)
                continue;
            best = edge.Target;
            bestCost = step + field.Cost(edge.Target);
        }
        return best;
    }

    private static Vector3 Direction(Vector3 value) => value.LengthSquared() < 1e-10f ? Vector3.Zero : Vector3.Normalize(value);

    // The main grid keeps the keys it had alone; the others are nav.grid.1 and up.
    private static string PrefixOf(int grid) => grid == 0 ? NavSetup.Prefix : $"{NavSetup.Prefix}grid.{grid}.";

    internal void Write(ParamWriter writer)
    {
        Budget.Write(writer, NavSetup.Prefix + "budget.");
        writer.Set(NavSetup.Prefix + "grid_count", Grids.Length - 1);
        for (var k = 0; k < Grids.Length; k++)
        {
            var grid = Grids[k];
            var prefix = PrefixOf(k);
            if (k > 0)
                writer.Set(prefix + "name", grid.Name);
            grid.Build.Write(writer, prefix);
            foreach (var (slot, cell, hash) in grid.RecordedSlots ?? grid.Graph.Slots.Select(pair => (pair.Value, pair.Key, grid.Graph.Chunk(pair.Value)!.ContentHash)))
                writer.Set(prefix + SlotPrefix + slot.ToString(CultureInfo.InvariantCulture), $"{cell} {ParamWriter.FormatHex(hash)}");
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
        var gridCount = reader.GetInt32(NavSetup.Prefix + "grid_count");
        if (gridCount is < 0 or > NavSetup.MaxGrids)
            throw new FormatException($"state: {NavSetup.Prefix}grid_count must be 0..{NavSetup.MaxGrids}");
        var others = new List<NavGridParams>(gridCount);
        var made = ImmutableArray.CreateBuilder<NavGrid>(gridCount + 1);
        for (var k = 0; k <= gridCount; k++)
        {
            var name = k == 0 ? NavGrid.MainName : reader.GetString(PrefixOf(k) + "name");
            var build = NavBuildParams.Read(reader, PrefixOf(k));
            if (k > 0)
                others.Add(new NavGridParams(name, build.Cell, build.Portal));
            made.Add(new NavGrid(name, build) { RecordedSlots = ReadSlots(reader, PrefixOf(k) + SlotPrefix) });
        }
        NavSetup.ValidateGrids(others);
        var grids = made.MoveToImmutable();
        var budget = NavBudgetParams.Read(reader, NavSetup.Prefix + "budget.");
        var count = reader.GetInt32(NavSetup.Prefix + "walker_count");
        if (count < 0 || count > creatures.Count)
            throw new FormatException($"state: {NavSetup.Prefix}walker_count must be 0..{creatures.Count}");
        var planGrids = plans.Select(plan => Choose(grids, plan)).ToArray();
        var profiles = plans.Select((plan, i) => new NavProfile(new NavCostTable(plan, planGrids[i].Build.Cell))).ToArray();
        var walkers = ImmutableArray.CreateBuilder<NavWalker>(count);
        for (var k = 0; k < count; k++)
        {
            var prefix = $"{NavSetup.Prefix}walker.{k}.";
            if (!Handle.TryParse(reader.GetString(prefix + "creature"), out var creature) || !creatures.IsAlive(creature) || (k > 0 && creature.Index <= walkers[k - 1].Creature.Index))
                throw new FormatException($"state: {reader.Prefix}{prefix}creature must be the handle of a creature that is alive, walkers in slot order");
            var plan = bodies[creature.Index]!.PlanIndex;
            var walker = NewWalker(creature, plan, TerrainDesc.ReadVector(reader, prefix + "home"), TerrainDesc.ReadVector(reader, prefix + "home_up"), planGrids[plan].Graph, profiles);
            walker.Pending = reader.GetInt32(prefix + "request");
            walker.Record = new FieldRecord(ReadNode(reader, prefix + "field.goal", true), ReadNode(reader, prefix + "field.anchor", true), reader.GetInt32(prefix + "field.ahead"), reader.GetInt64(prefix + "field.pops"), ReadNode(reader, prefix + "field.previous_goal", true), ReadNode(reader, prefix + "field.previous_anchor", true), reader.GetInt32(prefix + "field.previous_ahead"), reader.GetInt64(prefix + "field.previous_pops"));
            if (walker.Pending < 0)
                throw new FormatException($"state: {prefix}request must not be negative");
            walkers.Add(walker);
        }
        var nav = new NavSystem(grids, budget, terrain == null, creatures.Capacity, walkers.MoveToImmutable(), profiles, planGrids);
        if (terrain != null)
            nav.BindAll(terrain);
        return nav;
    }

    // A slot table, by slot.
    private static List<(int Slot, CellId Cell, ulong Hash)> ReadSlots(ParamReader reader, string prefix)
    {
        var slots = new List<(int Slot, CellId Cell, ulong Hash)>();
        foreach (var key in reader.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            var parts = reader.GetString(key).Split(' ');
            if (!int.TryParse(key.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || slot >= NavNode.MaxSlots || parts.Length != 2 || !CellId.TryParse(parts[0], out var cell) || !parts[1].StartsWith("0x", StringComparison.Ordinal) || !ulong.TryParse(parts[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash))
                throw new FormatException($"key '{reader.Prefix}{key}' must be {prefix}<slot> = <x>_<y>_<z> 0x<chunk hash>");
            slots.Add((slot, cell, hash));
        }
        slots.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        if (slots.Select(slot => slot.Slot).Distinct().Count() != slots.Count || slots.Select(slot => slot.Cell).Distinct().Count() != slots.Count)
            throw new FormatException($"state: {prefix}* names a slot or a cell twice");
        return slots;
    }
}
