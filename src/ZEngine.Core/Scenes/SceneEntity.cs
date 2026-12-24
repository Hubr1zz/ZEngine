namespace ZEngine.Core.Scenes;

/// <summary>
/// One entity of a <see cref="SceneFile"/> as written there. An ordinary entity lists every field of its components; a
/// prefab instance (<see cref="Prefab"/>) lists only what differs from the prefab, plus whole components it adds.
/// Change it through <see cref="SceneFile"/>.
/// </summary>
public sealed class SceneEntity
{
    private readonly SortedDictionary<FieldPath, SceneValue> _values = [];
    private readonly SortedDictionary<string, SceneValue> _removed = new(StringComparer.Ordinal);

    internal SceneEntity(string id)
    {
        Id = id;
    }

    /// <summary><c>entity.&lt;name&gt;</c>, unique in the world.</summary>
    public string Id { get; }

    /// <summary>Comment lines above the entity.</summary>
    public string Comment { get; internal set; } = "";

    /// <summary>Value of the <c>parent</c> line, or null.</summary>
    public SceneValue? Parent { get; internal set; }

    /// <summary>Value of the <c>prefab</c> line, or null for an ordinary entity.</summary>
    public SceneValue? Prefab { get; internal set; }

    /// <summary>Field values in scene order. Paths with a child are overrides inside the prefab.</summary>
    public IReadOnlyDictionary<FieldPath, SceneValue> Values => _values;

    internal SortedDictionary<FieldPath, SceneValue> MutableValues => _values;

    /// <summary>Parts of the prefab this instance does not have, by their path inside it (<c>bulb</c>, <c>lamp.bulb</c>); what is below them is gone too.</summary>
    public IReadOnlyDictionary<string, SceneValue> Removed => _removed;

    internal SortedDictionary<string, SceneValue> MutableRemoved => _removed;

    /// <summary>True when the entity (or its prefab child) writes at least one field of the component.</summary>
    public bool Has(string component, string child = "") => _values.Keys.Any(path => path.Component == component && path.Child == child);

    /// <summary>Line of its first value, for messages.</summary>
    public int Line
    {
        get
        {
            var lines = _values.Values.Concat(_removed.Values).Append(Parent).Append(Prefab).Where(value => value is { Line: > 0 }).Select(value => value!.Line);
            return lines.DefaultIfEmpty(0).Min();
        }
    }

    /// <summary>True when both write the same text (the lines they were read from do not count).</summary>
    internal bool SameAs(SceneEntity other)
    {
        if (Id != other.Id || Comment != other.Comment || !Same(Parent, other.Parent) || !Same(Prefab, other.Prefab) || _values.Count != other._values.Count || _removed.Count != other._removed.Count)
            return false;
        foreach (var ((path, value), (otherPath, otherValue)) in _values.Zip(other._values))
        {
            if (path != otherPath || !Same(value, otherValue))
                return false;
        }
        foreach (var ((child, value), (otherChild, otherValue)) in _removed.Zip(other._removed))
        {
            if (child != otherChild || !Same(value, otherValue))
                return false;
        }
        return true;
    }

    private static bool Same(SceneValue? left, SceneValue? right) => ReferenceEquals(left, right) || (left != null && right != null && left with { Line = 0 } == right with { Line = 0 });

    internal SceneEntity CloneAs(string id)
    {
        var clone = new SceneEntity(id) { Comment = Comment, Parent = Parent, Prefab = Prefab };
        foreach (var (path, value) in _values)
            clone._values.Add(path, value);
        foreach (var (child, value) in _removed)
            clone._removed.Add(child, value);
        return clone;
    }
}
