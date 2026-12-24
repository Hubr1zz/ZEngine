using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// The things of a streamed world that the game moves (<see cref="MovableComponent"/>, <see cref="IGame.MoveObjects"/>). They
/// are in no cell and in no bake: they are part of the picture from the start, few as they are, and near the camera the
/// indirect light follows them (<see cref="GiWindow.Objects"/>). Per tick: <see cref="Begin"/>, <see cref="Set"/> for each,
/// <see cref="End"/>; one that is not set stands where the scene text puts it. A steady frame allocates nothing.
/// </summary>
public sealed class WorldObjects : IObjectMoves
{
    private readonly record struct Pose(Vector3 Position, Quaternion Rotation);

    private sealed class Entry(Pose home, (int Instance, Matrix4x4 Local)[] parts, GiObject? light)
    {
        public Pose Home { get; } = home;

        /// <summary>Its instances in the scene, and where they are in its own space.</summary>
        public (int Instance, Matrix4x4 Local)[] Parts { get; } = parts;

        public GiObject? Light { get; } = light;

        /// <summary>In the last two ticks.</summary>
        public Pose Before { get; set; } = home;

        public Pose Now { get; set; } = home;

        public Pose Shown { get; set; } = home;

        /// <summary>It did not travel there.</summary>
        public bool IsJump { get; set; }

        /// <summary>The last <see cref="Begin"/> in which it was set.</summary>
        public long Tick { get; set; }
    }

