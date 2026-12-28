using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>Where and as what one creature starts: plan index, spawn (x, z), facing.</summary>
/// <param name="Height">Of the ground it stands on (y). Only read where there is no terrain: on a terrain it stands on the terrain's surface at (x, z).</param>
/// <param name="Scene">Id of the scene entity it stands for (<see cref="CreatureField.Find(string)"/>). Only read when the field is built.</param>
public readonly record struct CreatureSpawn(int Plan, Vector2 Position, float Yaw, float Height = 0f, string? Scene = null);

/// <summary>
/// Everything needed to build a <see cref="CreatureField"/>: the terrain (null: the solids of a streamed world,
/// <see cref="WorldStream"/>, are the ground), the body plans, the spawns and, optionally, navigation. <see cref="FromScene"/> reads the engine part of a scene and the creature files it names; a game adds
/// its own spawns and walkers before <see cref="CreatureField.Create"/>.
/// </summary>
/// <param name="Capacity">Most creatures the world can hold at a time, those that come while it runs included.</param>
public sealed record CreatureSetup(TerrainDesc? Terrain, ImmutableArray<CreaturePlan> Plans, ImmutableArray<CreatureSpawn> Spawns, NavSetup? Nav = null, OffscreenSetup? Offscreen = null, int Capacity = CreatureSetup.MaxCreatures)
{
    public const int MaxPlans = 16;
    public const int MaxCreatures = 1024;

    private readonly bool _isStreamed;

    /// <summary>The world is made of regions: the solids of its <see cref="WorldStream"/> are ground, beside the terrain if there is one. Always so without a terrain.</summary>
    public bool IsStreamed
    {
        get => _isStreamed || Terrain == null;
        init => _isStreamed = value;
    }

    /// <summary>Throws if the setup breaks a limit that state import enforces (so every created field can round-trip its state).</summary>
    public void Validate()
    {
        if (Plans.Length is < 1 or > MaxPlans || Capacity is < 1 or > MaxCreatures || Spawns.Length > Capacity)
            throw new FormatException($"setup: 1..{MaxPlans} plans, a capacity of 1..{MaxCreatures} and at most as many creatures as that");
        for (var i = 0; i < Plans.Length; i++)
            Plans[i].Validate($"setup plan {i}");
        foreach (var spawn in Spawns)
        {
            if (spawn.Plan < 0 || spawn.Plan >= Plans.Length)
                throw new FormatException($"setup: spawn plan must be 0..{Plans.Length - 1}");
        }
        Nav?.Validate(Spawns.Length);
        Offscreen?.Validate("setup offscreen");
    }

    /// <summary>
    /// The engine part of a scene: <see cref="TerrainDesc.FromScene"/> (a scene made of regions needs none), the <see cref="Creatures"/> with their plans
    /// (<see cref="PlanPaths"/>, read through <paramref name="loadCreature"/>), <see cref="NavSetup.FromScene"/> and
    /// <see cref="OffscreenSetup.FromScene"/> (<paramref name="world"/> gives the passages).
    /// </summary>
    public static CreatureSetup FromScene(ComposedScene scene, Func<string, ParamFile> loadCreature, WorldFile? world = null)
    {
        var paths = PlanPaths(scene);
        if (paths.Length is < 1 or > MaxPlans)
            throw new FormatException($"{scene.Files[0].Path}: creatures of 1..{MaxPlans} different plans are needed, got {paths.Length}");
        var spawns = ImmutableArray.CreateBuilder<CreatureSpawn>();
        foreach (var entity in Creatures(scene))
            spawns.Add(new CreatureSpawn(paths.IndexOf(entity.Get<CreatureComponent>().Plan), new Vector2(entity.Position.X, entity.Position.Z), entity.YawPitch.Yaw * MathUtil.DegToRad, entity.Position.Y, entity.Id));
        if (spawns.Count > MaxCreatures)
            throw new FormatException($"{scene.Files[0].Path}: at most {MaxCreatures} creatures");
        var isStreamed = scene.Each<RegionComponent>().Any();
        var terrain = isStreamed && !scene.Each<TerrainComponent>().Any() ? null : TerrainDesc.FromScene(scene);
        var nav = NavSetup.FromScene(scene);
        // The graph over a terrain is built from the terrain alone: better no world than walkers that walk through walls.
        if (terrain != null && isStreamed && nav != null && scene.Each<ColliderComponent>().Any())
            throw new FormatException($"{scene.Files[0].Path}: navigation over a terrain does not see colliders yet: take the terrain or the colliders out");
        return new CreatureSetup(terrain, [.. paths.Select(path => CreaturePlan.FromFile(loadCreature(path)))], spawns.ToImmutable(), nav, OffscreenSetup.FromScene(scene, world)) { IsStreamed = isStreamed };
    }

