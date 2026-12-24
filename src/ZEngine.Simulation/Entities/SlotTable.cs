using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>Where the entity of a slot is in its life.</summary>
public enum SlotPhase
{
    Free,
    /// <summary>Asked for in this tick: it has its slot and its handle, and is alive from the end of the tick on.</summary>
    Spawning,
    Alive,
    /// <summary>Asked to go in this tick: still alive, gone at the end of the tick.</summary>
    Removing,
}

/// <summary>
/// Who is in which slot of a container with a fixed capacity (docs/性能与资源设计.md, section 4); the data is elsewhere, in
/// plain arrays of length <see cref="Capacity"/> indexed by <see cref="Handle.Index"/>. Entities come and go only at the end
/// of a tick: <see cref="TrySpawn"/> and <see cref="Remove"/> are requests that <see cref="Commit"/> carries out in slot
/// order. A request is nothing but the <see cref="SlotPhase"/> of its slot, so there is no queue that could run full or be
/// left out of the state. Freed slots are reused last-freed-first; a full table refuses instead of growing.
/// <para>
/// Iterate with <c>for (var i = 0; i &lt; table.HighWater; i++) if (table.IsAliveAt(i)) …</c>: ascending slot order, which
/// depends only on the history of requests. The free list and the generations are state on purpose: without them a restored
/// world would give out other slots and replays would diverge.
/// </para>
/// </summary>
[State]
public sealed partial class SlotTable
{
    public const int MaxCapacity = 65536;

    private const int End = -1;

    [State]
    private partial struct Slot
    {
        [StateField("phase")] public SlotPhase Phase;

        /// <summary>Odd while an entity has the slot, even while it is free.</summary>
        [StateField("generation")] public uint Generation;

        /// <summary>Next slot of the free list, or <see cref="End"/> (also for every slot that is not free).</summary>
        [StateField("next_free")] public int NextFree;

        /// <summary>Id of the scene entity it was made from, or <see cref="EntityRef.None"/>.</summary>
        [StateField("scene")] public string Scene;
    }

    [StateField("capacity")] private int _capacity;
    [StateField("free_head")] private int _freeHead = End;
    // One per slot that was ever used; room for all of them is there from the start.
    [StateField("slot", CountKey = "high_water", MaxCount = MaxCapacity)] private List<Slot> _slots = [];
    [NotState("counted again by OnStateRead")] private int _count;
    [NotState("counted again by OnStateRead")] private int _pending;
    [NotState("the scene ids of the slots, collected again by OnStateRead")] private readonly Dictionary<string, Handle> _byScene = new(StringComparer.Ordinal);
    [NotState("empty while a tick runs, so the simulation cannot depend on it")] private readonly List<Handle> _spawned = [];
    [NotState("empty while a tick runs, so the simulation cannot depend on it")] private readonly List<Handle> _removed = [];

    private SlotTable()
    {
    }

