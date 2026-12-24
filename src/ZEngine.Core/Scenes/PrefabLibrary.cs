namespace ZEngine.Core.Scenes;

/// <summary>
/// The prefabs a program can use: every <c>*.prefab</c> file below the given folders, under <c>prefab.&lt;file name&gt;</c>.
/// Files are parsed when first needed. After changing a prefab's <see cref="SceneFile"/> call <see cref="Invalidate"/>
/// (<see cref="PrefabOperations"/> does), then compose the scenes again.
/// </summary>
public sealed class PrefabLibrary
{
    private readonly SortedDictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneFile> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExpandedPrefab> _expanded = new(StringComparer.Ordinal);

    public PrefabLibrary(ComponentRegistry registry)
    {
        Registry = registry;
    }

    public ComponentRegistry Registry { get; }

    /// <summary>Applies to every file of the library, see <see cref="SceneFile.Lock"/>.</summary>
    internal SceneEditLock? Lock
    {
        get;
        set
        {
            field = value;
            foreach (var file in _files.Values)
                file.Lock = value;
        }
    }

    /// <summary>The files read so far (or added), in id order.</summary>
    public IReadOnlyList<SceneFile> LoadedFiles => [.. _files.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value)];

    /// <summary>Ids of all known prefabs, ordinal.</summary>
    public IReadOnlyCollection<string> Ids => _paths.Keys;

    /// <summary>Library of the prefab files below <paramref name="directories"/> (missing folders are skipped). Two files of the same name are an error: the name is the id.</summary>
    public static PrefabLibrary Scan(ComponentRegistry registry, params IEnumerable<string> directories)
    {
        var library = new PrefabLibrary(registry);
        foreach (var directory in directories.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*" + SceneFile.PrefabExtension, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var id = SceneFile.PrefabIdOf(path);
                if (!library._paths.TryAdd(id, path))
                    throw new SceneFormatException(path, 0, $"'{id}' already exists at {library._paths[id]}");
            }
        }
        return library;
    }

    /// <summary>Adds a prefab that is not (yet) on disk, or replaces nothing: an id that exists is an error.</summary>
    public void Add(SceneFile prefab)
    {
        Lock?.Check(prefab.Path);
        if (!prefab.IsPrefab)
            throw new ArgumentException($"{prefab.Path} is not a {SceneFile.PrefabExtension} file", nameof(prefab));
        var errors = prefab.Validate();
        if (errors.Count > 0)
            throw new SceneFormatException(errors);
        if (!_paths.TryAdd(prefab.PrefabId, prefab.Path))
            throw new ArgumentException($"'{prefab.PrefabId}' already exists at {_paths[prefab.PrefabId]}", nameof(prefab));
        _files.Add(prefab.PrefabId, prefab);
        prefab.Lock = Lock;
        Invalidate();
    }

    /// <summary>Forgets a prefab; its file on disk stays. Files that use it no longer compose.</summary>
    internal bool Remove(string prefabId)
    {
        Lock?.Check(prefabId);
        _files.Remove(prefabId);
        Invalidate();
        return _paths.Remove(prefabId);
    }

    /// <summary>File path of a prefab.</summary>
    public string PathOf(string prefabId) => _paths.TryGetValue(prefabId, out var path) ? path : throw new KeyNotFoundException($"prefab '{prefabId}' does not exist");

    public bool Contains(string prefabId) => _paths.ContainsKey(prefabId);

    /// <summary>The prefab's own text.</summary>
    public SceneFile Get(string prefabId)
    {
        if (_files.TryGetValue(prefabId, out var file))
            return file;
        if (!_paths.TryGetValue(prefabId, out var path))
            throw new KeyNotFoundException($"prefab '{prefabId}' does not exist");
        file = SceneFile.Load(path, Registry);
        file.Lock = Lock;
        _files.Add(prefabId, file);
        return file;
    }

    /// <summary>The prefab with nested prefabs merged in.</summary>
    public ExpandedPrefab Expand(string prefabId) => Expand(prefabId, []);

    /// <summary>Forgets merged prefabs, so the next composition sees edited files.</summary>
    public void Invalidate() => _expanded.Clear();

    internal ExpandedPrefab Expand(string prefabId, IReadOnlyList<string> open)
    {
        if (_expanded.TryGetValue(prefabId, out var expanded))
            return expanded;
        var file = Get(prefabId);
        if (open.Contains(prefabId))
            throw new SceneFormatException(file.Path, 0, $"prefab contains itself: {string.Join(" -> ", open.SkipWhile(id => id != prefabId).Append(prefabId))}");
        var entities = new SceneExpander(file, this, [.. open, prefabId]).Expand();
        var nested = file.Entities.Where(entity => entity.Prefab != null).SelectMany(entity => _expanded[entity.Prefab!.Text].Paths);
        expanded = new ExpandedPrefab(file, entities, [.. nested.Prepend(file.Path).Distinct(StringComparer.Ordinal)]);
        var errors = SceneReferences.FindBroken(file, entities);
        if (errors.Count > 0)
            throw new SceneFormatException(errors);
        _expanded.Add(prefabId, expanded);
        return expanded;
    }
}

/// <summary>Checks that entity references name an entity that exists.</summary>
internal static class SceneReferences
{
    public static List<SceneError> FindBroken(SceneFile file, IReadOnlyDictionary<string, ExpandedEntity> entities)
    {
        var errors = new List<SceneError>();
        foreach (var entity in file.Entities)
        {
            foreach (var (path, value) in entity.Values)
            {
                if (value.Text == EntityRef.None || file.TypeOf(path.Component).Find(path.Field)!.Kind != FieldKind.Entity || entities.ContainsKey(value.Text))
                    continue;
                errors.Add(file.Error(value, $"{entity.Id}.{path.Key}: entity '{value.Text}' does not exist{(file.IsPrefab ? " in this prefab (a prefab can only refer to its own entities)" : "")}"));
            }
        }
        return errors;
    }
}