    /// <summary>The entities with a <see cref="CreatureComponent"/> in creature order: by its order value, then by id.</summary>
    public static ImmutableArray<ComposedEntity> Creatures(ComposedScene scene) => [.. scene.Each<CreatureComponent>().OrderBy(item => item.Component.Order).Select(item => item.Entity)];

    /// <summary>The creature files of the scene in plan order: each where the first creature using it comes.</summary>
    public static ImmutableArray<string> PlanPaths(ComposedScene scene)
    {
        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var entity in Creatures(scene))
        {
            var path = entity.Get<CreatureComponent>().Plan;
            if (path.Length == 0)
                throw new FormatException($"{entity.Id}: creature.plan names no creature file");
            if (!paths.Contains(path))
                paths.Add(path);
        }
        return paths.ToImmutable();
    }
}

/// <summary>
/// What moves the creatures of a <see cref="CreatureField"/>; the game supplies it. <see cref="Think"/> runs once per tick
/// on the simulation thread before any body steps (it may draw from the world's generator); <see cref="Act"/> then runs
/// once per creature inside the body shards, possibly on worker threads, and may touch only that creature's own data.
/// </summary>
public interface ICreatureDriver
{
    void Think(CreatureField field, World world, InputFrame input);

    /// <summary>
    /// Wish of creature <paramref name="creature"/> for this tick: world space direction, magnitude 0..1. <paramref name="query"/> is the shard's own terrain query.
    /// Creatures cannot be spawned or removed here, however many threads there are.
    /// </summary>
    Vector3 Act(Handle creature, ISurfaceQuery query);

    /// <summary>
    /// The creature left the world at the end of the tick; <paramref name="creature"/> is stale, its slot may be taken again.
    /// Drop what the game keeps for it. Comes in slot order, before any <see cref="Spawned"/> of the same tick.
    /// </summary>
    void Removed(CreatureField field, World world, Handle creature)
    {
    }

    /// <summary>A creature came into the world at the end of the tick (not those the world was built with): it can be asked about, and acts from the next tick on. In slot order.</summary>
    void Spawned(CreatureField field, World world, Handle creature)
    {
    }
}

/// <summary>
/// The creatures of a <see cref="CreatureField"/> by slot. <c>foreach</c> and LINQ give those that are there, in slot order;
/// asking for an empty slot or with a stale handle throws (<see cref="CreatureField.IsAlive"/>, <see cref="CreatureField.FormOf(int)"/>).
/// </summary>
public readonly struct CreatureList : IEnumerable<Creature>
{
    private readonly CreatureField _field;

    internal CreatureList(CreatureField field)
    {
        _field = field;
    }

    /// <summary>Slots [0, Length) are all that were ever used, some of them may be empty: not the number of creatures (<see cref="CreatureField.Count"/>).</summary>
    public int Length => _field.HighWater;

    public Creature this[int slot] => _field.BodyAt(slot);

    public Creature this[Handle creature] => _field.BodyOf(creature);

    public Enumerator GetEnumerator() => new(_field);

    IEnumerator<Creature> IEnumerable<Creature>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator : IEnumerator<Creature>
    {
        private readonly CreatureField _field;
        private int _slot = -1;

        internal Enumerator(CreatureField field)
        {
            _field = field;
        }

        public readonly Creature Current => _field.BodyAt(_slot);

        readonly object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            while (++_slot < _field.HighWater)
            {
                if (_field.HasBodyAt(_slot))
                    return true;
            }
            return false;
        }

        public void Reset() => _slot = -1;

        public readonly void Dispose()
        {
        }
    }
}

