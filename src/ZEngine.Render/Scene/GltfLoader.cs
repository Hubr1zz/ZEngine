using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SharpGLTF.Schema2;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Loads a .glb/.gltf (SharpGLTF.Schema2) into a <see cref="Scene"/>: triangle meshes (POSITION, NORMAL or flat normals,
/// TEXCOORD_0, TANGENT or generated, COLOR_0, _CAVITY), one <see cref="Material"/> per glTF material with its baseColor / normal /
/// occlusion textures (decoded with StbImageSharp, CPU mips), KHR_lights_punctual lights and all cameras. Nodes named
/// X_LOD0, X_LOD1, .. are one object with levels of detail (<see cref="Mesh.Lods"/>).
/// glTF is right-handed Y-up like the engine, so node world matrices are used as-is.
/// </summary>
public static partial class GltfLoader
{
    public static Scene Load(string path, TextWriter log)
    {
        Span<byte> start = stackalloc byte[32];
        using (var file = File.OpenRead(path))
            RejectLfsPointer(path, start[..file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)]);
        var model = ModelRoot.Load(path);
        var scene = new Scene(System.IO.Path.GetFileNameWithoutExtension(path)) { SourcePath = System.IO.Path.GetFullPath(path), SourceHash = ComputeSourceHash(path) };
        var context = new LoadContext(scene, log);
        var root = model.DefaultScene ?? model.LogicalScenes.FirstOrDefault();
        if (root == null)
            throw new InvalidDataException($"{path}: no scene");
        var skipped = 0;
        Node[] nodes = [.. Traverse(root.VisualChildren)];
        var levels = FindLevels(context, nodes);
        foreach (var node in nodes)
        {
            var world = node.WorldMatrix;
            if (node.Mesh != null && levels.GetValueOrDefault(node.LogicalIndex, []) is { } coarser)
                skipped += AddMesh(context, node.Mesh, coarser, world);
            if (node.PunctualLight != null)
                scene.Lights.Add(ToLight(node, node.PunctualLight, world, scene.Lights.Count));
            if (node.Camera != null)
                scene.Cameras.Add(new NamedCamera(node.Name ?? node.Camera.Name ?? $"camera{scene.Cameras.Count}", ToCameraPose(world)));
        }
        if (skipped > 0)
            log.WriteLine($"gltf: skipped {skipped} non-triangle primitive(s)");
        if (context.SkippedVolumes > 0)
            log.WriteLine($"gltf: {context.SkippedVolumes} volume-material primitive(s) not drawn (the engine's froxel fog stands in)");
        if (scene.Lights.Count > Scene.MaxLights)
            log.WriteLine($"gltf: {scene.Lights.Count} lights, only the first {Scene.MaxLights} are used");
        var cameras = "auto";
        if (scene.Cameras.Count > 0)
            cameras = string.Join(", ", scene.Cameras.Select((camera, index) => $"{index}:{camera.Name}"));
        log.WriteLine($"gltf: {path}: {scene.Meshes.Count} meshes, {scene.Instances.Count} instances, {scene.Materials.Count} materials, {scene.Textures.Count} textures, {scene.Lights.Count} lights, cameras=[{cameras}]");
        return scene;
    }

    /// <summary>
    /// SHA-256 of a .glb/.gltf file followed, in file order, by every external buffer and image URI it references with that
    /// file's bytes (resolved relative to the scene file; data: URIs skipped; a missing file contributes its URI only).
    /// </summary>
    public static byte[] ComputeSourceHash(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(bytes);
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        foreach (var uri in ExternalUris(JsonChunk(bytes)))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(uri + "\n"));
            var file = System.IO.Path.Combine(directory, Uri.UnescapeDataString(uri));
            if (File.Exists(file))
                hash.AppendData(File.ReadAllBytes(file));
        }
        return hash.GetHashAndReset();
    }

    /// <summary>The external buffers and images a .glb/.gltf file names, as paths relative to its folder; data: URIs left out.</summary>
    public static IReadOnlyList<string> ExternalFiles(string path)
    {
        var bytes = File.ReadAllBytes(path);
        RejectLfsPointer(path, bytes);
        try
        {
            return [.. ExternalUris(JsonChunk(bytes)).Select(Uri.UnescapeDataString)];
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new FormatException($"{path}: not a glTF file ({e.Message})", e);
        }
    }

    /// <summary>A checkout without the Git LFS files has a short pointer text in place of each model; says so instead of a parse error.</summary>
    private static void RejectLfsPointer(string path, ReadOnlySpan<byte> start)
    {
        if (start.StartsWith("version https://git-lfs"u8))
            throw new FormatException($"{path}: this is a Git LFS pointer, not the model itself; run 'git lfs pull' in the checkout");
    }

    /// <summary>The JSON of a glTF file: chunk 0 of a .glb, else the whole file without a UTF-8 byte order mark.</summary>
    private static ReadOnlyMemory<byte> JsonChunk(byte[] bytes)
    {
        const uint glbMagic = 0x46546C67;
        const uint jsonChunk = 0x4E4F534A;
        if (bytes.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == glbMagic && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)) == jsonChunk)
            return bytes.AsMemory(20, (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)), (uint)(bytes.Length - 20)));
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            return bytes.AsMemory(3);
        return bytes;
    }

    /// <summary>buffers[].uri then images[].uri, data: URIs left out.</summary>
    private static List<string> ExternalUris(ReadOnlyMemory<byte> json)
    {
        var uris = new List<string>();
        if (JsonNode.Parse(json.Span) is not JsonObject root)
            return uris;
        foreach (var section in (string[])["buffers", "images"])
        {
            if (root[section] is not JsonArray items)
                continue;
            foreach (var item in items)
            {
                if (item is JsonObject entry && entry["uri"] is JsonValue value && value.TryGetValue<string>(out var uri) && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    uris.Add(uri);
            }
        }
        return uris;
    }

    /// <summary>Per-load caches and one-time warnings.</summary>
    private sealed class LoadContext(Scene scene, TextWriter log)
    {
        public Scene Scene { get; } = scene;

        public Dictionary<int, int> Materials { get; } = [];

        /// <summary>Scene material indices of volume (fog) materials: their boxes are not drawn at all.</summary>
        public HashSet<int> VolumeMaterials { get; } = [];

        public int SkippedVolumes { get; set; }

        /// <summary>By glTF mesh and primitive, followed by the meshes of the coarser levels.</summary>
        public Dictionary<string, int> Meshes { get; } = new(StringComparer.Ordinal);

        public Dictionary<(int Image, TextureUsage Usage), int> Textures { get; } = [];

        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

        public void Log(string message) => log.WriteLine(message);

        public void WarnOnce(string key, string message)
        {
            if (_warned.Add(key))
                log.WriteLine($"gltf: warning: {message}");
        }
    }

    private static IEnumerable<Node> Traverse(IEnumerable<Node> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Traverse(node.VisualChildren))
                yield return child;
        }
    }

    [GeneratedRegex(@"^(?<name>.+)_LOD(?<level>\d{1,2})(?<copy>\.\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LevelName();

    /// <summary>
    /// The nodes that are levels of detail of one object (siblings X_LOD0, X_LOD1, ..; Blender may add .001 to a copy), by
    /// node index: the finest with the meshes of the others, the others with null (they are not objects of their own). Of an
    /// incomplete or inconsistent chain only the finest is kept, so that the levels never stand inside each other.
    /// </summary>
    private static Dictionary<int, SharpGLTF.Schema2.Mesh[]?> FindLevels(LoadContext context, Node[] nodes)
    {
        var result = new Dictionary<int, SharpGLTF.Schema2.Mesh[]?>();
        var named = nodes.Where(node => node.Mesh != null).Select(node => (Node: node, Match: LevelName().Match(node.Name ?? ""))).Where(item => item.Match.Success);
        foreach (var group in named.GroupBy(item => (item.Node.VisualParent?.LogicalIndex, item.Match.Groups["name"].Value.ToUpperInvariant(), item.Match.Groups["copy"].Value)))
        {
            var chain = group.Select(item => (item.Node, Level: int.Parse(item.Match.Groups["level"].ValueSpan, CultureInfo.InvariantCulture))).OrderBy(item => item.Level).ToArray();
            var finest = chain[0].Node;
            var problem = ProblemOf(chain);
            foreach (var (node, _) in chain)
                result[node.LogicalIndex] = null;
            result[finest.LogicalIndex] = [];
            if (problem != null)
            {
                context.Log($"gltf: warning: levels of detail of '{finest.Name}': {problem}; only '{finest.Name}' is drawn");
                continue;
            }
            if (chain.Length > Mesh.MaxLevels)
                context.Log($"gltf: warning: '{finest.Name}' has {chain.Length} levels of detail, only the first {Mesh.MaxLevels} are used");
            result[finest.LogicalIndex] = [.. chain.Take(Mesh.MaxLevels).Skip(1).Select(item => item.Node.Mesh)];
        }
        return result;
    }

    private static string? ProblemOf((Node Node, int Level)[] chain)
    {
        for (var i = 0; i < chain.Length; i++)
        {
            if (chain[i].Level != i)
                return $"the levels are {string.Join(", ", chain.Select(item => item.Level))} instead of 0, 1, ..";
            if (!IsNear(chain[i].Node.WorldMatrix, chain[0].Node.WorldMatrix))
                return $"'{chain[i].Node.Name}' has another transform";
        }
        return null;
    }

    private static bool IsNear(Matrix4x4 a, Matrix4x4 b)
    {
        for (var i = 0; i < 16; i++)
        {
            if (MathF.Abs(a[i / 4, i % 4] - b[i / 4, i % 4]) > 1e-3f * MathF.Max(1f, MathF.Abs(b[i / 4, i % 4])))
                return false;
        }
        return true;
    }

    /// <param name="coarser">The meshes of levels 1, 2, ..: their primitives belong to those of <paramref name="mesh"/> with the same material.</param>
    private static int AddMesh(LoadContext context, SharpGLTF.Schema2.Mesh mesh, SharpGLTF.Schema2.Mesh[] coarser, Matrix4x4 world)
    {
        var scene = context.Scene;
        var skipped = mesh.Primitives.Count(primitive => primitive.DrawPrimitiveType != PrimitiveType.TRIANGLES);
        var parts = PartsOf(mesh);
        var levels = coarser.Select(PartsOf).ToArray();
        if (levels.SelectMany(level => level.Keys).FirstOrDefault(key => !parts.ContainsKey(key)) is { Name: not null } extra)
        {
            context.Log($"gltf: warning: levels of detail of '{mesh.Name}': a coarser level has more parts with material '{extra.Name}' than the finest; only the finest is drawn");
            levels = [];
        }
        var added = new List<int>();
        foreach (var (part, primitive) in parts)
        {
            var materialIndex = ResolveMaterial(context, primitive.Material);
            if (context.VolumeMaterials.Contains(materialIndex))
            {
                context.SkippedVolumes++;
                continue;
            }
            var key = $"{mesh.LogicalIndex}.{primitive.LogicalIndex}";
            if (levels.Length > 0)
                key += $"|{string.Join('|', coarser.Select(level => level.LogicalIndex))}";
            if (!context.Meshes.TryGetValue(key, out var meshIndex))
            {
                meshIndex = scene.Meshes.Count;
                var name = $"{mesh.Name ?? "mesh"}#{mesh.LogicalIndex}.{primitive.LogicalIndex}";
                var built = BuildMesh(name, primitive);
                if (levels.Length > 0)
                    built.SetLods([.. levels.Select((level, i) => level.TryGetValue(part, out var lod) ? BuildMesh($"{name} level {i + 1}", lod) : new Mesh($"{name} level {i + 1}", [], []))], built.BoundsMin, built.BoundsMax);
                scene.Meshes.Add(built);
                context.Meshes[key] = meshIndex;
                added.Add(meshIndex);
            }
            var baseColor = primitive.Material?.FindChannel("BaseColor")?.Color ?? Vector4.One;
            scene.Instances.Add(new MeshInstance(meshIndex, world, baseColor, materialIndex));
        }
        if (levels.Length > 0)
            ShareCullBox([.. added.Select(index => scene.Meshes[index])]);
        return skipped;
    }

    /// <summary>The triangle primitives of a mesh by material, counted when several have the same.</summary>
    private static Dictionary<(string Name, int Material, int Number), MeshPrimitive> PartsOf(SharpGLTF.Schema2.Mesh mesh)
    {
        var parts = new Dictionary<(string Name, int Material, int Number), MeshPrimitive>();
        foreach (var primitive in mesh.Primitives)
        {
            if (primitive.DrawPrimitiveType != PrimitiveType.TRIANGLES)
                continue;
            var material = primitive.Material?.LogicalIndex ?? -1;
            parts.Add((primitive.Material?.Name ?? "", material, parts.Keys.Count(key => key.Material == material)), primitive);
        }
        return parts;
    }

    /// <summary>One box around all parts and levels, so that they switch together.</summary>
    private static void ShareCullBox(Mesh[] parts)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var level in parts.SelectMany(part => part.Levels()).Where(level => level.VertexCount > 0))
        {
            min = Vector3.Min(min, level.BoundsMin);
            max = Vector3.Max(max, level.BoundsMax);
        }
        foreach (var part in parts)
            part.SetLods(part.Lods, min, max);
    }

    private static int ResolveMaterial(LoadContext context, SharpGLTF.Schema2.Material? material)
    {
        var scene = context.Scene;
        if (material == null)
            return scene.DefaultMaterialIndex();
        if (context.Materials.TryGetValue(material.LogicalIndex, out var index))
            return index;
        var baseChannel = material.FindChannel("BaseColor");
        var baseColor = baseChannel?.Color ?? Vector4.One;
        var baseTexture = LoadTexture(context, baseChannel, TextureUsage.Color);
        var normalChannel = material.FindChannel("Normal");
        var occlusionChannel = material.FindChannel("Occlusion");
        var metallicChannel = material.FindChannel("MetallicRoughness");
        var emissiveChannel = material.FindChannel("Emissive");
        // Emissive (unlit) only for untextured emissive factors; emissive textures (e.g. small lit details) are ignored.
        var emissive = emissiveChannel?.Color ?? Vector4.Zero;
        var hasEmissiveFactor = emissive.X > 0f || emissive.Y > 0f || emissive.Z > 0f;
        var isEmissive = hasEmissiveFactor && emissiveChannel?.Texture == null;
        if (hasEmissiveFactor && !isEmissive)
            context.WarnOnce("emissive-texture", "emissive textures are ignored (material stays lit)");

        // D21: avg_color must be written into the material text; until the import pipeline exists it is computed here
        // as linear average of the base color texture (1x1 mip) x baseColorFactor.
        // A material with no pbrMetallicRoughness, emission, normal or occlusion data carries no surface at all; Blender
        // exports volume (fog) materials like that. Such boxes enclose whole areas, so they must not cast shadows.
        var isVolume = baseChannel == null && !hasEmissiveFactor && normalChannel?.Texture == null && occlusionChannel?.Texture == null;
        if (isVolume)
            context.Log($"gltf: material '{material.Name}' has no surface data (volume material?): its meshes are not drawn");
        var average = new Vector3(baseColor.X, baseColor.Y, baseColor.Z);
        if (baseTexture >= 0)
        {
            var textureAverage = scene.Textures[baseTexture].AverageLinear;
            average *= new Vector3(textureAverage.X, textureAverage.Y, textureAverage.Z);
        }
        scene.Materials.Add(new Material(material.Name ?? $"material{material.LogicalIndex}", 0, 0f, average, isEmissive)
        {
            BaseColorTexture = baseTexture,
            NormalTexture = LoadTexture(context, normalChannel, TextureUsage.Normal),
            OcclusionTexture = LoadTexture(context, occlusionChannel, TextureUsage.Data),
            MetallicRoughnessTexture = LoadTexture(context, metallicChannel, TextureUsage.Data),
            NormalScale = Factor(normalChannel, "NormalScale", 1f),
            OcclusionStrength = Factor(occlusionChannel, "OcclusionStrength", 1f),
            CastsShadows = !isVolume,
            DoubleSided = material.DoubleSided,
        });
        index = scene.Materials.Count - 1;
        context.Materials[material.LogicalIndex] = index;
        if (isVolume)
            context.VolumeMaterials.Add(index);
        return index;
    }

    private static float Factor(MaterialChannel? channel, string name, float fallback)
    {
        if (channel is not { } value || value.Texture == null)
            return fallback;
        foreach (var parameter in value.Parameters)
        {
            if (parameter.Name == name)
                return value.GetFactor(name);
        }
        return fallback;
    }

    /// <summary>Decodes the channel's image once per (image, usage); -1 when the channel has no texture.</summary>
    private static int LoadTexture(LoadContext context, MaterialChannel? channel, TextureUsage usage)
    {
        if (channel is not { } value || value.Texture?.PrimaryImage is not { } image)
            return -1;
        if (value.TextureCoordinate != 0)
            context.WarnOnce("texcoord", $"texCoord {value.TextureCoordinate} is not supported, TEXCOORD_0 is used");
        if (value.TextureTransform != null)
            context.WarnOnce("texture-transform", "KHR_texture_transform is ignored");
        var key = (image.LogicalIndex, usage);
        if (context.Textures.TryGetValue(key, out var index))
            return index;
        var name = image.Name ?? $"image{image.LogicalIndex}";
        var texture = TextureImage.Decode(name, image.Content.Content.Span, usage);
        context.Scene.Textures.Add(texture);
        index = context.Scene.Textures.Count - 1;
        context.Textures[key] = index;
        return index;
    }

    private static Mesh BuildMesh(string name, MeshPrimitive primitive)
    {
        var positions = primitive.GetVertexAccessor("POSITION")?.AsVector3Array() ?? throw new InvalidDataException($"{name}: no POSITION");
        IList<Vector3>? normals = primitive.GetVertexAccessor("NORMAL")?.AsVector3Array();
        IList<Vector2>? uvs = primitive.GetVertexAccessor("TEXCOORD_0")?.AsVector2Array();
        IList<Vector4>? tangents = primitive.GetVertexAccessor("TANGENT")?.AsVector4Array();
        IList<Vector4>? colors = primitive.GetVertexAccessor("COLOR_0")?.AsColorArray(1f);
        IList<float>? cavity = primitive.GetVertexAccessor("_CAVITY")?.AsScalarArray();
        uint[] indices;
        if (primitive.IndexAccessor != null)
            indices = primitive.GetIndices().ToArray();
        else
            indices = Enumerable.Range(0, positions.Count).Select(i => (uint)i).ToArray();
        if (normals != null)
            return Mesh.Create(name, positions, normals, uvs, tangents, colors, indices, cavity);

        // No NORMAL attribute: un-weld triangles and use the face normal (glTF tangents require normals, so drop them).
        var triangleCount = indices.Length / 3;
        var flatPositions = new Vector3[triangleCount * 3];
        var flatNormals = new Vector3[triangleCount * 3];
        var flatUvs = uvs == null ? null : new Vector2[triangleCount * 3];
        var flatColors = colors == null ? null : new Vector4[triangleCount * 3];
        var flatCavity = cavity == null ? null : new float[triangleCount * 3];
        var flatIndices = new uint[triangleCount * 3];
        for (var t = 0; t < triangleCount; t++)
        {
            var a = positions[(int)indices[t * 3]];
            var b = positions[(int)indices[t * 3 + 1]];
            var c = positions[(int)indices[t * 3 + 2]];
            var normal = Vector3.Cross(b - a, c - a);
            normal = normal.LengthSquared() > 0f ? Vector3.Normalize(normal) : Vector3.UnitY;
            for (var corner = 0; corner < 3; corner++)
            {
                var source = (int)indices[t * 3 + corner];
                var vertex = t * 3 + corner;
                flatPositions[vertex] = positions[source];
                flatNormals[vertex] = normal;
                if (flatUvs != null)
                    flatUvs[vertex] = uvs![source];
                if (flatColors != null)
                    flatColors[vertex] = colors![source];
                if (flatCavity != null)
                    flatCavity[vertex] = cavity![source];
                flatIndices[vertex] = (uint)vertex;
            }
        }
        return Mesh.Create(name, flatPositions, flatNormals, flatUvs, null, flatColors, flatIndices, flatCavity);
    }
    private static Light ToLight(Node node, PunctualLight light, Matrix4x4 world, int index)
    {
        var type = light.LightType switch
        {
            PunctualLightType.Directional => LightType.Directional,
            PunctualLightType.Spot => LightType.Spot,
            _ => LightType.Point,
        };
        var position = world.Translation;
        var direction = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, world));
        var inner = 0f;
        var outer = 0f;
        if (type == LightType.Spot)
        {
            inner = light.InnerConeAngle;
            outer = light.OuterConeAngle;
        }
        var name = light.Name ?? node.Name ?? $"light{index}";
        return new Light(type, position, direction, light.Color, light.Intensity, light.Range, inner, outer)
        {
            Name = name,
            VolIntensity = MathF.Max(ExtraFloat(light, node, "vol_intensity", 1f), 0f),
            VolRange = MathF.Max(ExtraFloat(light, node, "vol_range", 0f), 0f),
        };
    }

    /// <summary>Number <paramref name="key"/> from the light's extras, else the node's extras, else <paramref name="fallback"/>.</summary>
    private static float ExtraFloat(PunctualLight light, Node node, string key, float fallback)
    {
        if (TryExtraFloat(light.Extras, key, out var value))
            return value;
        if (TryExtraFloat(node.Extras, key, out value))
            return value;
        return fallback;
    }

    private static bool TryExtraFloat(JsonNode? extras, string key, out float value)
    {
        value = 0f;
        if (extras is not JsonObject obj || obj[key] is not JsonValue number || !number.TryGetValue<double>(out var parsed))
            return false;
        value = (float)parsed;
        return true;
    }

    private static CameraPose ToCameraPose(Matrix4x4 world)
    {
        var forward = Vector3.TransformNormal(-Vector3.UnitZ, world);
        var (yaw, pitch) = MathUtil.YawPitchFromForward(forward);
        return new CameraPose(world.Translation, yaw, pitch);
    }
}
