using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// Derives the cells of one region from its entities. Things go to the cell of their origin; drawn meshes to the cell of
/// their middle, and meshes bigger than a cell are cut by triangle, unless they have levels of detail (the pieces would
/// switch at different distances); dressing cards to the cell of their anchor, decals to the
/// cell of their middle; solids go whole to every cell they reach into, so a
/// cell answers queries inside it without its neighbours.
/// </summary>
internal static class RegionBuilder
{
    /// <summary>Change when the same region should give different cells or the file layout changes: rebuilds every cache.</summary>
    public const int Version = 9;

    private sealed class Part
    {
        public readonly List<string> Entities = [];
        public readonly List<PartInstance> Instances = [];
        public readonly List<Light> Lights = [];
        public readonly List<Vector3> ColliderVertices = [];
        public readonly List<int> ColliderIndices = [];
        public readonly HashSet<string> Meshes = [];

        /// <summary>With the gate of their entry in the <c>.dressing</c> file; null = none.</summary>
        public readonly List<(GpuDrawInstance Card, FoliageGate? Gate)> Cards = [];
        public readonly List<Decal> Decals = [];
        public Vector3 Min = new(float.MaxValue);
        public Vector3 Max = new(float.MinValue);
        public long MeshBytes;

        public void Include(Vector3 min, Vector3 max)
        {
            Min = Vector3.Min(Min, min);
            Max = Vector3.Max(Max, max);
        }

        public void Include(Vector3 center, float radius) => Include(center - new Vector3(radius), center + new Vector3(radius));
    }

    /// <summary>Longest edge of a solid (m), twice the largest world: a typing mistake must not fill the cache with cells.</summary>
    private const float LargestSolid = 4096f;

    /// <summary>Corners numbered by bits x=1, y=2, z=4; counter-clockwise from outside.</summary>
    private static readonly int[] _boxTriangles = [0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6];