/// <summary>
/// Engine module for creatures (S3), id <see cref="ModuleId"/>: terrain with its Jolt collision, the body plans, the
/// creatures and, optionally, navigation (S8, <see cref="Nav"/>). Each tick the <see cref="Driver"/> thinks first (serial),
/// then the bodies step, each with the wish the driver gives it (zero without a driver); a body reads only itself and the
/// static terrain, so with <see cref="Parallelism"/> above 1 the bodies step in fixed shards on <see cref="WorkerPool.Shared"/>
/// and the result does not depend on the shard count or on how many threads the pool has.
/// In a streamed world there is no terrain: the bodies stand on the active cells of the world's <see cref="WorldStream"/>,
/// in the same shards where its cells can be read from several threads (<see cref="WorldStream.Threads"/>), and a creature
/// stands still while a cell around it that holds solids is not active; navigation
/// there follows the active cells (<see cref="NavSystem.Sync"/>) before the driver thinks.
/// <para>
/// Creatures come and go while the world runs: <see cref="TrySpawn"/> and <see cref="Remove"/> are requests carried out when
/// the tick ends (<see cref="SlotTable"/>). Whatever outlives a tick refers to a creature by its <see cref="Handle"/>, never by
/// the bare slot, which another creature may have by then; slots are for loops and for arrays beside the field.
/// </para>
/// <para>
/// A creature keeps its handle for good, but not always its body (docs/引擎MVP架构.md 第 3 节, <see cref="FormOf(int)"/>): with an
/// <see cref="OffscreenSetup"/> the ones far from the focus are in abstract form, a place on the <see cref="OffscreenGraph"/>
/// that moves every few ticks, and get a body again when the focus comes near. Only creatures in
/// <see cref="CreatureForm.Entity"/> step, think and are in <see cref="Creatures"/> with a body that means anything.
/// </para>
/// </summary>
[State]
public sealed partial class CreatureField : IWorldModule, ITickBoundary, IDisposable
{
    [Id("creature.field")] public const string ModuleId = "creature.field";

    private const string Prefix = "field.";
    private const string CreaturePrefix = "creature.";
    private const string GroundKey = Prefix + "ground";
    private const string StreamGround = "stream";
    private const string NoTerrain = "the creatures of a streamed world have no terrain";

    /// <summary>Around a creature's middle (m): farther than any body reaches and feels in a tick.</summary>
    private const float FreezeRadius = 2f;

    /// <summary>What a creature that is still spawning will be.</summary>
    [State]
    private partial struct Arrival
    {
        [StateField("plan")] public int Plan;
        [StateField("position")] public Vector2 Position;
        [StateField("height")] public float Height;
        [StateField("yaw")] public float Yaw;
        [StateField("walker")] public bool IsWalker;
    }

    [StateByHand("Write: field.plan_count and plan.<i>.*")] private readonly List<CreaturePlan> _plans;
    [StateByHand("Write: terrain.*, when there is one")] private readonly Terrain? _terrain;
    [NotState("built from the terrain")] private readonly TerrainCollision? _collision;
    [StateByHand("Write: field.ground")] private readonly bool _streamed;
    // Beside the slot table, all of its capacity: who is there, in which form, and what the spawning ones will be.
    [StateByHand("Write: creature.capacity, .high_water, .free_head and .slot.<i>.*")] private readonly SlotTable _slots;
    [StateByHand("Write: creature.<i>.*")] private readonly Creature?[] _bodies;
    [StateByHand("Write: creature.<i>.spawn.* of a creature that is spawning")] private readonly Arrival[] _arrivals;
    [NotState("query objects of the step that is running, of the terrain alone")] private ISurfaceQuery[] _queries = [];
    [NotState("the stream itself as the query of the only shard")] private ISurfaceQuery[] _streamQuery = [];
    // Per slot, for the shards of a step: no body to step (abstract form) or frozen this tick.
    [NotState("filled anew in every step")] private readonly bool[] _skipped;
    [NotState("the stream module of the world, found again by Connect")] private WorldStream? _stream;

