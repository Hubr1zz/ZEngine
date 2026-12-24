namespace ZEngine.Core.Scenes;

/// <summary>Something a prefab instance writes. <see cref="PrefabText"/> is the prefab's value, null when the instance adds the component.</summary>
public sealed record PrefabOverride(FieldPath Path, SceneValue Value, string? PrefabText)
{
    public bool IsAddedComponent => PrefabText == null;
}

/// <summary>A field in the text of a file.</summary>
public readonly record struct SceneLocation(SceneFile File, string EntityId, FieldPath Path);

/// <summary>
/// Result of <see cref="PrefabOperations.CreatePrefab"/>. <see cref="Renamed"/> maps the old ids of the entities that moved
/// into the prefab to their new ids (<c>entity.bulb</c> to <c>entity.lamp.bulb</c>); references in the same file are already
/// changed, references in other region files are up to the caller.
/// </summary>
public sealed record CreatedPrefab(SceneFile Prefab, IReadOnlyDictionary<string, string> Renamed);

/// <summary>
/// Editing of prefabs, without any user interface: turn entities into a prefab, list the overrides of an instance, apply
/// them to the prefab or go back to the prefab's values. Changes the <see cref="SceneFile"/>s in memory; the caller saves
/// them and composes its scenes again. An operation that throws has changed nothing.
/// </summary>
public static class PrefabOperations
{
    /// <summary>What the instance writes, in scene order; empty for an ordinary entity.</summary>
    public static IReadOnlyList<PrefabOverride> Overrides(SceneFile file, string entityId, PrefabLibrary prefabs)
    {
        var entity = file.Get(entityId);
        if (entity.Prefab == null)
            return [];
        var prefab = prefabs.Expand(entity.Prefab.Text);
        return [.. entity.Values.Select(pair => new PrefabOverride(pair.Key, pair.Value, PrefabText(prefab, entityId, pair.Key)))];
    }

    /// <summary>
    /// True when the instance writes the field although its prefab has it, also when both values happen to be equal. For an
    /// entity of a composed scene pass its <see cref="ExpandedEntity.File"/>, <see cref="ExpandedEntity.Source"/> and <see cref="ExpandedEntity.Child"/>.
    /// </summary>
    public static bool IsOverridden(SceneFile file, string entityId, FieldPath path, PrefabLibrary prefabs)
    {
        var entity = file.Get(entityId);
        return entity.Prefab != null && entity.Values.ContainsKey(path) && PrefabText(prefabs.Expand(entity.Prefab.Text), entityId, path) != null;
    }

    /// <summary>The value the field has without the instance's override, or null when the prefab does not have the component.</summary>
    public static string? PrefabValue(SceneFile file, string entityId, FieldPath path, PrefabLibrary prefabs)
    {
        var entity = GetInstance(file, entityId);
        return PrefabText(prefabs.Expand(entity.Prefab!.Text), entityId, path);
    }

    /// <summary>Back to the prefab: removes the override, or the whole component when the instance added it. False when there is nothing to remove.</summary>
    public static bool Revert(SceneFile file, string entityId, FieldPath path, PrefabLibrary prefabs)
    {
        file.CheckEditable();
        var entity = GetInstance(file, entityId);
        if (!entity.Values.ContainsKey(path))
            return false;
        foreach (var moved in ScopeOf(entity, path, prefabs.Expand(entity.Prefab!.Text)))
            entity.MutableValues.Remove(moved);
        prefabs.Invalidate();
        return true;
    }

    /// <summary>Removes every override and added component and brings removed parts back; only where the instance stands stays (its own position and rotation).</summary>
    public static void RevertAll(SceneFile file, string entityId, PrefabLibrary prefabs)
    {
        var entity = GetInstance(file, entityId);
        file.CheckEditable();
        foreach (var path in entity.Values.Keys.Where(path => !IsPlacement(path)).ToArray())
            entity.MutableValues.Remove(path);
        entity.MutableRemoved.Clear();
        prefabs.Invalidate();
    }

