using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>
/// The entities of one kind, as a world module: up to <see cref="Capacity"/> values of the game's state struct
/// <typeparamref name="T"/>, referred to by <see cref="Handle"/>. The struct is all a game declares
/// (docs/模拟状态与回放格式.md 2.2 节); what happens to the entities is the business of the game's own modules.
/// <para>
/// <see cref="TrySpawn"/> and <see cref="Remove"/> are requests carried out when the tick ends (<see cref="SlotTable"/>);
/// the values themselves may change at any time, in a parallel job only by the job that owns the entity. In a tick without
/// requests, and in one with, nothing is allocated.
/// </para>
/// </summary>
/// <example><code>
/// [State]
/// public partial struct Crate
/// {
///     [StateField("position")] public Vector3 Position;
///     [StateField("on")] public Handle On;
/// }
///
/// registry.RegisterEntities&lt;Crate&gt;(CratesId);                       // reading a state
/// var crates = new EntityStore&lt;Crate&gt;(CratesId, capacity: 64);      // building a world
/// crates.Populate&lt;CrateComponent&gt;(scene, (entity, crate) =&gt; new Crate { Position = entity.Position, On = crates.Find(crate.On) });
/// world.AddModule(crates);
/// </code></example>
[State]
public sealed class EntityStore<T> : IWorldModule, ITickBoundary where T : struct, IStateText<T>
{
    [StateByHand("Write: <id>.capacity, .high_water, .free_head and .slot.<i>.*")] private readonly SlotTable _slots;
    [StateByHand("Write: <id>.entity.<i>.* of every slot that is not free")] private readonly T[] _values;

    /// <param name="id">Module id (D17); the state keys start with it.</param>
    public EntityStore(string id, int capacity) : this(id, new SlotTable(capacity))
    {
    }

    private EntityStore(string id, SlotTable slots)
    {
        Id = id;
        _slots = slots;
        _values = new T[slots.Capacity];
    }

    [NotState("world.modules names it")]
    public string Id { get; }

    public int Capacity => _slots.Capacity;

    /// <summary>Entities that are alive.</summary>
    public int Count => _slots.Count;

    /// <summary>Slots [0, HighWater) are all that were ever used: the range a parallel job over <see cref="HandleAt"/> has to cover.</summary>
    public int HighWater => _slots.HighWater;

    /// <summary>Handle of the entity alive in slot <paramref name="index"/>, else none; for jobs that run over slots. Otherwise use <c>foreach</c>.</summary>
    public Handle HandleAt(int index) => _slots.HandleAt(index);

    /// <inheritdoc cref="SlotTable.Spawned"/>
    public ReadOnlySpan<Handle> Spawned => _slots.Spawned;

    /// <inheritdoc cref="SlotTable.Removed"/>
    public ReadOnlySpan<Handle> Removed => _slots.Removed;

    /// <summary>The entity in place; throws when the handle is stale or the entity is not alive yet (<see cref="IsAlive"/>, <see cref="TryGet"/>).</summary>
    public ref T this[Handle handle]
    {
        get
        {
            if (!_slots.IsAlive(handle))
                ThrowNotAlive(handle);
            return ref _values[handle.Index];
        }
    }

    [DoesNotReturn]
    private void ThrowNotAlive(Handle handle) => throw new InvalidOperationException($"{Id}: entity {handle} is not alive");

    public bool IsAlive(Handle handle) => _slots.IsAlive(handle);

    /// <summary>A copy of the entity; false when the handle is stale or the entity is not alive yet.</summary>
    public bool TryGet(Handle handle, out T value)
    {
        value = default;
        if (!_slots.IsAlive(handle))
            return false;
        value = _values[handle.Index];
        return true;
    }

    /// <summary>
    /// Asks for an entity with this value. The handle may be kept from now on; the entity is alive from the end of the tick.
    /// False when the store is full (it never grows); what then is up to the caller. Not in a parallel job.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool TrySpawn(in T value, out Handle handle)
    {
        if (!_slots.TrySpawn(out handle))
            return false;
        _values[handle.Index] = value;
        return true;
    }