    private CreatureField(Terrain? terrain, TerrainCollision? collision, bool streamed, List<CreaturePlan> plans, SlotTable slots, Creature?[] bodies, NavSystem? nav, OffscreenSetup? offscreen)
    {
        _terrain = terrain;
        _collision = collision;
        _streamed = streamed;
        _plans = plans;
        _slots = slots;
        _bodies = bodies;
        Nav = nav;
        Offscreen = offscreen;
        _arrivals = new Arrival[slots.Capacity];
        _skipped = new bool[slots.Capacity];
        _forms = new CreatureForm[slots.Capacity];
        _travels = new OffscreenTravel[slots.Capacity];
        for (var i = 0; i < _forms.Length; i++)
            _forms[i] = slots.IsAliveAt(i) ? CreatureForm.Entity : CreatureForm.Gone;
    }

    public string Id => ModuleId;

    /// <summary>S8 navigation, or null when the scene has none.</summary>
    [StateByHand("Write: field.nav and nav.*")]
    public NavSystem? Nav { get; }

    /// <summary>The world is made of regions: the solids of its stream are ground, beside the <see cref="Terrain"/> if there is one.</summary>
    public bool IsStreamed => _streamed;

    /// <summary>There is a terrain; a streamed world needs none.</summary>
    public bool HasTerrain => _terrain != null;

    /// <summary>Throws without one (<see cref="HasTerrain"/>).</summary>
    public Terrain Terrain => _terrain ?? throw new InvalidOperationException(NoTerrain);

    /// <summary>The terrain alone, without the solids of a streamed world (<see cref="Surface"/> has both). Throws without a terrain.</summary>
    public TerrainCollision Collision => _collision ?? throw new InvalidOperationException(NoTerrain);

    /// <summary>
    /// What the creatures stand on, for the simulation thread: the streamed world once it is attached (it answers for the
    /// terrain too), else the terrain; nothing in a world without a terrain before that.
    /// </summary>
    public ISurfaceQuery Surface => (ISurfaceQuery?)_stream ?? (ISurfaceQuery?)_collision ?? EmptySurface.Instance;

    public IReadOnlyList<CreaturePlan> Plans => _plans;

    /// <summary>The creatures of the world, whatever their form; the body of one that is not <see cref="CreatureForm.Entity"/> means nothing.</summary>
    public CreatureList Creatures => new(this);

    /// <summary>Most creatures there can be at a time; arrays beside the field have this length.</summary>
    public int Capacity => _slots.Capacity;

    /// <summary>Creatures that are there now.</summary>
    public int Count => _slots.Count;

    internal int HighWater => _slots.HighWater;

    /// <summary>What the last tick added, in slot order, for the presentation (<see cref="SlotTable.Spawned"/>).</summary>
    public ReadOnlySpan<Handle> Spawned => _slots.Spawned;

    /// <summary>What the last tick removed, in slot order; the handles are stale. As <see cref="Spawned"/>.</summary>
    public ReadOnlySpan<Handle> Removed => _slots.Removed;

    /// <summary>The creature is there: its handle is not stale, and it is not one that is still spawning.</summary>
    public bool IsAlive(Handle creature) => _slots.IsAlive(creature);

    /// <summary>Handle of the creature in slot <paramref name="slot"/>, or none when the slot is empty.</summary>
    public Handle HandleAt(int slot) => _slots.HandleAt(slot);

    /// <summary>The creature made from scene entity <paramref name="sceneId"/>, also after a state was read; none when there never was one or it is gone.</summary>
    public Handle Find(string sceneId) => _slots.Find(sceneId);

    /// <summary>The creature a component field names; none for an empty reference.</summary>
    public Handle Find(EntityRef entity) => entity.IsNone ? Handle.None : _slots.Find(entity.Id);

    /// <summary>The creature, or false when the handle is stale or it is still spawning.</summary>
    public bool TryGet(Handle creature, [NotNullWhen(true)] out Creature? body)
    {
        body = _slots.IsAlive(creature) ? _bodies[creature.Index] : null;
        return body != null;
    }

    internal bool HasBodyAt(int slot) => _bodies[slot] != null;

    internal Creature BodyAt(int slot)
    {
        if (_bodies[slot] is not { } body)
            return ThrowEmpty(slot);
        return body;
    }

