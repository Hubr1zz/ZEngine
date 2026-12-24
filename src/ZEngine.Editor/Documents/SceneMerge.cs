using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>
/// A value of <paramref name="File"/> (a path) that both sides changed differently: <paramref name="Key"/> is a field, a
/// whole component, or "" for the whole entity. Null text: not there on that side. With <paramref name="Entity"/> "" the
/// two versions of the file do not fit together at all.
/// </summary>
public readonly record struct MergeConflict(string File, string Entity, string Key, string? Mine, string? Theirs)
{
    public bool IsWholeFile => Entity.Length == 0;
}

/// <summary>
/// Three-way merge of a file somebody (an agent, git, a text editor) changed on disk while it has unsaved edits here:
/// field by field against the last version both had, so edits of different fields never collide. On a conflict the open
/// file keeps its own value and the conflict is listed.
/// </summary>
internal static class SceneMerge
{
    /// <summary>Entities to put into the open file: id and merged entity, null to remove it.</summary>
    public static List<(string Id, SceneEntity? Entity)> Merge(SceneFile mine, SceneFile based, SceneFile theirs, List<MergeConflict> conflicts)
    {
        var result = new List<(string, SceneEntity?)>();
        var ids = mine.Entities.Concat(based.Entities).Concat(theirs.Entities).Select(entity => entity.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var (m, b, t) = (mine.Find(id), based.Find(id), theirs.Find(id));
            if (Same(t, b) || Same(m, t))
                continue;
            if (Same(m, b))
                result.Add((id, t?.CloneAs(id)));
            else if (m == null || t == null)
                conflicts.Add(new MergeConflict(mine.Path, id, "", m == null ? null : "", t == null ? null : ""));
            else
                result.Add((id, MergeEntity(mine.Path, m, b, t, conflicts)));
        }
        return result;
    }

    /// <summary>The open entity with the other side's value of one conflict.</summary>
    public static SceneEntity? Take(SceneEntity? mine, SceneEntity? theirs, MergeConflict conflict)
    {
        if (conflict.Key.Length == 0 || mine == null || theirs == null)
            return theirs?.CloneAs(conflict.Entity);
        var merged = mine.CloneAs(mine.Id);
        if (conflict.Key == SceneNames.ParentKey)
            merged.Parent = theirs.Parent;
        else if (conflict.Key == SceneNames.PrefabKey)
            merged.Prefab = theirs.Prefab;
        foreach (var path in mine.Values.Keys.Concat(theirs.Values.Keys).Where(path => path.Key == conflict.Key || ComponentKey(path) == conflict.Key).Distinct().ToArray())
        {
            if (theirs.Values.TryGetValue(path, out var value))
                merged.MutableValues[path] = value;
            else
                merged.MutableValues.Remove(path);
        }
        foreach (var child in mine.Removed.Keys.Concat(theirs.Removed.Keys).Where(child => $"{SceneNames.RemovedKey}.{child}" == conflict.Key).Distinct().ToArray())
        {
            if (theirs.Removed.TryGetValue(child, out var value))
                merged.MutableRemoved[child] = value;
            else
                merged.MutableRemoved.Remove(child);
        }
        return merged;
    }

    /// <summary>The key of a whole component: that of its fields without the field.</summary>
    internal static string ComponentKey(FieldPath path) => path.Key[..^(path.Field.Length + 1)];

    private static SceneEntity MergeEntity(string file, SceneEntity mine, SceneEntity? based, SceneEntity theirs, List<MergeConflict> conflicts)
    {
        var merged = mine.CloneAs(mine.Id);
        merged.Comment = mine.Comment == based?.Comment ? theirs.Comment : mine.Comment;
        merged.Parent = Pick(SceneNames.ParentKey, mine.Parent, based?.Parent, theirs.Parent);
        merged.Prefab = Pick(SceneNames.PrefabKey, mine.Prefab, based?.Prefab, theirs.Prefab);
        // One side removed a component the other changed: half a component is no component.
        var kept = new HashSet<string>(StringComparer.Ordinal);
        if (based is { Prefab: null } && mine.Prefab == null && theirs.Prefab == null)
        {
            foreach (var component in based.Values.Keys.Select(path => path.Component).Distinct(StringComparer.Ordinal))
            {
                if (mine.Has(component) == theirs.Has(component) || !Changed(based, mine.Has(component) ? mine : theirs, component))
                    continue;
                kept.Add(component);
                conflicts.Add(new MergeConflict(file, mine.Id, component, mine.Has(component) ? "" : null, theirs.Has(component) ? "" : null));
            }
        }
        foreach (var path in mine.Values.Keys.Concat(theirs.Values.Keys).Distinct().Where(path => !kept.Contains(path.Component)).ToArray())
        {
            if (Pick(path.Key, mine.Values.GetValueOrDefault(path), based?.Values.GetValueOrDefault(path), theirs.Values.GetValueOrDefault(path)) is { } value)
                merged.MutableValues[path] = value;
            else
                merged.MutableValues.Remove(path);
        }
        foreach (var child in mine.Removed.Keys.Concat(theirs.Removed.Keys).Distinct(StringComparer.Ordinal).ToArray())
        {
            if (Pick($"{SceneNames.RemovedKey}.{child}", mine.Removed.GetValueOrDefault(child), based?.Removed.GetValueOrDefault(child), theirs.Removed.GetValueOrDefault(child)) is { } value)
                merged.MutableRemoved[child] = value;
            else
                merged.MutableRemoved.Remove(child);
        }
        return merged;

        SceneValue? Pick(string key, SceneValue? m, SceneValue? b, SceneValue? t)
        {
            if (Same(m, b) || Same(m, t))
                return t;
            if (!Same(t, b))
                conflicts.Add(new MergeConflict(file, mine.Id, key, m?.Text, t?.Text));
            return m;
        }
    }

    private static bool Changed(SceneEntity based, SceneEntity other, string component) => based.Values.Keys.Concat(other.Values.Keys).Any(path => path.Component == component && !Same(based.Values.GetValueOrDefault(path), other.Values.GetValueOrDefault(path)));

    private static bool Same(SceneEntity? left, SceneEntity? right) => ReferenceEquals(left, right) || (left != null && right != null && left.SameAs(right));

    private static bool Same(SceneValue? left, SceneValue? right) => ReferenceEquals(left, right) || (left != null && right != null && left with { Line = 0 } == right with { Line = 0 });
}