    /// <summary>Everything the result depends on, for the cache: the entities' text and places, the models' bytes, the dressing, the cell size and <see cref="Version"/>.</summary>
    /// <param name="dressing">Path of its <c>.dressing</c> file; null = none.</param>
    public static string Hash(ComposedScene region, float cell, ModelHashes models, string? dressing)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version} {cell}\n")));
        hash.AppendData(Encoding.UTF8.GetBytes(region.ContentText([.. region.Registry.Types.Select(type => type.Id)])));
        foreach (var (_, model) in region.Each<ModelComponent>())
            hash.AppendData(models.Of(model.Source));
        if (dressing != null)
            hash.AppendData(DressingFile.SourceHash(dressing));
        return Name(hash.GetHashAndReset());
    }

    /// <param name="region">The entities of the region only, at their places in the world.</param>
    /// <param name="scene"><paramref name="region"/> loaded, with the ground of its terrain (<see cref="TerrainView"/>): drawn from the cells like any mesh, while the creatures stand on the terrain itself (<see cref="CreatureField.Connect"/>).</param>
    /// <param name="dressing">Its cards and decals, world coordinates; null = none.</param>
    /// <param name="assetRoot">What the paths of the atlases are stored relative to.</param>
    /// <param name="cache">Receives the meshes and textures under their keys.</param>
    public static (RegionIndex Index, PartData[] Parts) Build(ComposedScene region, Scene scene, DressingData? dressing, string assetRoot, bool farOnly, float cell, StreamCache cache, TextWriter log)
    {
        if (scene.Field != null || scene.DrawInstances.Count > 0 || region.Each<GrassSheetComponent>().Any())
            throw new FormatException($"{region.Files[0].Path}: a heightfield, grass, a grass sheet or water cannot be in a streamed world yet");
        var parts = new SortedDictionary<CellId, Part>();
        foreach (var entity in region.Entities)
        {
            if (entity.Has<TransformComponent>())
                PartOf(CellId.Of(entity.Position, cell)).Entities.Add(entity.Id);
        }
        foreach (var light in scene.Lights)
        {
            if (light.Type == LightType.Directional)
                continue;
            var part = PartOf(CellId.Of(light.Position, cell));
            part.Lights.Add(light);
            part.Include(light.Position, light.Position);
        }
        AddInstances(scene, cell, cache, PartOf);
        if (!farOnly)
            AddColliders(region, scene, cell, log, PartOf);
        if (dressing != null)
            AddDressing(dressing, cell, PartOf);

        var textures = scene.Textures.Select(texture => new TextureInfo(KeyOf(texture), texture.Mips.Sum(mip => (long)mip.Length))).ToArray();
        for (var i = 0; i < textures.Length; i++)
            cache.SaveTexture(textures[i].Key, scene.Textures[i]);
        var data = parts.Values.Select(part => new PartData { Entities = [.. part.Entities], Instances = [.. part.Instances], Lights = [.. part.Lights], ColliderVertices = [.. part.ColliderVertices], ColliderIndices = [.. part.ColliderIndices], Dressing = DressingOf(part) }).ToArray();
        var infos = parts.Select(pair => new PartInfo(pair.Key, pair.Value.Entities.Count, pair.Value.Instances.Count, pair.Value.Lights.Count, CountsOf(pair.Value), pair.Value.ColliderIndices.Count / 3, pair.Value.MeshBytes, pair.Value.Min, pair.Value.Max, 0, 0)).ToArray();
        var meshes = data.SelectMany(part => part.Instances).Select(instance => instance.Mesh).Distinct().ToArray();
        var common = dressing == null ? null : new RegionDressing(Relative(dressing.FoliageAtlas), Relative(dressing.DecalAtlas), dressing.Materials, dressing.Gates.Count > 0 || dressing.Decals.Any(decal => decal.Gate != default));
        // A loaded scene has what its models bring first, then what its components say (SceneLoader.Load).
        var modelLights = scene.Lights.Count - SceneLoader.ReadLights(region).Count();
        var modelCameras = scene.Cameras.Count - region.Each<CameraComponent>().Count();
        var suns = scene.Lights.Take(modelLights).Where(light => light.Type == LightType.Directional).ToArray();
        (Vector3 Min, Vector3 Max)? lit = scene.Instances.Count == 0 ? null : ProbeBaker.ProbeBounds(scene);
        return (new RegionIndex("", [.. scene.Materials], textures, meshes, infos, common) { ModelSuns = suns, ModelCameras = [.. scene.Cameras.Take(modelCameras)], Lit = lit }, data);

        string Relative(string path) => Path.GetRelativePath(assetRoot, path).Replace('\\', '/');

        Part PartOf(CellId id)
        {
            if (!parts.TryGetValue(id, out var part))
                parts.Add(id, part = new Part());
            return part;
        }
    }

    private static void AddDressing(DressingData dressing, float cell, Func<CellId, Part> partOf)
    {
        var gates = new FoliageGate?[dressing.Cards.Count];
        foreach (var gate in dressing.Gates)
            Array.Fill(gates, gate, gate.First, gate.Count);
        for (var i = 0; i < gates.Length; i++)
        {
            var card = dressing.Cards[i];
            var part = partOf(CellId.Of(card.Position, cell));
            part.Cards.Add((card, gates[i]));
            var sphere = InstanceTemplates.Sphere(card);
            part.Include(new Vector3(sphere.X, sphere.Y, sphere.Z), sphere.W);
        }
        foreach (var decal in dressing.Decals)
        {
            var part = partOf(CellId.Of(decal.World.Translation, cell));
            part.Decals.Add(decal);
            var sphere = ClusterResources.DecalSphere(decal);
            part.Include(sphere.Center, sphere.Radius);
        }
    }

    // In the order of InstanceLayout.Build: small cull cells, and the cards of one entry, which share their anchor, stay together.
    private static PartDressing? DressingOf(Part part)
    {
        if (part.Cards.Count == 0 && part.Decals.Count == 0)
            return null;
        var cards = part.Cards.OrderBy(item => item.Card.Kind).ThenBy(item => MathF.Floor(item.Card.Position.X / GpuDrivenSettings.CellSize)).ThenBy(item => MathF.Floor(item.Card.Position.Z / GpuDrivenSettings.CellSize)).ToArray();
        var gates = new List<FoliageGate>();
        for (var i = 0; i < cards.Length; i++)
        {
            if (cards[i].Gate is { } gate && (i == 0 || cards[i - 1].Gate != gate))
                gates.Add(gate with { First = i });
        }
        return new PartDressing { Cards = [.. cards.Select(item => item.Card)], Gates = [.. gates], Decals = [.. part.Decals] };
    }

    private static DressingCounts CountsOf(Part part) => new(CountOf(part, InstanceKind.Flat), CountOf(part, InstanceKind.Card), CountOf(part, InstanceKind.Hang), part.Decals.Count);

    private static int CountOf(Part part, InstanceKind kind) => part.Cards.Count(item => item.Card.Kind == kind);

    private static void AddInstances(Scene scene, float cell, StreamCache cache, Func<CellId, Part> partOf)
    {
        var whole = new Dictionary<int, string>();
        for (var i = 0; i < scene.Instances.Count; i++)
        {
            var instance = scene.Instances[i];
            var mesh = scene.Meshes[instance.MeshIndex];
            if (mesh.Indices.Length == 0 || IsMovable(scene, i))
                continue;
            var (min, max) = WorldBounds(mesh.BoundsMin, mesh.BoundsMax, instance.World);
            var size = max - min;
            if (mesh.Lods.Count > 0 || size.X <= cell && size.Y <= cell && size.Z <= cell)
            {
                if (!whole.TryGetValue(instance.MeshIndex, out var key))
                    whole.Add(instance.MeshIndex, key = Save(mesh, cache));
                Add(partOf(CellId.Of((min + max) * 0.5f, cell)), key, mesh, instance);
                continue;
            }
            foreach (var (id, triangles) in TrianglesByCell(mesh, instance.World, cell))
            {
                var piece = Subset(mesh, triangles);
                Add(partOf(id), Save(piece, cache), piece, instance);
            }
        }
    }

    /// <summary>Things that move are not in the cells (<see cref="WorldObjects"/>).</summary>
    public static bool IsMovable(Scene scene, int instance) => instance < scene.PlacedInstances && scene.Source?.Find(scene.InstanceOwners[instance])?.Has<MovableComponent>() == true;

    private static void Add(Part part, string key, Mesh mesh, MeshInstance instance)
    {
        part.Instances.Add(new PartInstance(key, instance.MaterialIndex, instance.World, instance.BaseColor));
        var (min, max) = WorldBounds(mesh.CullMin, mesh.CullMax, instance.World);
        part.Include(min, max);
        if (part.Meshes.Add(key))
            part.MeshBytes += mesh.Levels().Sum(level => (long)level.Vertices.Length * sizeof(float) + (long)level.Indices.Length * sizeof(uint));
    }

    private static SortedDictionary<CellId, List<int>> TrianglesByCell(Mesh mesh, Matrix4x4 world, float cell)
    {
        var result = new SortedDictionary<CellId, List<int>>();
        for (var t = 0; t + 2 < mesh.Indices.Length; t += 3)
        {
            var middle = (Corner(mesh, t) + Corner(mesh, t + 1) + Corner(mesh, t + 2)) / 3f;
            var id = CellId.Of(Vector3.Transform(middle, world), cell);
            if (!result.TryGetValue(id, out var triangles))
                result.Add(id, triangles = []);
            triangles.Add(t);
        }
        return result;
    }

    private static Mesh Subset(Mesh mesh, List<int> triangles)
    {
        var vertices = new List<float>();
        var indices = new List<uint>(triangles.Count * 3);
        var renumbered = new Dictionary<uint, uint>();
        foreach (var triangle in triangles)
        {
            for (var corner = 0; corner < 3; corner++)
            {
                var old = mesh.Indices[triangle + corner];
                if (!renumbered.TryGetValue(old, out var index))
                {
                    renumbered.Add(old, index = (uint)renumbered.Count);
                    vertices.AddRange(mesh.Vertices.AsSpan((int)old * Mesh.FloatsPerVertex, Mesh.FloatsPerVertex));
                }
                indices.Add(index);
            }
        }
        return new Mesh(mesh.Name, [.. vertices], [.. indices]);
    }

    private static void AddColliders(ComposedScene region, Scene scene, float cell, TextWriter log, Func<CellId, Part> partOf)
    {
        var models = new Dictionary<string, Scene>(StringComparer.Ordinal);
        foreach (var (entity, collider) in region.Each<ColliderComponent>())
        {
            if (collider.Shape == ColliderShape.Box)
            {
                AddBoxCollider(entity, collider.Size, cell, partOf);
                continue;
            }
            if (!entity.Has<ModelComponent>())
                throw new FormatException($"{entity.Source.File.Path}: {entity.Id}: collider.shape = model needs a model on the same entity");
            var source = entity.Get<ModelComponent>().Source;
            if (!models.TryGetValue(source, out var model))
                models.Add(source, model = GltfLoader.Load(scene.ResolveAsset(source), log));
            AddModelCollider(entity, model, cell, partOf);
        }
    }

    private static void AddBoxCollider(ComposedEntity entity, Vector3 size, float cell, Func<CellId, Part> partOf)
    {
        if (MathF.Abs(entity.World.GetDeterminant() * size.X * size.Y * size.Z) < 1e-9f)
            throw new FormatException($"{entity.Source.File.Path}: {entity.Id}: a box collider needs a size in every direction");
        var corners = new Vector3[8];
        for (var i = 0; i < 8; i++)
            corners[i] = Vector3.Transform(new Vector3((i & 1) == 0 ? -0.5f : 0.5f, (i & 2) == 0 ? -0.5f : 0.5f, (i & 4) == 0 ? -0.5f : 0.5f) * size, entity.World);
        int[] indices = [.. _boxTriangles];
        // A mirrored box is inside out.
        if (entity.World.GetDeterminant() < 0f)
            Array.Reverse(indices);
        foreach (var id in CellsOf(entity, Lowest(corners), Highest(corners), cell))
            AddTriangles(partOf(id), corners, indices);
    }

    private static void AddModelCollider(ComposedEntity entity, Scene model, float cell, Func<CellId, Part> partOf)
    {
        foreach (var instance in model.Instances)
        {
            var mesh = model.Meshes[instance.MeshIndex];
            var world = instance.World * entity.World;
            var mirrored = world.GetDeterminant() < 0f;
            for (var t = 0; t + 2 < mesh.Indices.Length; t += 3)
            {
                var a = Vector3.Transform(Corner(mesh, t), world);
                var b = Vector3.Transform(Corner(mesh, mirrored ? t + 2 : t + 1), world);
                var c = Vector3.Transform(Corner(mesh, mirrored ? t + 1 : t + 2), world);
                // Jolt drops triangles without area, and a cell of nothing else could not be built.
                if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-12f)
                    continue;
                foreach (var id in CellsOf(entity, Lowest([a, b, c]), Highest([a, b, c]), cell))
                    AddTriangles(partOf(id), [a, b, c], [0, 1, 2]);
            }
        }
    }

    private static IEnumerable<CellId> CellsOf(ComposedEntity entity, Vector3 min, Vector3 max, float cell)
    {
        // Written so that a size that is not a number fails too.
        if (!(Vector3.Distance(min, max) <= LargestSolid))
            throw new FormatException($"{entity.Source.File.Path}: {entity.Id}: a solid is larger than {LargestSolid} m");
        return CellId.Overlapping(min, max, cell);
    }

    private static void AddTriangles(Part part, ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices)
    {
        var first = part.ColliderVertices.Count;
        part.ColliderVertices.AddRange(vertices);
        foreach (var index in indices)
            part.ColliderIndices.Add(first + index);
    }

    private static Vector3 Corner(Mesh mesh, int index)
    {
        var vertex = (int)mesh.Indices[index] * Mesh.FloatsPerVertex;
        return new Vector3(mesh.Vertices[vertex], mesh.Vertices[vertex + 1], mesh.Vertices[vertex + 2]);
    }

    private static (Vector3 Min, Vector3 Max) WorldBounds(Vector3 low, Vector3 high, Matrix4x4 world)
    {
        Span<Vector3> corners = stackalloc Vector3[8];
        for (var i = 0; i < 8; i++)
            corners[i] = Vector3.Transform(new Vector3((i & 1) == 0 ? low.X : high.X, (i & 2) == 0 ? low.Y : high.Y, (i & 4) == 0 ? low.Z : high.Z), world);
        return (Lowest(corners), Highest(corners));
    }

    private static Vector3 Lowest(ReadOnlySpan<Vector3> points)
    {
        var min = points[0];
        foreach (var point in points)
            min = Vector3.Min(min, point);
        return min;
    }

    private static Vector3 Highest(ReadOnlySpan<Vector3> points)
    {
        var max = points[0];
        foreach (var point in points)
            max = Vector3.Max(max, point);
        return max;
    }

    private static string Save(Mesh mesh, StreamCache cache)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Also what the file holds besides, so that its layout and its name change together.
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{mesh.CullMin} {mesh.CullMax} {string.Join(' ', mesh.Levels().Select(level => level.Indices.Length))}\n")));
        foreach (var level in mesh.Levels())
        {
            hash.AppendData(MemoryMarshal.AsBytes<float>(level.Vertices));
            hash.AppendData(MemoryMarshal.AsBytes<uint>(level.Indices));
        }
        var key = Name(hash.GetHashAndReset());
        cache.SaveMesh(key, mesh);
        return key;
    }

    private static string KeyOf(TextureImage texture)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{texture.Usage} {texture.Width} {texture.Height}\n")));
        hash.AppendData(texture.Mips[0]);
        return Name(hash.GetHashAndReset());
    }

    private static string Name(byte[] hash) => Convert.ToHexStringLower(hash.AsSpan(0, 16));
}

/// <summary>Content hashes of model files, read once each; from any thread.</summary>
public sealed class ModelHashes(string assetRoot)
{
    private readonly ConcurrentDictionary<string, byte[]> _hashes = new(StringComparer.Ordinal);

    /// <param name="source">Path of a model component, relative to the asset root.</param>
    public byte[] Of(string source) => _hashes.GetOrAdd(source, name =>
    {
        var path = Path.GetFullPath(Path.Combine(assetRoot, name));
        if (!File.Exists(path))
            throw new FileNotFoundException($"model '{name}' not found ({path})");
        return GltfLoader.ComputeSourceHash(path);
    });
}
