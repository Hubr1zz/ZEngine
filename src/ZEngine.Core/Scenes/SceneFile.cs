using System.Text;

namespace ZEngine.Core.Scenes;

/// <summary>
/// The text of one <c>.scene</c> or <c>.prefab</c> file (docs/场景格式.md): entities with their values, comments and
/// <c>@tuned</c> marks. <see cref="Parse"/> reports every problem with its line; <see cref="ToText"/> writes the one
/// canonical form (sorted, LF), so writing what was read changes nothing once a file is canonical. Edits go through the
/// methods here, which check names and values against the <see cref="ComponentRegistry"/>.
/// </summary>
public sealed class SceneFile
{
    public const string SceneExtension = ".scene";
    public const string PrefabExtension = ".prefab";

    private readonly SortedDictionary<string, SceneEntity> _entities = new(StringComparer.Ordinal);
    private string _header = "";
    private string _footer = "";

    private SceneFile(string path, ComponentRegistry registry)
    {
        Path = path;
        Registry = registry;
    }

    /// <summary>File path, or any name used in messages.</summary>
    public string Path { get; }

    public ComponentRegistry Registry { get; }

    public bool IsPrefab => Path.EndsWith(PrefabExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>prefab.&lt;file name&gt;</c> of a prefab file.</summary>
    public string PrefabId => PrefabIdOf(Path);

    /// <summary>Comment block at the top of the file (followed by a blank line).</summary>
    public string Header
    {
        get => _header;
        set
        {
            CheckEditable();
            _header = value;
        }
    }

    /// <summary>Comment block at the end of the file.</summary>
    public string Footer
    {
        get => _footer;
        set
        {
            CheckEditable();
            _footer = value;
        }
    }

    /// <summary>While set, the file changes only when the lock is open: an editor routes every edit through its undo stack.</summary>
    internal SceneEditLock? Lock { get; set; }

    /// <summary>Entities in ordinal id order.</summary>
    public IReadOnlyCollection<SceneEntity> Entities => _entities.Values;

    /// <summary>Fields the text did not list although it lists their component; they got the default and are written by <see cref="ToText"/>.</summary>
    public IReadOnlyList<SceneError> MissingFields { get; private set; } = [];

    public static SceneFile Create(string path, ComponentRegistry registry) => new(path, registry);

    public static string PrefabIdOf(string path) => SceneNames.PrefabPrefix + System.IO.Path.GetFileNameWithoutExtension(path);

    public static SceneFile Load(string path, ComponentRegistry registry) => Parse(File.ReadAllText(path), path, registry);

    /// <summary>Parses scene text; throws <see cref="SceneFormatException"/> listing every problem.</summary>
    public static SceneFile Parse(string text, string path, ComponentRegistry registry)
    {
        var file = new SceneFile(path, registry);
        var errors = new SceneFileReader(file, text).Read();
        if (errors.Count == 0)
            errors.AddRange(file.Validate());
        if (errors.Count > 0)
            throw new SceneFormatException(errors);
        file.MissingFields = file.FillMissingFields();
        return file;
    }

    public SceneEntity? Find(string entityId) => _entities.GetValueOrDefault(entityId);

    public SceneEntity Get(string entityId) => Find(entityId) ?? throw new KeyNotFoundException($"{Path} has no entity '{entityId}'");

    /// <summary>The canonical text. Reading it gives an equal file.</summary>
    public string ToText()
    {
        var builder = new StringBuilder();
        AppendBlock(builder, Header);
        foreach (var entity in _entities.Values)
        {
            if (builder.Length > 0)
                builder.Append('\n');
            AppendBlock(builder, entity.Comment);
            if (entity.Parent is { } parent)
                AppendValue(builder, entity.Id, SceneNames.ParentKey, parent);
            if (entity.Prefab is { } prefab)
                AppendValue(builder, entity.Id, SceneNames.PrefabKey, prefab);
            foreach (var (child, value) in entity.Removed)
                AppendValue(builder, entity.Id, $"{SceneNames.RemovedKey}.{child}", value);
            foreach (var (path, value) in entity.Values)
                AppendValue(builder, entity.Id, path.Key, value);
        }
        if (Footer.Length == 0)
            return builder.ToString();
        if (builder.Length > 0)
            builder.Append('\n');
        AppendBlock(builder, Footer);
        return builder.ToString();
    }

    public void Save() => File.WriteAllText(Path, ToText());

    /// <summary>Adds an ordinary entity with a default transform.</summary>
    public SceneEntity AddEntity(string entityId)
    {
        var entity = AddBare(entityId);
        AddComponent(entityId, SceneNames.TransformId);
        return entity;
    }

    /// <summary>Adds an instance of a prefab, without overrides.</summary>
    public SceneEntity AddInstance(string entityId, string prefabId)
    {
        if (!SceneNames.IsPrefabId(prefabId))
            throw new ArgumentException($"'{prefabId}' is not a prefab id (prefab.name)", nameof(prefabId));
        var entity = AddBare(entityId);
        entity.Prefab = new SceneValue(prefabId);
        return entity;
    }

    /// <summary>Removes one entity; entities that have it as parent or refer to it are found by <see cref="Validate"/> and by composing.</summary>
    public bool RemoveEntity(string entityId)
    {
        CheckEditable();
        return _entities.Remove(entityId);
    }

    /// <summary>Gives an entity another id; parents and references in this file follow.</summary>
    public SceneEntity RenameEntity(string entityId, string newId)
    {
        CheckEditable();
        var entity = Get(entityId);
        if (!SceneNames.IsFileEntityId(newId))
            throw new ArgumentException($"'{newId}' is not an entity id (entity.name)", nameof(newId));
        if (_entities.ContainsKey(newId))
            throw new ArgumentException($"{Path} already has '{newId}'", nameof(newId));
        var renamed = entity.CloneAs(newId);
        _entities.Remove(entityId);
        _entities.Add(newId, renamed);
        PrefabOperations.RenameReferences(this, new Dictionary<string, string>(StringComparer.Ordinal) { [entityId] = newId });
        return renamed;
    }

    public void SetParent(string entityId, string? parentId)
    {
        CheckEditable();
        var entity = Get(entityId);
        var previous = entity.Parent;
        entity.Parent = parentId == null ? null : (previous ?? new SceneValue(parentId)) with { Text = parentId };
        var errors = Validate();
        if (errors.Count == 0)
            return;
        entity.Parent = previous;
        throw new SceneFormatException(errors);
    }

    /// <summary>Adds a component with every field at its default.</summary>
    public void AddComponent(string entityId, string componentId)
    {
        CheckEditable();
        var entity = Get(entityId);
        if (entity.Has(componentId))
            throw new ArgumentException($"{entityId} already has component '{componentId}'", nameof(componentId));
        foreach (var field in TypeOf(componentId).Fields)
            entity.MutableValues.Add(new FieldPath("", componentId, field.Name), new SceneValue(field.DefaultText));
    }

    /// <summary>Adds or replaces a whole component by the values of <paramref name="component"/>; existing comments and tuned marks stay.</summary>
    public void SetComponent<T>(string entityId, T component) where T : struct
    {
        CheckEditable();
        var entity = Get(entityId);
        var type = Registry.Get<T>();
        foreach (var (name, text) in type.Write(component))
        {
            var path = new FieldPath("", type.Id, name);
            entity.MutableValues[path] = (entity.Values.GetValueOrDefault(path) ?? new SceneValue(text)) with { Text = text };
        }
    }

    /// <summary>Removes what the entity writes of a component: the component itself, or on a prefab instance its overrides.</summary>
    public bool RemoveComponent(string entityId, string componentId, string child = "")
    {
        CheckEditable();
        var entity = Get(entityId);
        var paths = entity.Values.Keys.Where(path => path.Component == componentId && path.Child == child).ToArray();
        if (paths.Length == 0)
            return false;
        if (paths.Length == entity.Values.Count && entity.Parent == null && entity.Prefab == null)
            throw new InvalidOperationException($"'{componentId}' is all that {entityId} consists of; remove the entity instead");
        foreach (var path in paths)
            entity.MutableValues.Remove(path);
        return true;
    }

    /// <summary>
    /// Writes one field. On an ordinary entity the component must be there; on a prefab instance this creates or changes
    /// an override. <paramref name="tuned"/> null keeps the mark. Throws when the value does not fit the field.
    /// </summary>
    public void Set(string entityId, FieldPath path, string text, bool? tuned = null)
    {
        CheckEditable();
        var entity = Get(entityId);
        var field = TypeOf(path.Component).Find(path.Field) ?? throw new ArgumentException($"component '{path.Component}' has no field '{path.Field}'", nameof(path));
        if (!field.IsValid(text, out var error))
            throw new ArgumentException($"{entityId}.{path.Key}: {error}", nameof(text));
        if (entity.Prefab == null && !entity.Values.ContainsKey(path))
            throw new ArgumentException($"{entityId} has no '{path.Key}'", nameof(path));
        var previous = entity.Values.GetValueOrDefault(path) ?? new SceneValue(text);
        entity.MutableValues[path] = previous with { Text = text, Tuned = tuned ?? previous.Tuned };
    }

    /// <summary>
    /// Problems inside this file alone: overrides or removed parts on ordinary entities, parents that do not exist or form a loop, a prefab
    /// without exactly one root. What needs the prefabs is checked when composing.
    /// </summary>
    public List<SceneError> Validate()
    {
        var errors = new List<SceneError>();
        foreach (var entity in _entities.Values)
        {
            if (entity.Prefab == null && entity.Values.FirstOrDefault(pair => pair.Key.Child.Length > 0) is { Value: { } value } pair)
                errors.Add(Error(value, $"{entity.Id}.{pair.Key.Key}: only a prefab instance can have overrides"));
            if (entity.Prefab == null && entity.Removed.Count > 0)
                errors.Add(Error(entity.Removed.Values.First(), $"{entity.Id}: only a prefab instance can have removed parts"));
            if (entity.Parent is { } parent && ParentProblem(entity, parent.Text) is { } problem)
                errors.Add(Error(parent, problem));
        }
        if (!IsPrefab)
            return errors;
        if (!SceneNames.IsPrefabId(PrefabId))
            errors.Add(new SceneError(Path, 0, $"'{PrefabId}' is not a valid prefab id; name the file [a-z][a-z0-9_]*{PrefabExtension}"));
        var roots = _entities.Values.Where(entity => entity.Parent == null).ToArray();
        if (roots.Length != 1)
            errors.Add(new SceneError(Path, 0, $"a prefab needs exactly one entity without a parent, found {roots.Length}{(roots.Length == 0 ? "" : ": " + string.Join(", ", roots.Select(root => root.Id)))}"));
        return errors;
    }

    /// <summary>The entity without a parent of a prefab file.</summary>
    public SceneEntity PrefabRoot => _entities.Values.Single(entity => entity.Parent == null);

    internal ComponentType TypeOf(string componentId) => Registry.Find(componentId) ?? throw new ArgumentException($"unknown component '{componentId}'", nameof(componentId));

    internal SceneEntity GetOrAdd(string entityId)
    {
        if (!_entities.TryGetValue(entityId, out var entity))
            _entities.Add(entityId, entity = new SceneEntity(entityId));
        return entity;
    }

    internal void Insert(SceneEntity entity)
    {
        CheckEditable();
        _entities.Add(entity.Id, entity);
    }

    /// <summary>Puts an entity back (undo); null removes the one of that id.</summary>
    internal void Restore(string entityId, SceneEntity? entity)
    {
        CheckEditable();
        if (entity == null)
            _entities.Remove(entityId);
        else
            _entities[entityId] = entity;
    }

    /// <summary>Throws while an editor holds the file and no command is running.</summary>
    internal void CheckEditable() => Lock?.Check(Path);

    internal SceneError Error(SceneValue? value, string message) => new(Path, value?.Line ?? 0, message);

    private SceneEntity AddBare(string entityId)
    {
        CheckEditable();
        if (!SceneNames.IsFileEntityId(entityId))
            throw new ArgumentException($"'{entityId}' is not an entity id (entity.name)", nameof(entityId));
        if (_entities.ContainsKey(entityId))
            throw new ArgumentException($"{Path} already has '{entityId}'", nameof(entityId));
        return GetOrAdd(entityId);
    }

    private string? ParentProblem(SceneEntity entity, string parentId)
    {
        if (!SceneNames.IsEntityId(parentId))
            return $"'{parentId}' is not an entity id";
        var current = parentId;
        for (var steps = 0; steps <= _entities.Count; steps++)
        {
            var fileEntity = SceneNames.FileEntityOf(current);
            if (fileEntity == entity.Id)
                return $"{entity.Id} is its own ancestor";
            if (Find(fileEntity) is not { } ancestor)
                return $"parent '{current}' is not in this file";
            if (ancestor.Prefab == null && current != fileEntity)
                return $"parent '{current}': {fileEntity} is not a prefab instance";
            if (ancestor.Parent == null)
                return null;
            current = ancestor.Parent.Text;
        }
        return null;
    }

    private List<SceneError> FillMissingFields()
    {
        var missing = new List<SceneError>();
        foreach (var entity in _entities.Values.Where(entity => entity.Prefab == null))
        {
            foreach (var component in entity.Values.Keys.Select(path => path.Component).Distinct().ToArray())
            {
                foreach (var field in TypeOf(component).Fields)
                {
                    if (entity.MutableValues.TryAdd(new FieldPath("", component, field.Name), new SceneValue(field.DefaultText)))
                        missing.Add(new SceneError(Path, entity.Line, $"{entity.Id}.{component}.{field.Name} is not listed, using the default {field.DefaultText}"));
                }
            }
        }
        return missing;
    }

    private static void AppendBlock(StringBuilder builder, string comment)
    {
        if (comment.Length > 0)
            builder.Append(comment).Append('\n');
    }

    private static void AppendValue(StringBuilder builder, string entityId, string key, SceneValue value)
    {
        AppendBlock(builder, value.Lead);
        builder.Append(entityId).Append('.').Append(key).Append(" = ").Append(value.Text);
        if (value.Tuned)
            builder.Append(' ').Append(ParamFile.TunedMarker);
        if (value.Comment.Length > 0)
            builder.Append(' ').Append(value.Comment);
        builder.Append('\n');
    }
}