    internal Creature BodyOf(Handle creature)
    {
        RequireAlive(creature);
        return _bodies[creature.Index]!;
    }

    private void RequireAlive(Handle creature)
    {
        if (!_slots.IsAlive(creature))
            ThrowStale(creature);
    }

    [DoesNotReturn]
    private static Creature ThrowEmpty(int slot) => throw new InvalidOperationException($"there is no creature in slot {slot}");

    [DoesNotReturn]
    private static void ThrowStale(Handle creature) => throw new InvalidOperationException($"creature {creature} is not in the world");

    /// <summary>
    /// Asks for a creature (serial: from a driver's Think or a module's Step, never from <see cref="ICreatureDriver.Act"/>). Its
    /// handle may be kept from now on; it is there from the end of the tick, with a body, and acts from the next tick on. With
    /// <paramref name="isWalker"/> it gets a <see cref="NavWalker"/>. False when the world holds <see cref="Capacity"/>
    /// creatures; what then is up to the game.
    /// </summary>
    public bool TrySpawn(in CreatureSpawn spawn, bool isWalker, out Handle creature)
    {
        if (spawn.Plan < 0 || spawn.Plan >= _plans.Count || !float.IsFinite(spawn.Position.X + spawn.Position.Y + spawn.Height + spawn.Yaw))
            throw new ArgumentException($"plan must be 0..{_plans.Count - 1} and the place finite, got {spawn}", nameof(spawn));
        if (isWalker && Nav == null)
            throw new ArgumentException("the world has no navigation", nameof(isWalker));
        if (!_slots.TrySpawn(out creature))
            return false;
        _arrivals[creature.Index] = new Arrival { Plan = spawn.Plan, Position = spawn.Position, Height = spawn.Height, Yaw = spawn.Yaw, IsWalker = isWalker };
        return true;
    }

    /// <summary>
    /// Takes a creature out of the world for good (serial, as <see cref="TrySpawn"/>). It is <see cref="CreatureForm.Gone"/> at
    /// once: it neither acts nor meets anybody any more; its handle is stale and its slot free when the tick ends. False when
    /// there is nothing to do: the handle is stale, or it was removed in this tick already.
    /// </summary>
    public bool Remove(Handle creature)
    {
        var isThere = _slots.IsAlive(creature);
        if (!_slots.Remove(creature))
            return false;
        // One that is still spawning is simply given up.
        if (!isThere)
            return true;
        var index = creature.Index;
        var place = PositionOf(index);
        _forms[index] = CreatureForm.Gone;
        _travels[index] = new OffscreenTravel(-1, place, -1, 0, 0);
        _bodies[index]!.Restand(place, 0f);
        Nav?.Restart(index);
        return true;
    }

    void ITickBoundary.BeginTick() => _slots.ClearChanges();

    // First everybody who goes, then everybody who comes, then the game hears of both: it sees the world of the next tick.
    void ITickBoundary.EndTick(World world)
    {
        if (!_slots.Commit())
            return;
        var walkersChanged = false;
        foreach (var creature in _slots.Removed)
        {
            walkersChanged |= Nav != null && Nav.RemoveWalker(creature);
            _bodies[creature.Index] = null;
            _forms[creature.Index] = CreatureForm.Gone;
            _travels[creature.Index] = default;
        }
        foreach (var creature in _slots.Spawned)
        {
            ref var arrival = ref _arrivals[creature.Index];
            var body = _bodies[creature.Index] = Stand(arrival);
            _forms[creature.Index] = CreatureForm.Entity;
            if (arrival.IsWalker)
            {
                Nav!.AddWalker(creature, body);
                walkersChanged = true;
            }
            arrival = default;
        }
        if (walkersChanged)
            Nav!.WalkersChanged();
        if (Driver is not { } driver)
            return;
        foreach (var creature in _slots.Removed)
            driver.Removed(this, world, creature);
        foreach (var creature in _slots.Spawned)
            driver.Spawned(this, world, creature);
    }