    /// <summary>
    /// Moves one override into the instance's prefab (or the whole component when the instance added it), so every other
    /// instance gets it too. Returns where it is now; when that is again a prefab instance (a nested prefab), applying the
    /// returned location moves it one prefab further in.
    /// </summary>
    public static SceneLocation Apply(SceneFile file, string entityId, FieldPath path, PrefabLibrary prefabs)
    {
        var entity = GetInstance(file, entityId);
        file.CheckEditable();
        if (!entity.Values.ContainsKey(path))
            throw new ArgumentException($"{entityId} does not override '{path.Key}'", nameof(path));
        var prefab = prefabs.Expand(entity.Prefab!.Text);
        Move(entity, prefab, ScopeOf(entity, path, prefab), prefabs);
        var (target, child) = Locate(prefab.File, path.Child);
        return new SceneLocation(prefab.File, target.Id, path with { Child = child });
    }

    /// <summary>Applies every override except where the instance stands (position and rotation of the instance itself); removed parts stay removed here only (<see cref="ApplyRemoval"/>). Returns the changed prefab file.</summary>
    public static SceneFile ApplyAll(SceneFile file, string entityId, PrefabLibrary prefabs)
    {
        var entity = GetInstance(file, entityId);
        file.CheckEditable();
        var prefab = prefabs.Expand(entity.Prefab!.Text);
        Move(entity, prefab, [.. entity.Values.Keys.Where(path => !IsPlacement(path))], prefabs);
        return prefab.File;
    }

    /// <summary>
    /// Turns <paramref name="entityId"/> and everything below it into the prefab file <paramref name="prefabPath"/> and leaves
    /// an instance in its place. The instance keeps position, rotation and parent; references from inside to entities
    /// outside become <c>none</c> in the prefab and an override on the instance. The prefab is added to the library, not saved.
    /// </summary>
    public static CreatedPrefab CreatePrefab(SceneFile file, string entityId, string prefabPath, PrefabLibrary prefabs)
    {
        file.CheckEditable();
        var root = file.Get(entityId);
        var prefab = SceneFile.Create(prefabPath, file.Registry);
        if (!prefab.IsPrefab || !SceneNames.IsPrefabId(prefab.PrefabId))
            throw new ArgumentException($"'{prefabPath}' must be named [a-z][a-z0-9_]*{SceneFile.PrefabExtension}", nameof(prefabPath));
        if (prefabs.Contains(prefab.PrefabId))
            throw new ArgumentException($"'{prefab.PrefabId}' already exists", nameof(prefabPath));
        var members = Subtree(file, root);
        var rootId = SceneNames.EntityPrefix + prefab.PrefabId[SceneNames.PrefabPrefix.Length..];
        var children = members.Where(member => member != root).Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        var taken = root.Prefab == null ? [] : prefabs.Expand(root.Prefab.Text).Entities.Select(entity => SceneNames.EntityPrefix + prefabs.Expand(root.Prefab.Text).ChildPathOf(entity.Id)).ToHashSet(StringComparer.Ordinal);
        if (children.FirstOrDefault(child => child == rootId || taken.Contains(child)) is { } conflict)
            throw new ArgumentException($"'{conflict}' would exist twice in {prefab.PrefabId}; rename it first", nameof(entityId));

        var instance = new SceneEntity(entityId) { Comment = root.Comment, Parent = root.Parent, Prefab = new SceneValue(prefab.PrefabId) };
        foreach (var member in members)
        {
            var isRoot = member == root;
            var copy = member.CloneAs(isRoot ? rootId : member.Id);
            if (isRoot)
                copy.Comment = "";
            copy.Parent = isRoot ? null : copy.Parent! with { Text = InPrefab(copy.Parent.Text)! };
            foreach (var (path, value) in member.Values)
            {
                var instancePath = path with { Child = isRoot ? path.Child : JoinChild(SceneNames.NameOf(member.Id), path.Child) };
                if (isRoot && IsPlacement(path))
                {
                    instance.MutableValues.Add(instancePath, value);
                    if (root.Prefab == null)
                        copy.MutableValues[path] = new SceneValue(file.TypeOf(path.Component).Find(path.Field)!.DefaultText);
                    else
                        copy.MutableValues.Remove(path);
                }
                else if (IsReference(file, path, value))
                {
                    var inside = InPrefab(value.Text);
                    if (inside == null)
                        instance.MutableValues.Add(instancePath, value);
                    copy.MutableValues[path] = value with { Text = inside ?? EntityRef.None };
                }
            }
            prefab.Insert(copy);
        }
        prefabs.Add(prefab);

        foreach (var member in members)
            file.RemoveEntity(member.Id);
        file.Insert(instance);
        var renamed = children.ToDictionary(child => child, child => $"{entityId}.{SceneNames.NameOf(child)}", StringComparer.Ordinal);
        RenameReferences(file, renamed);
        return new CreatedPrefab(prefab, renamed);

        // The id inside the prefab, or null for an entity outside it.
        string? InPrefab(string id)
        {
            var fileEntity = SceneNames.FileEntityOf(id);
            if (fileEntity == entityId)
                return rootId + id[entityId.Length..];
            return children.Contains(fileEntity) ? id : null;
        }
    }

