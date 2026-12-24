namespace ZEngine.Core.Scenes;

/// <summary>A field value after prefabs and overrides are merged, and the line that decided it.</summary>
public readonly record struct ExpandedValue(string Text, bool Tuned, string Path, int Line);

/// <summary>
/// An entity with its prefab merged in, still as text. Values of a component are complete: every field is there.
/// <see cref="Source"/> is the entity of the file it was expanded for, <see cref="Child"/> its path inside that entity's
/// prefab ("" when it is the entity itself).
/// </summary>
public sealed class ExpandedEntity
{
    internal ExpandedEntity(string id, string? parent, SceneFile file, SceneEntity source, string child)
    {
        Id = id;
        Parent = parent;
        File = file;
        Source = source;
        Child = child;
    }

    public string Id { get; }

    public string? Parent { get; }

    public SceneFile File { get; }

    public SceneEntity Source { get; }

    public string Child { get; }

    /// <summary>Values by component and field (the paths' child is "").</summary>
    public IReadOnlyDictionary<FieldPath, ExpandedValue> Values => MutableValues;

    internal SortedDictionary<FieldPath, ExpandedValue> MutableValues { get; } = [];

    public bool Has(string component) => MutableValues.Keys.Any(path => path.Component == component);
}

/// <summary>Merges prefabs into the entities of one file. References in a prefab are rewritten to the instance's entities.</summary>
internal sealed class SceneExpander(SceneFile file, PrefabLibrary prefabs, IReadOnlyList<string> openPrefabs)
{
    private readonly List<SceneError> _errors = [];

    /// <summary>Entities by id; throws <see cref="SceneFormatException"/> with every problem of this file.</summary>
    public SortedDictionary<string, ExpandedEntity> Expand()
    {
        var result = new SortedDictionary<string, ExpandedEntity>(StringComparer.Ordinal);
        foreach (var entity in file.Entities)
        {
            foreach (var expanded in entity.Prefab == null ? [ExpandOrdinary(entity)] : ExpandInstance(entity, entity.Prefab))
            {
                if (!result.TryAdd(expanded.Id, expanded))
                    _errors.Add(new SceneError(file.Path, entity.Line, $"'{expanded.Id}' exists twice"));
            }
        }
        foreach (var entity in file.Entities)
        {
            if (entity.Parent is { } parent && !result.ContainsKey(parent.Text) && _errors.Count == 0)
                _errors.Add(file.Error(parent, $"parent '{parent.Text}' does not exist"));
        }
        if (_errors.Count > 0)
            throw new SceneFormatException(_errors);
        return result;
    }

    private ExpandedEntity ExpandOrdinary(SceneEntity entity)
    {
        var expanded = new ExpandedEntity(entity.Id, entity.Parent?.Text, file, entity, "");
        foreach (var (path, value) in entity.Values)
            expanded.MutableValues.Add(path, Merge(value));
        return expanded;
    }

    private IReadOnlyCollection<ExpandedEntity> ExpandInstance(SceneEntity entity, SceneValue prefabLine)
    {
        ExpandedPrefab prefab;
        try
        {
            prefab = prefabs.Expand(prefabLine.Text, openPrefabs);
        }
        catch (KeyNotFoundException e)
        {
            _errors.Add(file.Error(prefabLine, e.Message));
            return [];
        }
        var byChild = new SortedDictionary<string, ExpandedEntity>(StringComparer.Ordinal);
        foreach (var part in prefab.Entities)
        {
            var child = prefab.ChildPathOf(part.Id);
            var parent = child.Length == 0 ? entity.Parent?.Text : InstanceId(entity.Id, prefab.ChildPathOf(part.Parent!));
            var copy = new ExpandedEntity(InstanceId(entity.Id, child), parent, file, entity, child);
            if (!byChild.TryAdd(child, copy))
            {
                _errors.Add(file.Error(prefabLine, $"{prefab.Id} has two entities that become '{copy.Id}'"));
                continue;
            }
            foreach (var (path, value) in part.Values)
                copy.MutableValues.Add(path, IsReference(path, value.Text) ? value with { Text = InstanceId(entity.Id, prefab.ChildPathOf(value.Text)) } : value);
        }
        RemoveParts(entity, prefab, byChild);
        ApplyOverrides(entity, prefab, byChild);
        return byChild.Values;
    }