    private Creature Stand(in Arrival arrival)
    {
        var plan = _plans[arrival.Plan];
        if (_collision == null)
            return Creature.Place(plan, arrival.Plan, new Vector3(arrival.Position.X, arrival.Height, arrival.Position.Y), arrival.Yaw);
        return Creature.Spawn(plan, arrival.Plan, _collision, arrival.Position.X, arrival.Position.Y, arrival.Yaw);
    }

    /// <summary>Decides every creature's wish each tick; not state (the module that drives the creatures writes its own).</summary>
    [NotState("the module that drives the creatures writes its own state")]
    public ICreatureDriver? Driver { get; set; }

    /// <summary>Shards of the body step, run on <see cref="WorkerPool.Shared"/> (1 = on the calling thread). Not state: any value gives the same result.</summary>
    [NotState("any value gives the same result")]
    public int Parallelism { get; set; } = 1;

    /// <summary>The thread count for readers of <see cref="Collision"/>, or 1 in a streamed world, where <see cref="Surface"/> is to be asked.</summary>
    public int ShardsFor(int parallelism) => _streamed ? 1 : Shards(parallelism);

    /// <summary>True while the creature in slot <paramref name="slot"/> stands still because the ground around it is not loaded.</summary>
    public bool IsFrozen(int slot) => _streamed && _forms[slot] == CreatureForm.Entity && (_stream == null || !_stream.IsActiveAround(BodyAt(slot).Center, FreezeRadius));

    /// <inheritdoc cref="IsFrozen(int)"/>
    public bool IsFrozen(Handle creature) => _slots.IsAlive(creature) && IsFrozen(creature.Index);

    /// <summary>
    /// Finds the ground of a streamed world and gives it the terrain, if there is one, as solids of its own
    /// (<see cref="WorldStream.SetGround"/>); the host calls it once the world has its <see cref="WorldStream"/>, so that the
    /// creatures can be shown before the first step. Stepping does it too.
    /// </summary>
    public void Connect(World world)
    {
        if (!_streamed || _stream != null)
            return;
        _stream = world.Get<WorldStream>() ?? throw new InvalidOperationException("the creatures of a world made of regions need the world's stream");
        _streamQuery = [_stream];
        if (_collision != null)
            _stream.SetGround(_collision);
    }