    /// <summary>
    /// Takes a part out of one instance (a <c>removed</c> line), with what hangs below it and the instance's overrides of
    /// it; references to it become none. An entity of the file that hangs on it is an error: move or remove it first.
    /// </summary>
    public static void RemovePart(SceneFile file, string entityId, string child, PrefabLibrary prefabs)
    {
        file.CheckEditable();
        var entity = GetInstance(file, entityId);
        var prefab = prefabs.Expand(entity.Prefab!.Text);
        if (child.Length == 0 || prefab.Find(child) == null)
            throw new ArgumentException($"{prefab.Id} has no part '{child}'", nameof(child));
        var gone = PartsBelow(prefab, child);
        var ids = gone.Select(part => JoinChild(entityId, part)).ToHashSet(StringComparer.Ordinal);
        if (file.Entities.FirstOrDefault(other => other.Parent != null && ids.Contains(other.Parent.Text)) is { } hanging)
            throw new InvalidOperationException($"{hanging.Id} hangs on {hanging.Parent!.Text}; move or remove it first");
        foreach (var path in entity.Values.Keys.Where(path => gone.Contains(path.Child)).ToArray())
            entity.MutableValues.Remove(path);
        foreach (var part in entity.Removed.Keys.Where(gone.Contains).ToArray())
            entity.MutableRemoved.Remove(part);
        entity.MutableRemoved.Add(child, new SceneValue("1"));
        ClearReferences(file, ids);
        prefabs.Invalidate();
    }

    /// <summary>Brings back a part that <see cref="RemovePart"/> took out, as the prefab has it.</summary>
    public static bool RestorePart(SceneFile file, string entityId, string child, PrefabLibrary prefabs)
    {
        file.CheckEditable();
        if (!GetInstance(file, entityId).MutableRemoved.Remove(child))
            return false;
        prefabs.Invalidate();
        return true;
    }

    /// <summary>
    /// Takes the part out of the prefab itself, so every instance loses it. <paramref name="users"/> are the files that may
    /// use the prefab: their overrides of the part and references to it are cleaned up. Returns the changed prefab file.
    /// </summary>
    public static SceneFile ApplyRemoval(SceneFile file, string entityId, string child, PrefabLibrary prefabs, IReadOnlyCollection<SceneFile> users)
    {
        file.CheckEditable();
        var entity = GetInstance(file, entityId);
        if (!entity.Removed.ContainsKey(child))
            throw new ArgumentException($"{entityId} does not remove '{child}'", nameof(child));
        var prefab = prefabs.Expand(entity.Prefab!.Text);
        var gone = PartsBelow(prefab, child);
        var (target, inner) = Locate(prefab.File, child);
        entity.MutableRemoved.Remove(child);
        if (inner.Length > 0)
            target.MutableRemoved.Add(inner, new SceneValue("1"));
        else
            prefab.File.RemoveEntity(target.Id);
        foreach (var part in gone.Where(part => part != child).Order(StringComparer.Ordinal))
        {
            var (below, belowInner) = Locate(prefab.File, part);
            if (belowInner.Length == 0)
                prefab.File.RemoveEntity(below.Id);
        }
        ClearReferences(prefab.File, gone.Select(part => prefab.Find(part)!.Id).ToHashSet(StringComparer.Ordinal));
        foreach (var part in gone)
            MapPart(users, prefab.Id, part, null);
        prefabs.Invalidate();
        return prefab.File;
    }