    /// <summary>Takes out the parts the instance removes and what hangs below them; references of other parts to them become none.</summary>
    private void RemoveParts(SceneEntity entity, ExpandedPrefab prefab, SortedDictionary<string, ExpandedEntity> byChild)
    {
        if (entity.Removed.Count == 0)
            return;
        var gone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (child, value) in entity.Removed)
        {
            if (byChild.ContainsKey(child))
                gone.Add(InstanceId(entity.Id, child));
            else
                _errors.Add(file.Error(value, $"{entity.Id}.{SceneNames.RemovedKey}.{child}: {prefab.Id} has no entity '{child}'{Choices(byChild.Keys)}"));
        }
        for (var found = true; found;)
        {
            found = false;
            foreach (var part in byChild.Values)
                found |= part.Child.Length > 0 && part.Parent != null && gone.Contains(part.Parent) && gone.Add(part.Id);
        }
        foreach (var part in byChild.Values.Where(part => gone.Contains(part.Id)).ToArray())
            byChild.Remove(part.Child);
        foreach (var part in byChild.Values)
        {
            foreach (var (path, value) in part.Values.Where(pair => IsReference(pair.Key, pair.Value.Text) && gone.Contains(pair.Value.Text)).ToArray())
                part.MutableValues[path] = value with { Text = EntityRef.None };
        }
    }

    private void ApplyOverrides(SceneEntity entity, ExpandedPrefab prefab, SortedDictionary<string, ExpandedEntity> byChild)
    {
        var added = new HashSet<(ExpandedEntity Entity, string Component, SceneValue First)>();
        foreach (var group in entity.Values.GroupBy(pair => (pair.Key.Child, pair.Key.Component)))
        {
            var first = group.First().Value;
            if (!byChild.TryGetValue(group.Key.Child, out var target))
            {
                _errors.Add(file.Error(first, $"{entity.Id}.{group.First().Key.Key}: {prefab.Id} has no entity '{group.Key.Child}'{Choices(byChild.Keys)}"));
                continue;
            }
            if (!target.Has(group.Key.Component))
                added.Add((target, group.Key.Component, first));
            foreach (var (path, value) in group)
                target.MutableValues[path with { Child = "" }] = Merge(value);
        }
        // A component the prefab does not have: the instance adds it, fields it does not list are at their default.
        foreach (var (target, component, first) in added)
        {
            foreach (var field in file.TypeOf(component).Fields)
                target.MutableValues.TryAdd(new FieldPath("", component, field.Name), new ExpandedValue(field.DefaultText, false, file.Path, first.Line));
        }
    }

    private ExpandedValue Merge(SceneValue value) => new(value.Text, value.Tuned, file.Path, value.Line);

    private bool IsReference(FieldPath path, string text) => text != EntityRef.None && file.TypeOf(path.Component).Find(path.Field)!.Kind == FieldKind.Entity;

    private static string InstanceId(string instance, string child) => child.Length == 0 ? instance : $"{instance}.{child}";

    private static string Choices(IEnumerable<string> children)
    {
        var names = string.Join(", ", children.Where(child => child.Length > 0));
        return names.Length == 0 ? "" : $" (it has {names})";
    }
}

/// <summary>A prefab with everything nested in it merged, in the naming of its own file.</summary>
public sealed class ExpandedPrefab
{
    private readonly SortedDictionary<string, ExpandedEntity> _entities;
    private readonly string _root;

    internal ExpandedPrefab(SceneFile file, SortedDictionary<string, ExpandedEntity> entities, IReadOnlyList<string> paths)
    {
        File = file;
        _entities = entities;
        _root = file.PrefabRoot.Id;
        Paths = paths;
    }

    public string Id => File.PrefabId;

    public SceneFile File { get; }

    /// <summary>This prefab file and every prefab file nested in it.</summary>
    public IReadOnlyList<string> Paths { get; }

    public IReadOnlyCollection<ExpandedEntity> Entities => _entities.Values;

    /// <summary>The path of one of its entities below an instance: "" for the root, <c>bulb</c>, <c>lamp.bulb</c>.</summary>
    public string ChildPathOf(string entityId)
    {
        if (entityId == _root)
            return "";
        return entityId.StartsWith(_root + ".", StringComparison.Ordinal) ? entityId[(_root.Length + 1)..] : SceneNames.NameOf(entityId);
    }

    /// <summary>The entity at a child path, or null.</summary>
    public ExpandedEntity? Find(string child)
    {
        if (child.Length == 0)
            return _entities[_root];
        return _entities.GetValueOrDefault($"{_root}.{child}") ?? _entities.GetValueOrDefault(SceneNames.EntityPrefix + child);
    }
}