    public SlotTable(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, MaxCapacity);
        _capacity = capacity;
        Reserve();
    }

    public int Capacity => _capacity;

    /// <summary>Entities that are alive.</summary>
    public int Count => _count;

    /// <summary>Slots [0, HighWater) have been given out at least once; iteration stops here.</summary>
    public int HighWater => _slots.Count;

    /// <summary>What the last tick added, in slot order, for the presentation. Empty again when the next tick starts, and in a world just read from state.</summary>
    public ReadOnlySpan<Handle> Spawned => CollectionsMarshal.AsSpan(_spawned);

    /// <summary>What the last tick removed, in slot order; the handles are stale. As <see cref="Spawned"/>.</summary>
    public ReadOnlySpan<Handle> Removed => CollectionsMarshal.AsSpan(_removed);

    /// <summary>An entity that is alive at once, for building a world; <paramref name="sceneId"/> is the scene entity it stands for. False when the table is full.</summary>
    public bool TryAllocate(out Handle handle, string? sceneId = null)
    {
        if (sceneId != null && _byScene.ContainsKey(sceneId))
            throw new ArgumentException($"{sceneId} is already in the table", nameof(sceneId));
        if (!TryTake(SlotPhase.Alive, out handle))
            return false;
        _count++;
        if (sceneId == null)
            return true;
        At(handle.Index).Scene = sceneId;
        _byScene.Add(sceneId, handle);
        return true;
    }

    /// <summary>
    /// Asks for an entity. Its handle is valid to keep from now on, but it is alive only from the end of the tick. False
    /// with <see cref="Handle.None"/> when every slot is taken; slots of entities removed in this tick are free in the next.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool TrySpawn(out Handle handle)
    {
        if (!TryTake(SlotPhase.Spawning, out handle))
            return false;
        _pending++;
        return true;
    }

    /// <summary>
    /// Asks for an entity to go at the end of the tick; until then it is alive. One that is still spawning is given up at
    /// once. False when there is nothing to do: the handle is stale, or somebody asked already.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool Remove(Handle handle)
    {
        ThrowInJob();
        if (!Holds(handle))
            return false;
        ref var slot = ref At(handle.Index);
        if (slot.Phase == SlotPhase.Removing)
            return false;
        if (slot.Phase == SlotPhase.Spawning)
        {
            Free(handle.Index);
            _pending--;
            return true;
        }
        slot.Phase = SlotPhase.Removing;
        _pending++;
        return true;
    }

    /// <summary>The container calls it when a tick starts (<see cref="ITickBoundary.BeginTick"/>).</summary>
    public void ClearChanges()
    {
        _spawned.Clear();
        _removed.Clear();
    }

    /// <summary>The container calls it when a tick ends: carries out the requests in slot order. False when there were none.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool Commit()
    {
        ClearChanges();
        if (_pending == 0)
            return false;
        _pending = 0;
        for (var i = 0; i < _slots.Count; i++)
        {
            ref var slot = ref At(i);
            var handle = new Handle(i, slot.Generation);
            if (slot.Phase == SlotPhase.Spawning)
            {
                slot.Phase = SlotPhase.Alive;
                _count++;
                _spawned.Add(handle);
            }
            else if (slot.Phase == SlotPhase.Removing)
            {
                Free(i);
                _count--;
                _removed.Add(handle);
            }
        }
        return true;
    }

    /// <summary>The entity is there now: not stale, and not one that is still spawning.</summary>
    public bool IsAlive(Handle handle) => Holds(handle) && At(handle.Index).Phase != SlotPhase.Spawning;

    /// <summary>Slot <paramref name="index"/> holds an entity that is alive.</summary>
    public bool IsAliveAt(int index) => PhaseAt(index) is SlotPhase.Alive or SlotPhase.Removing;

    public SlotPhase PhaseAt(int index) => (uint)index < (uint)_slots.Count ? At(index).Phase : SlotPhase.Free;

    /// <summary>Handle of the entity alive in slot <paramref name="index"/>, else <see cref="Handle.None"/>.</summary>
    public Handle HandleAt(int index)
    {
        if (!IsAliveAt(index))
            return Handle.None;
        return new Handle(index, At(index).Generation);
    }

    /// <summary>The entity made from scene entity <paramref name="sceneId"/>; none when there never was one or it is gone.</summary>
    public Handle Find(string sceneId) => _byScene.GetValueOrDefault(sceneId);

    /// <summary>Id of the scene entity it was made from, or null (spawned while the world ran, or stale).</summary>
    public string? SceneIdOf(Handle handle)
    {
        if (!Holds(handle) || At(handle.Index).Scene == EntityRef.None)
            return null;
        return At(handle.Index).Scene;
    }

    private ref Slot At(int index) => ref CollectionsMarshal.AsSpan(_slots)[index];

    private bool Holds(Handle handle) => (uint)handle.Index < (uint)_slots.Count && (handle.Generation & 1) != 0 && At(handle.Index).Generation == handle.Generation;

    private bool TryTake(SlotPhase phase, out Handle handle)
    {
        ThrowInJob();
        handle = Handle.None;
        var index = _freeHead;
        if (index >= 0)
        {
            _freeHead = At(index).NextFree;
        }
        else
        {
            if (_slots.Count == _capacity)
                return false;
            index = _slots.Count;
            _slots.Add(default);
        }
        ref var slot = ref At(index);
        slot = new Slot { Phase = phase, Generation = slot.Generation + 1, NextFree = End, Scene = EntityRef.None };
        handle = new Handle(index, slot.Generation);
        return true;
    }

    private void Free(int index)
    {
        ref var slot = ref At(index);
        if (slot.Scene != EntityRef.None)
            _byScene.Remove(slot.Scene);
        slot = new Slot { Phase = SlotPhase.Free, Generation = slot.Generation + 1, NextFree = _freeHead, Scene = EntityRef.None };
        _freeHead = index;
    }

    // Which slot a request gets depends on the order of the requests, and shards have none.
    private static void ThrowInJob()
    {
        if (WorkerPool.IsInJob)
            ThrowIsInJob();
    }

    [DoesNotReturn]
    private static void ThrowIsInJob() => throw new InvalidOperationException("entities are spawned and removed on the simulation thread, never inside a parallel job (such as ICreatureDriver.Act): ask for it in Think or in a module's Step");

    private void Reserve()
    {
        _slots.EnsureCapacity(_capacity);
        _spawned.EnsureCapacity(_capacity);
        _removed.EnsureCapacity(_capacity);
    }

    partial void OnStateRead(ParamReader reader, string prefix)
    {
        FormatException Invalid(string what) => new($"state: {reader.Prefix}{prefix}{what}");

        if (_capacity is < 1 or > MaxCapacity)
            throw Invalid($"capacity {_capacity} must be 1..{MaxCapacity}");
        if (_slots.Count > _capacity)
            throw Invalid($"high_water {_slots.Count} must not exceed capacity {_capacity}");
        var free = 0;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if ((slot.Generation & 1) == 0 != (slot.Phase == SlotPhase.Free) || slot.Generation == 0)
                throw Invalid($"slot.{i}.generation {slot.Generation} must be odd, or even and above 0 when the slot is free");
            if (slot.Phase == SlotPhase.Free)
                free++;
            else if (slot.NextFree != End)
                throw Invalid($"slot.{i}.next_free must be {End}: the slot is not free");
            if (slot.Phase is SlotPhase.Spawning or SlotPhase.Removing)
                _pending++;
            if (slot.Phase is SlotPhase.Alive or SlotPhase.Removing)
                _count++;
            if (slot.Scene == EntityRef.None)
                continue;
            if (!IsAliveAt(i) || !SceneNames.IsEntityId(slot.Scene) || !_byScene.TryAdd(slot.Scene, new Handle(i, slot.Generation)))
                throw Invalid($"slot.{i}.scene must be none or the id of a scene entity no other slot has, and none while nothing is alive there");
        }
        // The free list visits exactly the free slots, each once.
        var visited = new bool[_slots.Count];
        var listed = 0;
        for (var index = _freeHead; index != End; index = _slots[index].NextFree)
        {
            if (index < 0 || index >= _slots.Count || visited[index] || _slots[index].Phase != SlotPhase.Free)
                throw Invalid($"free_head: the free list reaches slot {index}, which is not free, does not exist or was already visited");
            visited[index] = true;
            listed++;
        }
        if (listed != free)
            throw Invalid($"free_head: the free list has {listed} slot(s), but {free} are free");
        Reserve();
    }
}
