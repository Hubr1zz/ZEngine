namespace ZEngine.Core.Scenes;

/// <summary>A value line of scene text. <see cref="Comment"/> is the rest of the line from '#', <see cref="Lead"/> the comment lines above it.</summary>
public sealed record SceneValue(string Text, bool Tuned = false, string Comment = "", string Lead = "")
{
    /// <summary>1-based line it was read from; 0 when it was not read from a file.</summary>
    public int Line { get; init; }
}

/// <summary>
/// Which field of which entity, seen from one entity of a file: <see cref="Child"/> is "" for the entity itself and the
/// path inside its prefab (<c>bulb</c>, <c>lamp.bulb</c>) for an entity that comes out of the prefab.
/// Order: own fields before children, transform before other components, then ordinal.
/// </summary>
public readonly record struct FieldPath(string Child, string Component, string Field) : IComparable<FieldPath>
{
    /// <summary>The key after <c>entity.&lt;name&gt;.</c>.</summary>
    public string Key => Child.Length == 0 ? $"{Component}.{Field}" : $"{SceneNames.OverrideKey}.{Child}.{Component}.{Field}";

    public int CompareTo(FieldPath other)
    {
        var order = string.CompareOrdinal(Child, other.Child);
        if (order != 0)
            return order;
        order = CompareComponents(Component, other.Component);
        return order != 0 ? order : string.CompareOrdinal(Field, other.Field);
    }

    /// <summary>Component order in scene text: transform first, the rest ordinal.</summary>
    public static int CompareComponents(string left, string right)
    {
        if (left == right)
            return 0;
        if (left == SceneNames.TransformId)
            return -1;
        return right == SceneNames.TransformId ? 1 : string.CompareOrdinal(left, right);
    }

    public override string ToString() => Key;
}

/// <summary>A problem in scene text and where it is.</summary>
public readonly record struct SceneError(string Path, int Line, string Message)
{
    public override string ToString() => Line > 0 ? $"{Path}:{Line}: {Message}" : $"{Path}: {Message}";
}

/// <summary>Scene or prefab text that cannot be used; the message lists every problem, one per line.</summary>
public sealed class SceneFormatException(IReadOnlyList<SceneError> errors) : FormatException(string.Join('\n', errors))
{
    public SceneFormatException(string path, int line, string message) : this([new SceneError(path, line, message)])
    {
    }

    public IReadOnlyList<SceneError> Errors { get; } = errors;
}