    /// <summary>
    /// After an entity of a prefab file was renamed (or removed: <paramref name="newChild"/> null): the overrides, removed
    /// lines, parents and references that name it through an instance in <paramref name="files"/> follow, also through
    /// prefabs nested in prefabs. Entities that hung on a removed part hang on the instance.
    /// </summary>
    public static void MapPart(IReadOnlyCollection<SceneFile> files, string prefabId, string child, string? newChild)
    {
        var work = new Queue<(string Prefab, string Child, string? NewChild)>([(prefabId, child, newChild)]);
        while (work.TryDequeue(out var item))
        {
            foreach (var file in files)
            {
                foreach (var entity in file.Entities.Where(entity => entity.Prefab?.Text == item.Prefab).ToArray())
                {
                    file.CheckEditable();
                    MapPaths(entity, item.Child, item.NewChild);
                    MapIds(file, entity.Id, $"{entity.Id}.{item.Child}", item.NewChild == null ? null : $"{entity.Id}.{item.NewChild}");
                    if (!file.IsPrefab)
                        continue;
                    var isRoot = entity == file.PrefabRoot;
                    var name = SceneNames.NameOf(entity.Id);
                    work.Enqueue((file.PrefabId, isRoot ? item.Child : JoinChild(name, item.Child), item.NewChild == null || isRoot ? item.NewChild : JoinChild(name, item.NewChild)));
                }
            }
        }
    }

