using System.Numerics;
using System.Text;

namespace ZEngine.Core.Scenes;

/// <summary>
/// One or more region files with prefabs merged in and text turned into component structs: what rendering, simulation and
/// games read. Immutable; after an edit compose again. Meant for load time: copy what a hot loop needs.
/// </summary>
public sealed class ComposedScene
{
    private readonly SortedDictionary<string, ComposedEntity> _entities = new(StringComparer.Ordinal);

    private ComposedScene(PrefabLibrary prefabs, IReadOnlyList<SceneFile> files)
    {
        Registry = prefabs.Registry;
        Prefabs = prefabs;
        Files = files;
    }

    public static ComposedScene Load(string path, PrefabLibrary prefabs) => Compose([SceneFile.Load(path, prefabs.Registry)], prefabs);

    /// <summary>Merges the files; throws <see cref="SceneFormatException"/> when prefabs, parents or references do not resolve or an id exists in two files.</summary>
    public static ComposedScene Compose(IReadOnlyList<SceneFile> files, PrefabLibrary prefabs)
    {
        var expanded = new SortedDictionary<string, ExpandedEntity>(StringComparer.Ordinal);
        var errors = new List<SceneError>();
        foreach (var file in files)
        {
            errors.AddRange(file.Validate());
            if (errors.Count > 0)
                continue;
            foreach (var (id, entity) in new SceneExpander(file, prefabs, []).Expand())
            {
                if (!expanded.TryAdd(id, entity))
                    errors.Add(new SceneError(file.Path, entity.Source.Line, $"'{id}' also exists in {expanded[id].File.Path}; entity names are unique in the whole world"));
            }
        }
        foreach (var file in files)
            errors.AddRange(errors.Count > 0 ? [] : SceneReferences.FindBroken(file, expanded));
        if (errors.Count > 0)
            throw new SceneFormatException(errors);

        var scene = new ComposedScene(prefabs, files);
        foreach (var entity in expanded.Values)
            scene.Create(entity, expanded);
        var nested = files.SelectMany(file => file.Entities).Where(entity => entity.Prefab != null).SelectMany(entity => prefabs.Expand(entity.Prefab!.Text).Paths);
        scene.SourcePaths = [.. files.Select(file => file.Path).Concat(nested).Distinct(StringComparer.Ordinal)];
        return scene;
    }

    public ComponentRegistry Registry { get; }

    /// <summary>The prefabs it was composed with: a changed copy of its files is composed with the same ones.</summary>
    public PrefabLibrary Prefabs { get; }

    public IReadOnlyList<SceneFile> Files { get; }

    /// <summary>The region files and every prefab file they use (to watch for changes).</summary>
    public IReadOnlyList<string> SourcePaths { get; private set; } = [];

    /// <summary>All entities in ordinal id order.</summary>
    public IReadOnlyCollection<ComposedEntity> Entities => _entities.Values;

    public ComposedEntity? Find(string entityId) => _entities.GetValueOrDefault(entityId);

    /// <summary>Entities with a component of type <typeparamref name="T"/>, in ordinal id order.</summary>
    public IEnumerable<(ComposedEntity Entity, T Component)> Each<T>() where T : struct
    {
        foreach (var entity in _entities.Values)
        {
            if (entity.TryGet<T>(out var component))
                yield return (entity, component);
        }
    }

    /// <summary>The one component of type <typeparamref name="T"/>, or null; more than one is an error.</summary>
    public (ComposedEntity Entity, T Component)? Single<T>() where T : struct
    {
        (ComposedEntity Entity, T Component)? found = null;
        foreach (var item in Each<T>())
        {
            if (found is { } first)
                throw new SceneFormatException(item.Entity.Source.File.Path, item.Entity.Source.Source.Line, $"{item.Entity.Id} and {first.Entity.Id} both have '{Registry.Get<T>().Id}'; a scene can have one");
            found = item;
        }
        return found;
    }

    /// <summary>The world of a <c>.world</c> file: all its region files as one scene.</summary>
    public static ComposedScene Load(WorldFile world, PrefabLibrary prefabs) => Compose([.. world.RegionFiles.Select(path => SceneFile.Load(path, prefabs.Registry))], prefabs);

    /// <summary>Only the entities written in <paramref name="file"/>, at the places they have in the whole scene.</summary>
    public ComposedScene Of(SceneFile file) => Where([file], entity => entity.Source.File == file);

    /// <summary>Only the entities that <paramref name="isKept"/>, at the places they have in the whole scene.</summary>
    public ComposedScene Where(Func<ComposedEntity, bool> isKept) => Where(Files, isKept);

    private ComposedScene Where(IReadOnlyList<SceneFile> files, Func<ComposedEntity, bool> isKept)
    {
        var part = new ComposedScene(Prefabs, files);
        foreach (var entity in _entities.Values.Where(isKept))
            part._entities.Add(entity.Id, entity);
        return part;
    }

    /// <summary>
    /// Text of everything the entities with one of <paramref name="components"/> say about them, and of their place in the
    /// world: equal text, equal result. For content hashes of derived data (bakes).
    /// </summary>
    public string ContentText(params IReadOnlyCollection<string> components)
    {
        var builder = new StringBuilder();
        foreach (var entity in _entities.Values)
        {
            if (!components.Any(entity.Source.Has))
                continue;
            builder.Append(entity.Id).Append(" @ ").Append(FieldText.Format(entity.World)).Append('\n');
            foreach (var (path, value) in entity.Source.Values)
            {
                if (components.Contains(path.Component))
                    builder.Append(entity.Id).Append('.').Append(path.Key).Append(" = ").Append(value.Text).Append('\n');
            }
        }
        return builder.ToString();
    }

