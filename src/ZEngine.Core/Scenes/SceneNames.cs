namespace ZEngine.Core.Scenes;

/// <summary>Spelling rules of the names in scene text.</summary>
public static class SceneNames
{
    public const string EntityPrefix = "entity.";
    public const string PrefabPrefix = "prefab.";
    public const string ParentKey = "parent";
    public const string PrefabKey = "prefab";
    public const string OverrideKey = "override";
    public const string RemovedKey = "removed";
    public const string TransformId = "transform";

    /// <summary>One segment: <c>[a-z][a-z0-9_]*</c>.</summary>
    public static bool IsSegment(ReadOnlySpan<char> text)
    {
        if (text.Length == 0 || text[0] is < 'a' or > 'z')
            return false;
        foreach (var c in text)
        {
            if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
                return false;
        }
        return true;
    }

    /// <summary><c>entity.x</c>, or <c>entity.x.bulb</c> for an entity that comes out of a prefab instance.</summary>
    public static bool IsEntityId(string text) => text.StartsWith(EntityPrefix, StringComparison.Ordinal) && IsPath(text.AsSpan(EntityPrefix.Length));

    /// <summary>An id that a file itself can define: <c>entity.</c> and exactly one segment.</summary>
    public static bool IsFileEntityId(string text) => text.StartsWith(EntityPrefix, StringComparison.Ordinal) && IsSegment(text.AsSpan(EntityPrefix.Length));

    public static bool IsPrefabId(string text) => text.StartsWith(PrefabPrefix, StringComparison.Ordinal) && IsSegment(text.AsSpan(PrefabPrefix.Length));

    /// <summary>One or more segments joined by '.'.</summary>
    public static bool IsPath(ReadOnlySpan<char> text)
    {
        foreach (var range in text.Split('.'))
        {
            if (!IsSegment(text[range]))
                return false;
        }
        return true;
    }

    /// <summary>The part of an entity id after <c>entity.</c>.</summary>
    public static string NameOf(string entityId) => entityId[EntityPrefix.Length..];

    /// <summary>The id of an entity from its <see cref="NameOf"/>.</summary>
    public static string IdOf(string name) => EntityPrefix + name;

    /// <summary>The entity of the file that <paramref name="entityId"/> is, or comes out of: <c>entity.x.bulb</c> gives <c>entity.x</c>.</summary>
    public static string FileEntityOf(string entityId)
    {
        var dot = entityId.IndexOf('.', EntityPrefix.Length);
        return dot < 0 ? entityId : entityId[..dot];
    }
}