    /// <summary>
    /// Gives a prefab another name: its file (<see cref="SceneFile.Path"/>, same folder), its root entity when that had the
    /// old name, and the <c>prefab</c> lines of <paramref name="users"/>. Nothing is written to disk.
    /// </summary>
    public static SceneFile RenamePrefab(string prefabId, string newId, PrefabLibrary prefabs, IReadOnlyCollection<SceneFile> users)
    {
        if (!SceneNames.IsPrefabId(newId))
            throw new ArgumentException($"'{newId}' is not a prefab id (prefab.name)", nameof(newId));
        if (prefabs.Contains(newId))
            throw new ArgumentException($"'{newId}' already exists", nameof(newId));
        var old = prefabs.Get(prefabId);
        old.CheckEditable();
        var newName = newId[SceneNames.PrefabPrefix.Length..];
        var renamed = SceneFile.Create(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(old.Path) ?? "", newName + SceneFile.PrefabExtension), old.Registry);
        renamed.Header = old.Header;
        renamed.Footer = old.Footer;
        foreach (var entity in old.Entities)
            renamed.Insert(entity.CloneAs(entity.Id));
        var rootId = old.PrefabRoot.Id;
        var newRootId = SceneNames.EntityPrefix + newName;
        if (SceneNames.NameOf(rootId) == prefabId[SceneNames.PrefabPrefix.Length..] && renamed.Find(newRootId) == null)
            renamed.RenameEntity(rootId, newRootId);
        prefabs.Remove(prefabId);
        prefabs.Add(renamed);
        foreach (var file in users.Where(file => file != old).Append(renamed))
        {
            foreach (var entity in file.Entities.Where(entity => entity.Prefab?.Text == prefabId))
            {
                file.CheckEditable();
                entity.Prefab = entity.Prefab! with { Text = newId };
            }
        }
        prefabs.Invalidate();
        return renamed;
    }

    /// <summary>Sets the entity references of a file that name one of <paramref name="gone"/> to none. Returns how many.</summary>
    public static int ClearReferences(SceneFile file, IReadOnlySet<string> gone)
    {
        file.CheckEditable();
        var cleared = 0;
        foreach (var entity in file.Entities)
        {
            foreach (var (path, value) in entity.Values.Where(pair => IsReference(file, pair.Key, pair.Value) && gone.Contains(pair.Value.Text)).ToArray())
            {
                entity.MutableValues[path] = value with { Text = EntityRef.None };
                cleared++;
            }
        }
        return cleared;
    }

    private static void MapPaths(SceneEntity entity, string child, string? newChild)
    {
        foreach (var (path, value) in entity.Values.Where(pair => IsWithin(pair.Key.Child, child)).ToArray())
        {
            entity.MutableValues.Remove(path);
            if (newChild != null)
                entity.MutableValues[path with { Child = newChild + path.Child[child.Length..] }] = value;
        }
        foreach (var (part, value) in entity.Removed.Where(pair => IsWithin(pair.Key, child)).ToArray())
        {
            entity.MutableRemoved.Remove(part);
            if (newChild != null)
                entity.MutableRemoved[newChild + part[child.Length..]] = value;
        }
    }

    private static void MapIds(SceneFile file, string instanceId, string id, string? newId)
    {
        foreach (var entity in file.Entities)
        {
            if (entity.Parent != null && IsWithin(entity.Parent.Text, id))
                entity.Parent = entity.Parent with { Text = newId == null ? instanceId : newId + entity.Parent.Text[id.Length..] };
            foreach (var (path, value) in entity.Values.Where(pair => IsReference(file, pair.Key, pair.Value) && IsWithin(pair.Value.Text, id)).ToArray())
                entity.MutableValues[path] = value with { Text = newId == null ? EntityRef.None : newId + value.Text[id.Length..] };
        }
    }

    /// <summary>True for the path itself and what is inside it: <c>lamp</c> and <c>lamp.bulb</c> in <c>lamp</c>.</summary>
    private static bool IsWithin(string path, string outer) => path.StartsWith(outer, StringComparison.Ordinal) && (path.Length == outer.Length || path[outer.Length] == '.');

    /// <summary>A part and everything whose parent chain goes through it, by child path.</summary>
    private static HashSet<string> PartsBelow(ExpandedPrefab prefab, string child)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { prefab.Find(child)!.Id };
        for (var found = true; found;)
        {
            found = false;
            foreach (var part in prefab.Entities)
                found |= part.Parent != null && ids.Contains(part.Parent) && ids.Add(part.Id);
        }
        return [.. ids.Select(prefab.ChildPathOf)];
    }

    /// <summary>Changes references and parents by a map from old to new entity ids (entities below a renamed one follow).</summary>
    public static void RenameReferences(SceneFile file, IReadOnlyDictionary<string, string> renamed)
    {
        file.CheckEditable();
        foreach (var entity in file.Entities)
        {
            if (entity.Parent != null && TryRename(entity.Parent.Text, renamed, out var parent))
                entity.Parent = entity.Parent with { Text = parent };
            foreach (var (path, value) in entity.Values.Where(pair => IsReference(file, pair.Key, pair.Value)).ToArray())
            {
                if (TryRename(value.Text, renamed, out var id))
                    entity.MutableValues[path] = value with { Text = id };
            }
        }
    }

    private static bool TryRename(string id, IReadOnlyDictionary<string, string> renamed, out string result)
    {
        var fileEntity = SceneNames.FileEntityOf(id);
        result = id;
        if (!renamed.TryGetValue(fileEntity, out var target))
            return false;
        result = target + id[fileEntity.Length..];
        return true;
    }

    private static SceneEntity GetInstance(SceneFile file, string entityId)
    {
        var entity = file.Get(entityId);
        return entity.Prefab != null ? entity : throw new ArgumentException($"{entityId} is not a prefab instance", nameof(entityId));
    }

    private static List<SceneEntity> Subtree(SceneFile file, SceneEntity root)
    {
        var members = new List<SceneEntity> { root };
        for (var i = 0; i < members.Count; i++)
            members.AddRange(file.Entities.Where(entity => entity.Parent != null && SceneNames.FileEntityOf(entity.Parent.Text) == members[i].Id));
        return members;
    }

    /// <summary>The override itself, or every field of its component when the prefab does not have the component.</summary>
    private static FieldPath[] ScopeOf(SceneEntity entity, FieldPath path, ExpandedPrefab prefab)
    {
        if (prefab.Find(path.Child)?.Has(path.Component) == true)
            return [path];
        return [.. entity.Values.Keys.Where(other => other.Child == path.Child && other.Component == path.Component)];
    }

    private static void Move(SceneEntity entity, ExpandedPrefab prefab, FieldPath[] paths, PrefabLibrary prefabs)
    {
        var moves = new List<(SceneEntity Target, FieldPath Path, SceneValue Value)>();
        foreach (var path in paths)
        {
            var value = entity.Values[path];
            var (target, child) = Locate(prefab.File, path.Child);
            if (IsReference(prefab.File, path, value))
                value = value with { Text = ToPrefab(entity.Id, prefab, path, value.Text) };
            moves.Add((target, path with { Child = child }, value));
        }
        foreach (var (target, path, value) in moves)
        {
            var previous = target.Values.GetValueOrDefault(path);
            target.MutableValues[path] = new SceneValue(value.Text, value.Tuned, Join(previous?.Comment, value.Comment, " "), Join(previous?.Lead, value.Lead, "\n"));
            foreach (var field in prefab.File.TypeOf(path.Component).Fields)
            {
                if (target.Prefab == null)
                    target.MutableValues.TryAdd(path with { Field = field.Name }, new SceneValue(field.DefaultText));
            }
        }
        foreach (var path in paths)
            entity.MutableValues.Remove(path);
        prefabs.Invalidate();
    }

    private static string ToPrefab(string instanceId, ExpandedPrefab prefab, FieldPath path, string id)
    {
        if (SceneNames.FileEntityOf(id) != instanceId)
            throw new InvalidOperationException($"{instanceId}.{path.Key} refers to {id}, which is outside the prefab; it can only stay on the instance");
        var child = id.Length == instanceId.Length ? "" : id[(instanceId.Length + 1)..];
        return prefab.Find(child)?.Id ?? throw new InvalidOperationException($"{instanceId}.{path.Key}: {prefab.Id} has no entity '{child}'");
    }

    /// <summary>The entity of the prefab file that holds the child: an entity of the file, or inside one of its instances.</summary>
    private static (SceneEntity Entity, string Child) Locate(SceneFile prefab, string child)
    {
        var root = prefab.PrefabRoot;
        if (child.Length == 0)
            return (root, "");
        var dot = child.IndexOf('.');
        var first = prefab.Find(SceneNames.EntityPrefix + (dot < 0 ? child : child[..dot]));
        if (first == null || first == root)
            return (root, child);
        return (first, dot < 0 ? "" : child[(dot + 1)..]);
    }

    private static string? PrefabText(ExpandedPrefab prefab, string instanceId, FieldPath path)
    {
        if (prefab.Find(path.Child) is not { } target || !target.Values.TryGetValue(path with { Child = "" }, out var value))
            return null;
        if (value.Text == EntityRef.None || prefab.File.TypeOf(path.Component).Find(path.Field)!.Kind != FieldKind.Entity)
            return value.Text;
        var child = prefab.ChildPathOf(value.Text);
        return child.Length == 0 ? instanceId : $"{instanceId}.{child}";
    }

    private static bool IsPlacement(FieldPath path) => path.Child.Length == 0 && path.Component == SceneNames.TransformId && path.Field is ("position" or "rotation");

    private static bool IsReference(SceneFile file, FieldPath path, SceneValue value) => value.Text != EntityRef.None && file.TypeOf(path.Component).Find(path.Field)!.Kind == FieldKind.Entity;

    private static string JoinChild(string first, string rest) => rest.Length == 0 ? first : $"{first}.{rest}";

    private static string Join(string? first, string second, string separator)
    {
        if (string.IsNullOrEmpty(first) || first == second)
            return second;
        return second.Length == 0 ? first : first + separator + second;
    }
}
