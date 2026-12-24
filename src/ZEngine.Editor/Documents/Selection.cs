namespace ZEngine.Editor;

/// <summary>The selected entities of the open scene or prefab, by composed id, in the order they were picked.</summary>
public sealed class Selection
{
    private static int _versions;

    private readonly List<string> _ids = [];

    public IReadOnlyList<string> Ids => _ids;

    public int Count => _ids.Count;

    /// <summary>The last picked one: the gizmo stands there and the inspector shows it. Null when nothing is selected.</summary>
    public string? Active => _ids.Count > 0 ? _ids[^1] : null;

    /// <summary>Changes whenever the selection does; another document's never has the same.</summary>
    public int Version { get; private set; } = NextVersion();

    private static int NextVersion() => Interlocked.Increment(ref _versions);

    public bool Contains(string id) => _ids.Contains(id);

    public void Set(params ReadOnlySpan<string> ids)
    {
        if (ids.SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ids)))
            return;
        _ids.Clear();
        foreach (var id in ids)
        {
            if (!_ids.Contains(id))
                _ids.Add(id);
        }
        Version = NextVersion();
    }

    /// <summary>Adds it, or makes it the active one when it is already selected.</summary>
    public void Add(string id)
    {
        _ids.Remove(id);
        _ids.Add(id);
        Version = NextVersion();
    }

    public void Remove(string id)
    {
        if (_ids.Remove(id))
            Version = NextVersion();
    }

    public void Clear() => Set();

    /// <summary>Drops what no longer exists.</summary>
    internal void Keep(Predicate<string> exists)
    {
        if (_ids.RemoveAll(id => !exists(id)) > 0)
            Version = NextVersion();
    }
}