    /// <summary>Builds the field and, if the setup has navigation, its navigation (on a terrain with all chunks; in a streamed world they come with the cells).</summary>
    public static CreatureField Create(CreatureSetup setup)
    {
        setup.Validate();
        var slots = new SlotTable(setup.Capacity);
        foreach (var spawn in setup.Spawns)
            slots.TryAllocate(out _, spawn.Scene);
        var bodies = new Creature?[setup.Capacity];
        if (setup.Terrain == null)
        {
            for (var i = 0; i < setup.Spawns.Length; i++)
            {
                var spawn = setup.Spawns[i];
                bodies[i] = Creature.Place(setup.Plans[spawn.Plan], spawn.Plan, new Vector3(spawn.Position.X, spawn.Height, spawn.Position.Y), spawn.Yaw);
            }
            return new CreatureField(null, null, true, [.. setup.Plans], slots, bodies, setup.Nav == null ? null : NavSystem.Create(setup.Nav, null, setup.Plans, slots, bodies), setup.Offscreen);
        }
        var terrain = new Terrain(setup.Terrain);
        var collision = new TerrainCollision(terrain);
        try
        {
            for (var i = 0; i < setup.Spawns.Length; i++)
            {
                var spawn = setup.Spawns[i];
                bodies[i] = Creature.Spawn(setup.Plans[spawn.Plan], spawn.Plan, collision, spawn.Position.X, spawn.Position.Y, spawn.Yaw);
            }
            var nav = setup.Nav == null ? null : NavSystem.Create(setup.Nav, terrain, setup.Plans, slots, bodies);
            return new CreatureField(terrain, collision, setup.IsStreamed, [.. setup.Plans], slots, bodies, nav, setup.Offscreen);
        }
        catch
        {
            collision.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Replaces body plan <paramref name="index"/> (hot reload) for every creature using it; takes effect on the next
    /// tick. The chunk and limb counts must stay the same (the state has one entry per chunk and limb): returns false and
    /// changes nothing otherwise.
    /// </summary>
    public bool SetPlan(int index, CreaturePlan plan)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _plans.Count);
        plan.Validate("plan");
        var old = _plans[index];
        if (old.Chunks.Length != plan.Chunks.Length || old.LimbCount != plan.LimbCount || (Nav != null && !Nav.Accepts(index, plan)))
            return false;
        _plans[index] = plan;
        foreach (var creature in Creatures)
        {
            if (creature.PlanIndex == index)
                creature.Plan = plan;
        }
        Nav?.PlanChanged(index, plan);
        return true;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Step(World world, InputFrame input)
    {
        Connect(world);
        if (_stream != null)
            Nav?.Sync(_stream);
        StepForms(world);
        Driver?.Think(this, world, input);
        var shards = Shards(Parallelism);
        var queries = Queries(ref shards);
        // Which creatures stand still or have no body is decided before the shards start: that reads the stream's cells and its source,
        // which belong to this thread. The bodies then read only the solids, each shard through queries of its own.
        for (var i = 0; i < HighWater; i++)
            _skipped[i] = _forms[i] != CreatureForm.Entity || IsFrozen(i);
        // One shard goes through the pool too: what Act may not do then fails the same with any number of threads.
        WorkerPool.Shared.Run(new StepJob(this, shards, queries, world.TickSeconds), shards, 1);
    }

    // One query object per shard: the stream's (they answer for the terrain too), or without a stream the terrain's. A
    // stream whose solids can be read from one thread only leaves one shard.
    private IReadOnlyList<ISurfaceQuery> Queries(ref int shards)
    {
        if (_stream == null)
        {
            if (_queries.Length < shards)
                EnsureQueries(shards);
            return _queries;
        }
        if (shards > 1 && _stream.Threads(shards) is { } threads)
            return threads;
        shards = 1;
        return _streamQuery;
    }

    // Rare (Parallelism grew): kept out of Step so the per-tick path has no allocation site.
    private void EnsureQueries(int shards) => _queries = [.. Enumerable.Range(0, shards).Select(shard => shard == 0 ? (ISurfaceQuery)Collision : Collision.CreateQuery())];

    /// <summary>Steps shards [start, end) of one tick, each through its own query.</summary>
    private readonly struct StepJob(CreatureField field, int shards, IReadOnlyList<ISurfaceQuery> queries, float dt) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var shard = start; shard < end; shard++)
                field.StepShard(shard, shards, queries[shard], dt);
        }
    }

    private int Shards(int parallelism) => Math.Clamp(parallelism, 1, Math.Max(1, HighWater));

    private void StepShard(int shard, int shards, ISurfaceQuery query, float dt)
    {
        for (var i = shard; i < HighWater; i += shards)
        {
            if (!_skipped[i])
                StepBody(i, query, dt);
        }
    }

    private void StepBody(int slot, ISurfaceQuery query, float dt)
    {
        var wish = Driver?.Act(_slots.HandleAt(slot), query) ?? Vector3.Zero;
        _bodies[slot]!.Step(wish, query, dt);
    }

    public void Write(ParamWriter writer)
    {
        if (_streamed)
            writer.Set(GroundKey, StreamGround);
        _terrain?.Desc.Write(writer);
        writer.Set(Prefix + "plan_count", _plans.Count);
        for (var i = 0; i < _plans.Count; i++)
            _plans[i].Write(writer, $"plan.{i}.");
        _slots.WriteState(writer, CreaturePrefix);
        for (var i = 0; i < HighWater; i++)
        {
            if (_slots.PhaseAt(i) != SlotPhase.Free)
                WriteCreature(writer, i, $"{CreaturePrefix}{i}.");
        }
        writer.Set(Prefix + "nav", Nav == null ? 0 : 1);
        Nav?.Write(writer);
        writer.Set(OffscreenKey, Offscreen == null ? 0 : 1);
        Offscreen?.Write(writer);
    }

    /// <summary>Reads what <see cref="Write"/> wrote (registered by <see cref="WorldModuleRegistry.RegisterEngineModules"/>).</summary>
    public static CreatureField Read(ParamReader reader)
    {
        var planCount = reader.GetInt32(Prefix + "plan_count");
        if (planCount is < 1 or > CreatureSetup.MaxPlans)
            throw new FormatException($"state: {Prefix}plan_count must be 1..{CreatureSetup.MaxPlans}");
        var plans = new List<CreaturePlan>(planCount);
        for (var i = 0; i < planCount; i++)
            plans.Add(CreaturePlan.Read(reader, $"plan.{i}."));
        var slots = SlotTable.ReadState(reader, CreaturePrefix);
        if (slots.Capacity > CreatureSetup.MaxCreatures)
            throw new FormatException($"state: {CreaturePrefix}capacity must be 1..{CreatureSetup.MaxCreatures}");
        var bodies = new Creature?[slots.Capacity];
        var forms = new CreatureForm[slots.Capacity];
        var travels = new OffscreenTravel[slots.Capacity];
        var arrivals = new Arrival[slots.Capacity];
        for (var i = 0; i < slots.Capacity; i++)
        {
            var prefix = $"{CreaturePrefix}{i}.";
            forms[i] = CreatureForm.Gone;
            if (slots.PhaseAt(i) == SlotPhase.Spawning)
                arrivals[i] = ReadArrival(reader, prefix, plans.Count);
            else if (slots.IsAliveAt(i))
                bodies[i] = ReadCreature(reader, prefix, plans, slots.PhaseAt(i), out forms[i], out travels[i]);
        }
        var isStreamed = reader.Has(GroundKey);
        if (isStreamed && reader.GetString(GroundKey) != StreamGround)
            throw new FormatException($"state: {GroundKey} must be {StreamGround}");
        // A world of regions may have a terrain beside its stream; then its keys are there.
        var terrain = isStreamed && !reader.Has(TerrainDesc.Prefix + "seed") ? null : new Terrain(TerrainDesc.Read(reader));
        var hasNav = reader.GetInt32(Prefix + "nav");
        if (hasNav is not (0 or 1))
            throw new FormatException($"state: {Prefix}nav must be 0 or 1, got {hasNav}");
        if (hasNav == 0 && arrivals.Any(arrival => arrival.IsWalker))
            throw new FormatException($"state: {CreaturePrefix}<i>.spawn.walker needs {Prefix}nav = 1");
        var nav = hasNav == 1 ? NavSystem.Read(reader, terrain, plans, slots, bodies) : null;
        var offscreen = ReadOffscreen(reader, slots, forms, travels);
        // Everything is read before the native collision object exists, so a bad state cannot leak it.
        var field = new CreatureField(terrain, terrain == null ? null : new TerrainCollision(terrain), isStreamed, plans, slots, bodies, nav, offscreen);
        arrivals.CopyTo(field._arrivals, 0);
        forms.CopyTo(field._forms, 0);
        travels.CopyTo(field._travels, 0);
        return field;
    }

    public void Dispose()
    {
        if (_collision == null)
            return;
        // The stream must not ask a terrain that is gone.
        _stream?.SetGround(null);
        _collision.Dispose();
    }

    // Nothing to stand on: a streamed world without a terrain whose stream is not attached yet.
    private sealed class EmptySurface : ISurfaceQuery
    {
        public static readonly EmptySurface Instance = new();

        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = default;
            return false;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            return false;
        }
    }
}

/// <summary>Limb phase change derived from state: a foot touched down or lifted off during the last tick.</summary>
public readonly record struct FootEvent(int Limb, bool Down);

/// <summary>
/// Events are derived from state, never stored (P2): a limb whose <see cref="Limb.PhaseTicks"/> is 0 changed phase in
/// the last tick. Pure function of the current state, so replays and state imports give the same events.
/// </summary>
public static class CreatureEvents
{
    public static int FootEvents(Creature creature, Span<FootEvent> events)
    {
        var count = 0;
        var limbs = creature.Limbs.Limbs;
        for (var i = 0; i < limbs.Length && count < events.Length; i++)
        {
            if (limbs[i].PhaseTicks == 0)
                events[count++] = new FootEvent(i, limbs[i].Planted);
        }
        return count;
    }

    /// <summary>True on the tick support was regained after a fall (gravity switches off).</summary>
    public static bool Landed(Creature creature) => creature.Sense.Support == Math.Max(1, creature.Plan.RegainTicks);
}