    private ComposedEntity Create(ExpandedEntity source, SortedDictionary<string, ExpandedEntity> all)
    {
        if (_entities.TryGetValue(source.Id, out var existing))
            return existing;
        var parent = source.Parent == null ? null : Create(all[source.Parent], all);
        var components = new Dictionary<Type, object>();
        foreach (var group in source.Values.GroupBy(pair => pair.Key.Component))
        {
            var type = Registry.Find(group.Key)!;
            components.Add(type.DataType, type.Read(group.Select(pair => new KeyValuePair<string, string>(pair.Key.Field, pair.Value.Text))));
        }
        var entity = new ComposedEntity(source, parent, components);
        parent?.AddChild(entity);
        _entities.Add(entity.Id, entity);
        return entity;
    }
}

/// <summary>An entity of a <see cref="ComposedScene"/>: its components and its place in the world.</summary>
public sealed class ComposedEntity
{
    private readonly IReadOnlyDictionary<Type, object> _components;
    private readonly List<ComposedEntity> _children = [];

    internal ComposedEntity(ExpandedEntity source, ComposedEntity? parent, IReadOnlyDictionary<Type, object> components)
    {
        Source = source;
        Parent = parent;
        _components = components;
        Transform = TryGet<TransformComponent>(out var transform) ? transform : new TransformComponent();
        World = parent == null ? Transform.Matrix : Transform.Matrix * parent.World;
        IsTurned = Transform.Rotation != Vector3.Zero || parent is { IsTurned: true };
    }

    /// <summary><c>entity.x</c>, or <c>entity.x.bulb</c> out of a prefab.</summary>
    public string Id => Source.Id;

    /// <summary>The id without <c>entity.</c>.</summary>
    public string Name => SceneNames.NameOf(Id);

    /// <summary>The merged text and where it comes from: what an editor needs to find the line to change.</summary>
    public ExpandedEntity Source { get; }

    public ComposedEntity? Parent { get; }

    public IReadOnlyList<ComposedEntity> Children => _children;

    /// <summary>Local transform; the default when the entity has none.</summary>
    public TransformComponent Transform { get; }

    /// <summary>Local to world, row vectors.</summary>
    public Matrix4x4 World { get; }

    public Vector3 Position => World.Translation;

    /// <summary>True when it or an ancestor is rotated.</summary>
    public bool IsTurned { get; }

    /// <summary>
    /// Where it looks (local -Z), in degrees of yaw and pitch as in <see cref="MathUtil.ForwardFromYawPitch"/>. Exactly the
    /// authored rotation when no ancestor is turned.
    /// </summary>
    public (float Yaw, float Pitch) YawPitch
    {
        get
        {
            if (Parent is not { IsTurned: true })
                return (Transform.Rotation.Y, Transform.Rotation.X);
            var (yaw, pitch) = MathUtil.YawPitchFromForward(Vector3.TransformNormal(-Vector3.UnitZ, World));
            return (yaw * MathUtil.RadToDeg, pitch * MathUtil.RadToDeg);
        }
    }

    /// <summary>Unit vector it looks along (local -Z). Computed in double: float degrees are coarse enough that rounding again would show.</summary>
    public Vector3 Forward
    {
        get
        {
            var (yaw, pitch) = YawPitch;
            var (sinYaw, cosYaw) = Math.SinCos(double.DegreesToRadians(yaw));
            var (sinPitch, cosPitch) = Math.SinCos(double.DegreesToRadians(pitch));
            return new Vector3((float)(-sinYaw * cosPitch), (float)sinPitch, (float)(-cosYaw * cosPitch));
        }
    }

    public bool Has<T>() where T : struct => _components.ContainsKey(typeof(T));

    public bool TryGet<T>(out T component) where T : struct
    {
        component = default;
        if (!_components.TryGetValue(typeof(T), out var value))
            return false;
        component = (T)value;
        return true;
    }

    /// <summary>The component; throws when the entity does not have it.</summary>
    public T Get<T>() where T : struct => TryGet<T>(out var component) ? component : throw new SceneFormatException(Source.File.Path, Source.Source.Line, $"{Id} needs a {typeof(T).Name}");

    /// <summary>Half size of the world axis-aligned box around a local box of half size <paramref name="extent"/>.</summary>
    public Vector3 WorldExtent(Vector3 extent)
    {
        if (!IsTurned && World.M11 == 1f && World.M22 == 1f && World.M33 == 1f)
            return extent;
        return Vector3.Abs(new Vector3(World.M11, World.M12, World.M13)) * extent.X + Vector3.Abs(new Vector3(World.M21, World.M22, World.M23)) * extent.Y + Vector3.Abs(new Vector3(World.M31, World.M32, World.M33)) * extent.Z;
    }

    /// <summary>A local direction in the world, unit length.</summary>
    public Vector3 WorldDirection(Vector3 direction)
    {
        if (!IsTurned && World.M11 == 1f && World.M22 == 1f && World.M33 == 1f)
            return direction;
        return Vector3.Normalize(Vector3.TransformNormal(direction, World));
    }

    internal void AddChild(ComposedEntity child) => _children.Add(child);
}