    private readonly Dictionary<string, Entry> _all = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);
    private readonly List<Entry> _list = [];
    private readonly TextWriter _log;
    private long _tick;

    /// <param name="scene">Gets the things, after everything else it has so far.</param>
    /// <param name="materials">By region, as the picture has them.</param>
    /// <param name="window">Null = their light is not asked for.</param>
    internal WorldObjects(WorldContent content, Scene scene, Func<int, IReadOnlyList<Material>> materials, GiWindow? window, RenderSettings? settings, TextWriter log)
    {
        _log = log;
        var cache = new SceneCache();
        for (var region = 0; region < content.Regions.Count; region++)
        {
            var part = content.Scene.Of(content.Regions[region].Region.File).Where(entity => entity.Has<MovableComponent>());
            if (part.Entities.Count > 0)
                Add(SceneLoader.Load(part, content.AssetRoot, TextWriter.Null, cache), part, scene, materials(region), window, settings);
        }
        if (_list.Count > 0)
            log.WriteLine($"world: {_list.Count} thing(s) can move");
    }

    /// <summary>How far the frame is into the tick after the last one: things are shown between the two last ones.</summary>
    public float Alpha { get; set; } = 1f;

    /// <summary>Throws when a thing that is to move cannot: the text says something that would silently stay behind.</summary>
    internal static void Check(ComposedScene scene)
    {
        foreach (var (entity, _) in scene.Each<MovableComponent>())
        {
            if (entity.Has<ColliderComponent>())
                throw new SceneFormatException(entity.Source.File.Path, entity.Source.Source.Line, $"{entity.Id} is movable and has a collider: solids of a streamed world cannot move yet, creatures would still collide with it where it is written");
            if (entity.Children.Count > 0)
                throw new SceneFormatException(entity.Source.File.Path, entity.Source.Source.Line, $"{entity.Id} is movable and the parent of {entity.Children[0].Id}: a movable thing cannot take others along yet (docs/预研规划.md D36)");
            if (!Matrix4x4.Decompose(entity.World, out _, out _, out _))
                throw new SceneFormatException(entity.Source.File.Path, entity.Source.Source.Line, $"{entity.Id} is movable, but its transform is skewed or flat");
        }
    }

    private void Add(Scene own, ComposedScene part, Scene scene, IReadOnlyList<Material> materials, GiWindow? window, RenderSettings? settings)
    {
        var (mesh, material, texture) = (scene.Meshes.Count, scene.Materials.Count, scene.Textures.Count);
        scene.Meshes.AddRange(own.Meshes);
        scene.Textures.AddRange(own.Textures);
        for (var i = 0; i < own.Materials.Count; i++)
        {
            // The region's .materials file was applied to all of its materials at once; its textures are streamed.
            var raw = own.Materials[i];
            var look = materials.FirstOrDefault(known => known.Name == raw.Name) ?? raw;
            own.Materials[i] = look with { BaseColorTexture = raw.BaseColorTexture, NormalTexture = raw.NormalTexture, OcclusionTexture = raw.OcclusionTexture, MetallicRoughnessTexture = raw.MetallicRoughnessTexture };
            scene.Materials.Add(own.Materials[i] with { BaseColorTexture = Shift(raw.BaseColorTexture), NormalTexture = Shift(raw.NormalTexture), OcclusionTexture = Shift(raw.OcclusionTexture), MetallicRoughnessTexture = Shift(raw.MetallicRoughnessTexture) });
        }
        foreach (var (entity, movable) in part.Each<MovableComponent>())
        {
            Matrix4x4.Decompose(entity.World, out _, out var rotation, out var position);
            Matrix4x4.Invert(Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position), out var toOwn);
            var shape = new Scene(entity.Name);
            shape.Meshes.AddRange(own.Meshes);
            shape.Materials.AddRange(own.Materials);
            var parts = new List<(int, Matrix4x4)>();
            for (var i = 0; i < own.PlacedInstances; i++)
            {
                if (own.InstanceOwners[i] != entity.Id)
                    continue;
                var instance = own.Instances[i];
                shape.Instances.Add(instance with { World = instance.World * toOwn });
                parts.Add((scene.Instances.Count, instance.World * toOwn));
                scene.Instances.Add(instance with { MeshIndex = mesh + instance.MeshIndex, MaterialIndex = material + instance.MaterialIndex });
            }
            GiObject? light = null;
            if (movable.Indirect && window != null && TriangleBvh.Triangles(shape) is { Count: > 0 } triangles)
            {
                light = new GiObject(triangles, VoxelGi.Materials(shape, settings!), window.VoxelSize) { Position = position, Rotation = rotation };
                window.Objects.Add(light);
            }
            var entry = new Entry(new Pose(position, rotation), [.. parts], light);
            _all.Add(entity.Id, entry);
            _list.Add(entry);
        }

        int Shift(int index) => index < 0 ? index : index + texture;
    }

    public void Begin() => _tick++;

    public void Set(string entity, Vector3 position, Quaternion rotation, bool isJump = false)
    {
        var length = rotation.Length();
        // One such value would stay in the probes for good.
        if (!float.IsFinite(position.X + position.Y + position.Z) || !float.IsFinite(length) || length < 1e-3f)
            throw new ArgumentException($"{entity}: a thing cannot be moved to {position} {rotation}");
        if (!_all.TryGetValue(entity, out var entry))
        {
            if (_unknown.Add(entity))
                _log.WriteLine($"objects: warning: {entity} is not movable in this world; its move is ignored");
            return;
        }
        Move(entry, new Pose(position, Quaternion.Normalize(rotation)), isJump);
        entry.Tick = _tick;
    }

    public void End()
    {
        foreach (var entry in _list)
        {
            if (entry.Tick != _tick)
                Move(entry, entry.Home, entry.Now != entry.Home);
        }
    }

    private void Move(Entry entry, Pose now, bool isJump)
    {
        // Before the first tick nothing was anywhere.
        isJump |= _tick == 1 && now != entry.Now;
        entry.Before = isJump ? now : entry.Now;
        entry.Now = now;
        entry.IsJump |= isJump;
    }

    /// <summary>Once per frame: moves the instances to where they are now.</summary>
    internal void Show(StreamedGeometry target)
    {
        foreach (var entry in _list)
        {
            var pose = entry.Now;
            if (entry.Before != entry.Now)
                pose = new Pose(Vector3.Lerp(entry.Before.Position, entry.Now.Position, Alpha), Quaternion.Slerp(entry.Before.Rotation, entry.Now.Rotation, Alpha));
            if (pose == entry.Shown)
                continue;
            Place(target, entry, pose, entry.IsJump);
            entry.IsJump = false;
        }
    }

    private static void Place(StreamedGeometry target, Entry entry, Pose pose, bool isJump)
    {
        entry.Shown = pose;
        var world = Matrix4x4.CreateFromQuaternion(pose.Rotation) * Matrix4x4.CreateTranslation(pose.Position);
        foreach (var (instance, local) in entry.Parts)
            target.MoveInstance(instance, local * world, isJump);
        if (entry.Light is { } light)
            (light.Position, light.Rotation) = pose;
    }
}
