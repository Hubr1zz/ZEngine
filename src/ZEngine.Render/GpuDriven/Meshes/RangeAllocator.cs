namespace ZEngine.Render;

/// <summary>
/// First-fit allocator of ranges [start, start + count) in a space of <see cref="Capacity"/> units (mesh slots,
/// vertices, indices). Free ranges are kept sorted by start and merged with their neighbours when freed, so freeing
/// everything returns one range covering the whole space. Pure C#; nothing here touches the GPU.
/// </summary>
public sealed class RangeAllocator
{
    private readonly List<(uint Start, uint Count)> _free = [];

    public RangeAllocator(uint capacity)
    {
        Capacity = capacity;
        if (capacity > 0)
            _free.Add((0, capacity));
    }

    public uint Capacity { get; private set; }

    /// <summary>Units handed out and not freed.</summary>
    public uint Used { get; private set; }

    /// <summary>Free ranges by start (tests, statistics).</summary>
    public IReadOnlyList<(uint Start, uint Count)> FreeRanges => _free;

    /// <summary>Reserves <paramref name="count"/> units at the lowest start that fits; false when no free range is large enough. A count of 0 reserves nothing.</summary>
    public bool TryAllocate(uint count, out uint start)
    {
        start = 0;
        if (count == 0)
            return true;
        for (var i = 0; i < _free.Count; i++)
        {
            var range = _free[i];
            if (range.Count < count)
                continue;
            start = range.Start;
            if (range.Count == count)
                _free.RemoveAt(i);
            else
                _free[i] = (range.Start + count, range.Count - count);
            Used += count;
            return true;
        }
        return false;
    }

    /// <summary>Returns a range from <see cref="TryAllocate"/>; throws when it overlaps a free range or lies outside the space.</summary>
    public void Free(uint start, uint count)
    {
        if (count == 0)
            return;
        if ((ulong)start + count > Capacity)
            throw new ArgumentOutOfRangeException(nameof(start), $"range {start}+{count} lies outside {Capacity}");
        var index = 0;
        while (index < _free.Count && _free[index].Start < start)
            index++;
        if (index > 0 && _free[index - 1].Start + _free[index - 1].Count > start)
            throw new InvalidOperationException($"range {start}+{count} is already free");
        if (index < _free.Count && start + count > _free[index].Start)
            throw new InvalidOperationException($"range {start}+{count} is already free");
        Used -= count;
        var mergesPrevious = index > 0 && _free[index - 1].Start + _free[index - 1].Count == start;
        var mergesNext = index < _free.Count && start + count == _free[index].Start;
        if (mergesPrevious && mergesNext)
        {
            _free[index - 1] = (_free[index - 1].Start, _free[index - 1].Count + count + _free[index].Count);
            _free.RemoveAt(index);
            return;
        }
        if (mergesPrevious)
        {
            _free[index - 1] = (_free[index - 1].Start, _free[index - 1].Count + count);
            return;
        }
        if (mergesNext)
        {
            _free[index] = (start, count + _free[index].Count);
            return;
        }
        _free.Insert(index, (start, count));
    }

    /// <summary>Enlarges the space to <paramref name="capacity"/> units; the new tail is free (merged with a free range ending at the old end).</summary>
    public void Grow(uint capacity)
    {
        if (capacity <= Capacity)
            return;
        var added = capacity - Capacity;
        var old = Capacity;
        Capacity = capacity;
        if (_free.Count > 0 && _free[^1].Start + _free[^1].Count == old)
        {
            _free[^1] = (_free[^1].Start, _free[^1].Count + added);
            return;
        }
        _free.Add((old, added));
    }
}