    /// <inheritdoc cref="SlotTable.Remove"/>
    public bool Remove(Handle handle) => _slots.Remove(handle);

    /// <summary>
    /// One entity, alive at once, for every scene entity with a <typeparamref name="TComponent"/>, in id order; call it while
    /// the world is built. All of them have their slots before the first <paramref name="create"/> runs, so it can turn
    /// references into handles with <see cref="Find(EntityRef)"/>, whichever way they point.
    /// </summary>
    public void Populate<TComponent>(ComposedScene scene, Func<ComposedEntity, TComponent, T> create) where TComponent : struct
    {
        var made = new List<(Handle Handle, ComposedEntity Entity, TComponent Component)>();
        foreach (var (entity, component) in scene.Each<TComponent>())
        {
            if (!_slots.TryAllocate(out var handle, entity.Id))
                throw new FormatException($"{entity.Id}: {Id} is full, it holds at most {Capacity}");
            made.Add((handle, entity, component));
        }
        foreach (var (handle, entity, component) in made)
            _values[handle.Index] = create(entity, component);
    }

    /// <summary>The entity made from scene entity <paramref name="sceneId"/>, also after a state was read; none when there never was one or it is gone.</summary>
    public Handle Find(string sceneId) => _slots.Find(sceneId);

    /// <summary>The entity a component field names; none for an empty reference.</summary>
    public Handle Find(EntityRef entity) => entity.IsNone ? Handle.None : _slots.Find(entity.Id);

    /// <inheritdoc cref="SlotTable.SceneIdOf"/>
    public string? SceneIdOf(Handle handle) => _slots.SceneIdOf(handle);

    /// <summary>The living entities in slot order; asking for others to spawn or go meanwhile is fine.</summary>
    public Enumerator GetEnumerator() => new(this);

    /// <summary>An entity met by <c>foreach</c>: <see cref="Value"/> is the entity itself, not a copy.</summary>
    public readonly ref struct Entry
    {
        private readonly ref T _value;

        internal Entry(Handle handle, ref T value)
        {
            Handle = handle;
            _value = ref value;
        }

        public Handle Handle { get; }

        public ref T Value => ref _value;
    }

    public struct Enumerator
    {
        private readonly EntityStore<T> _store;
        private int _index = -1;

        internal Enumerator(EntityStore<T> store)
        {
            _store = store;
        }

        public readonly Entry Current => new(_store._slots.HandleAt(_index), ref _store._values[_index]);

        public bool MoveNext()
        {
            while (++_index < _store._slots.HighWater)
            {
                if (_store._slots.IsAliveAt(_index))
                    return true;
            }
            return false;
        }
    }

    public void Step(World world, InputFrame input)
    {
    }

    void ITickBoundary.BeginTick() => _slots.ClearChanges();

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    void ITickBoundary.EndTick(World world)
    {
        if (!_slots.Commit())
            return;
        foreach (var handle in _slots.Removed)
            _values[handle.Index] = default;
    }

    public void Write(ParamWriter writer)
    {
        _slots.WriteState(writer, Id + ".");
        for (var i = 0; i < _slots.HighWater; i++)
        {
            if (_slots.PhaseAt(i) != SlotPhase.Free)
                _values[i].WriteState(writer, EntityPrefix(Id, i));
        }
    }

    /// <summary>Reads what <see cref="Write"/> wrote (registered by <see cref="WorldModuleRegistry.RegisterEntities{T}"/>).</summary>
    internal static EntityStore<T> Read(ParamReader reader, string id)
    {
        var store = new EntityStore<T>(id, SlotTable.ReadState(reader, id + "."));
        for (var i = 0; i < store._slots.HighWater; i++)
        {
            if (store._slots.PhaseAt(i) != SlotPhase.Free)
                store._values[i] = T.ReadState(reader, EntityPrefix(id, i));
        }
        return store;
    }

    private static string EntityPrefix(string id, int index) => string.Create(CultureInfo.InvariantCulture, $"{id}.entity.{index}.");
}
