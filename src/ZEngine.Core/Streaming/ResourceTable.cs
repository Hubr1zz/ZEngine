namespace ZEngine.Core;

/// <summary>Names an entry of a <see cref="ResourceTable{TKey, TValue}"/>: its slot and how often the slot was reused (P4). The default value names nothing.</summary>
public readonly record struct ResourceHandle(int Index, int Generation)
{
    public bool IsValid => Generation > 0;
}

/// <summary>
/// Shared resources by key, reference counted. The first <see cref="Acquire"/> of a key makes an empty entry that the owner
/// fills with <see cref="TrySet"/> when loading is done; later ones share it. An entry nobody references is kept for
/// <c>linger</c> units of the owner's clock (<see cref="Collect"/>) before it is freed, so walking to and fro does not reload.
/// A handle of a freed entry is stale: <see cref="TrySet"/> answers false, everything else throws. Not thread-safe: one
/// thread owns the table.
/// </summary>
/// <param name="free">Releases a value when its entry is freed.</param>
/// <param name="linger">How long an entry without references stays, in units of the clock passed to <see cref="Release"/> and <see cref="Collect"/>.</param>
public sealed class ResourceTable<TKey, TValue>(Action<TValue> free, long linger)
    where TKey : notnull
    where TValue : class
{
    private sealed class Slot
    {
        public int Generation;
        public bool Used;
        public TKey Key = default!;
        public TValue? Value;
        public long Bytes;
        public int References;
        public long ReleasedAt;
    }

    private readonly List<Slot> _slots = [];
    private readonly Stack<int> _unused = [];
    private readonly Dictionary<TKey, int> _byKey = [];

    /// <summary>Entries that exist, referenced or lingering.</summary>
    public int Count => _byKey.Count;

    /// <summary>References held by callers, all entries together.</summary>
    public int References { get; private set; }

    /// <summary>Bytes of the values set, as reported to <see cref="TrySet"/>.</summary>
    public long Bytes { get; private set; }

    /// <summary>Takes a reference to the entry of <paramref name="key"/>; <paramref name="created"/> tells the caller to start loading it.</summary>
    public ResourceHandle Acquire(TKey key, out bool created)
    {
        created = !_byKey.TryGetValue(key, out var index);
        if (created)
        {
            if (!_unused.TryPop(out index))
            {
                index = _slots.Count;
                _slots.Add(new Slot());
            }
            var fresh = _slots[index];
            fresh.Generation++;
            fresh.Used = true;
            fresh.Key = key;
            _byKey.Add(key, index);
        }
        var slot = _slots[index];
        slot.References++;
        References++;
        return new ResourceHandle(index, slot.Generation);
    }

    /// <summary>The value, or null while it loads.</summary>
    public TValue? Get(ResourceHandle handle) => SlotOf(handle).Value;

    /// <summary>The entry of <paramref name="key"/> (no reference taken), or an invalid handle.</summary>
    public ResourceHandle Find(TKey key) => _byKey.TryGetValue(key, out var index) ? new ResourceHandle(index, _slots[index].Generation) : default;

    /// <summary>Fills an entry. False when it was freed meanwhile: the caller keeps the value and disposes it.</summary>
    public bool TrySet(ResourceHandle handle, TValue value, long bytes)
    {
        if (!IsLive(handle))
            return false;
        var slot = _slots[handle.Index];
        if (slot.Value != null)
            throw new InvalidOperationException($"resource '{slot.Key}' was already set");
        slot.Value = value;
        slot.Bytes = bytes;
        Bytes += bytes;
        return true;
    }

    public bool IsLive(ResourceHandle handle) => handle.IsValid && handle.Index < _slots.Count && _slots[handle.Index] is { Used: true } slot && slot.Generation == handle.Generation;

    /// <summary>Gives one reference back at time <paramref name="now"/>.</summary>
    public void Release(ResourceHandle handle, long now)
    {
        var slot = SlotOf(handle);
        if (slot.References == 0)
            throw new InvalidOperationException($"resource '{slot.Key}' was released more often than acquired");
        slot.References--;
        References--;
        slot.ReleasedAt = now;
    }

    /// <summary>Frees the entries that have had no reference for the linger time; returns how many.</summary>
    public int Collect(long now)
    {
        if (_byKey.Count == 0)
            return 0;
        var freed = 0;
        for (var index = 0; index < _slots.Count; index++)
        {
            var slot = _slots[index];
            if (!slot.Used || slot.References > 0 || now - slot.ReleasedAt < linger)
                continue;
            Free(index);
            freed++;
        }
        return freed;
    }

    /// <summary>Frees every entry, referenced or not (shutdown).</summary>
    public void Clear()
    {
        for (var index = 0; index < _slots.Count; index++)
        {
            if (!_slots[index].Used)
                continue;
            References -= _slots[index].References;
            Free(index);
        }
    }

    private void Free(int index)
    {
        var slot = _slots[index];
        _byKey.Remove(slot.Key);
        Bytes -= slot.Bytes;
        if (slot.Value != null)
            free(slot.Value);
        slot.Used = false;
        slot.Key = default!;
        slot.Value = null;
        slot.Bytes = 0;
        slot.References = 0;
        _unused.Push(index);
    }

    private Slot SlotOf(ResourceHandle handle) => IsLive(handle) ? _slots[handle.Index] : throw new InvalidOperationException($"stale resource handle {handle.Index}:{handle.Generation}");
}
