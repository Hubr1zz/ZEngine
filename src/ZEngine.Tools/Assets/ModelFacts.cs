using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZEngine.Tools.Assets;

/// <summary>One node with a mesh: its triangles and bounds in the space of the file. <paramref name="Level"/> is the number after <c>_LOD</c> in its name, -1 without one.</summary>
internal readonly record struct ModelPart(string Name, int Level, int Triangles, Vector3 Min, Vector3 Max);

/// <summary>An image inside the file; 0 by 0 when it is not a PNG or lies outside the file.</summary>
internal readonly record struct ModelImage(string Name, int Width, int Height, bool IsFile = false);

/// <summary>
/// A material as the finest level uses it. <paramref name="PixelsPerMeter"/> is the median over the surface, weighted by
/// area; null without a color texture of known size, and when most of the surface maps to single points of it (a palette ramp).
/// </summary>
internal readonly record struct ModelSurface(string Material, float? PixelsPerMeter);

/// <summary>
/// What <see cref="AssetCheck"/> needs of a <c>.glb</c>, read from its JSON and vertex data without decoding a texture
/// (the engine's loader builds every mip, which is far too slow for a check of all files).
/// </summary>
internal sealed partial record ModelFacts(IReadOnlyList<string> Materials, IReadOnlyList<ModelImage> Images, IReadOnlyList<ModelPart> Parts, IReadOnlyList<ModelSurface> Surfaces)
{
    private const uint Magic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const int Header = 20;
    private const int FloatComponent = 5126;
    private const int Triangles = 4;

    /// <summary>The same names as the engine's loader takes for levels of detail (<c>GltfLoader</c>).</summary>
    [GeneratedRegex(@"_LOD(?<level>\d{1,2})(\.\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LevelName();

    /// <summary>Reads a file; throws <see cref="FormatException"/> when it is not a binary glTF file this reader understands.</summary>
    public static ModelFacts Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < Header || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)) != JsonChunk)
            throw new FormatException("not a binary glTF file");
        try
        {
            var jsonLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
            using var document = JsonDocument.Parse(bytes.AsMemory(Header, jsonLength));
            return new Reader(bytes, Header + jsonLength + 8, document.RootElement, Path.GetDirectoryName(Path.GetFullPath(path))!).Read();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or IndexOutOfRangeException or KeyNotFoundException)
        {
            throw new FormatException($"cannot be read as glTF: {e.Message}");
        }
    }

    private static JsonElement[] Items(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) ? [.. value.EnumerateArray()] : [];

    private static int Number(JsonElement parent, string name, int fallback) => parent.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;

    private static string Text(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private sealed class Reader(byte[] bytes, int binStart, JsonElement root, string folder)
    {
        private static readonly byte[] _pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        /// <summary>Bytes of a PNG file up to the end of its width and height.</summary>
        private const int PngStart = 24;

        private readonly JsonElement[] _views = Items(root, "bufferViews");
        private readonly JsonElement[] _accessors = Items(root, "accessors");
        private readonly JsonElement[] _nodes = Items(root, "nodes");
        private readonly JsonElement[] _meshes = Items(root, "meshes");
        private readonly JsonElement[] _materials = Items(root, "materials");
        private readonly JsonElement[] _textures = Items(root, "textures");
        private readonly Dictionary<int, Surface> _surfaces = [];

        public ModelFacts Read()
        {
            var images = Items(root, "images").Select(ImageOf).ToArray();
            var parts = new List<ModelPart>();
            var worlds = WorldMatrices();
            for (var i = 0; i < _nodes.Length; i++)
            {
                if (_nodes[i].TryGetProperty("mesh", out var mesh))
                    parts.Add(PartOf(_nodes[i], _meshes[mesh.GetInt32()], worlds[i], images));
            }
            var surfaces = _surfaces.OrderBy(pair => pair.Key).Select(pair => new ModelSurface(MaterialName(pair.Key), pair.Value.PixelsPerMeter()));
            return new ModelFacts([.. _materials.Select(material => Text(material, "name"))], images, parts, [.. surfaces]);
        }

        private string MaterialName(int index) => index < 0 ? "" : Text(_materials[index], "name");

        /// <summary>An image inside the file, or one in a file of its own next to the model (tools/externalize-textures.ps1); of no size when it is no PNG or not there.</summary>
        private ModelImage ImageOf(JsonElement image)
        {
            var name = Text(image, "name");
            if (image.TryGetProperty("bufferView", out var viewIndex))
            {
                var start = binStart + Number(_views[viewIndex.GetInt32()], "byteOffset", 0);
                return start + PngStart > bytes.Length ? new ModelImage(name, 0, 0) : Sized(name, bytes.AsSpan(start, PngStart), false);
            }
            var uri = Text(image, "uri");
            if (uri.Length == 0 || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return new ModelImage(name, 0, 0);
            var file = Path.Combine(folder, Uri.UnescapeDataString(uri));
            if (!File.Exists(file))
                return new ModelImage(name, 0, 0, true);
            var head = new byte[PngStart];
            using var stream = File.OpenRead(file);
            return stream.ReadAtLeast(head, head.Length, false) < head.Length ? new ModelImage(name, 0, 0, true) : Sized(name, head, true);
        }

        private static ModelImage Sized(string name, ReadOnlySpan<byte> png, bool isFile)
        {
            if (!png[..8].SequenceEqual(_pngSignature))
                return new ModelImage(name, 0, 0, isFile);
            return new ModelImage(name, BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]), isFile);
        }

        /// <summary>The color image of a material, or one of no size.</summary>
        private ModelImage ColorImage(int material, ModelImage[] images)
        {
            if (material < 0 || !_materials[material].TryGetProperty("pbrMetallicRoughness", out var pbr) || !pbr.TryGetProperty("baseColorTexture", out var texture))
                return default;
            var source = Number(_textures[texture.GetProperty("index").GetInt32()], "source", -1);
            return source < 0 ? default : images[source];
        }

        private Matrix4x4[] WorldMatrices()
        {
            var parents = Enumerable.Repeat(-1, _nodes.Length).ToArray();
            for (var i = 0; i < _nodes.Length; i++)
            {
                foreach (var child in Items(_nodes[i], "children"))
                    parents[child.GetInt32()] = i;
            }
            var worlds = new Matrix4x4[_nodes.Length];
            var done = new bool[_nodes.Length];
            for (var i = 0; i < _nodes.Length; i++)
                World(i, parents, worlds, done, 0);
            return worlds;
        }

        private Matrix4x4 World(int index, int[] parents, Matrix4x4[] worlds, bool[] done, int depth)
        {
            if (done[index])
                return worlds[index];
            if (depth > _nodes.Length)
                throw new FormatException("the nodes form a loop");
            var local = Local(_nodes[index]);
            worlds[index] = parents[index] < 0 ? local : local * World(parents[index], parents, worlds, done, depth + 1);
            done[index] = true;
            return worlds[index];
        }

        private static Matrix4x4 Local(JsonElement node)
        {
            // glTF writes a matrix by columns for column vectors, which is the row order of the same matrix for row vectors.
            var m = Floats(node, "matrix");
            if (m.Length == 16)
                return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
            var t = Floats(node, "translation");
            var r = Floats(node, "rotation");
            var s = Floats(node, "scale");
            var result = s.Length == 3 ? Matrix4x4.CreateScale(s[0], s[1], s[2]) : Matrix4x4.Identity;
            if (r.Length == 4)
                result *= Matrix4x4.CreateFromQuaternion(new Quaternion(r[0], r[1], r[2], r[3]));
            if (t.Length == 3)
                result *= Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
            return result;
        }

        private static float[] Floats(JsonElement parent, string name) => [.. Items(parent, name).Select(value => value.GetSingle())];

        private ModelPart PartOf(JsonElement node, JsonElement mesh, Matrix4x4 world, ModelImage[] images)
        {
            var name = Text(node, "name");
            var match = LevelName().Match(name);
            var level = match.Success ? int.Parse(match.Groups["level"].ValueSpan, CultureInfo.InvariantCulture) : -1;
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var triangles = 0;
            foreach (var primitive in Items(mesh, "primitives"))
            {
                if (Number(primitive, "mode", Triangles) != Triangles || !primitive.TryGetProperty("attributes", out var attributes) || !attributes.TryGetProperty("POSITION", out var positionIndex))
                    continue;
                var positions = Vectors(positionIndex.GetInt32(), 3);
                if (positions == null)
                    continue;
                var points = new Vector3[positions.Length / 3];
                for (var i = 0; i < points.Length; i++)
                {
                    points[i] = Vector3.Transform(new Vector3(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]), world);
                    min = Vector3.Min(min, points[i]);
                    max = Vector3.Max(max, points[i]);
                }
                var indices = primitive.TryGetProperty("indices", out var indexAccessor) ? Indices(indexAccessor.GetInt32()) : [.. Enumerable.Range(0, points.Length)];
                triangles += indices.Length / 3;
                if (level > 0)
                    continue;
                var material = Number(primitive, "material", -1);
                var image = ColorImage(material, images);
                var uvs = attributes.TryGetProperty("TEXCOORD_0", out var uvIndex) ? Vectors(uvIndex.GetInt32(), 2) : null;
                if (!_surfaces.TryGetValue(material, out var surface))
                    _surfaces.Add(material, surface = new Surface());
                if (uvs != null && image.Width > 0)
                    surface.Add(points, uvs, indices, image);
            }
            return new ModelPart(name, level, triangles, min, max);
        }

        /// <summary>The floats of an accessor, <paramref name="width"/> per element; null when it holds something else.</summary>
        private float[]? Vectors(int index, int width)
        {
            var accessor = _accessors[index];
            if (Number(accessor, "componentType", 0) != FloatComponent || !accessor.TryGetProperty("bufferView", out var viewIndex))
                return null;
            var view = _views[viewIndex.GetInt32()];
            var stride = Number(view, "byteStride", width * sizeof(float));
            var start = binStart + Number(view, "byteOffset", 0) + Number(accessor, "byteOffset", 0);
            var result = new float[Number(accessor, "count", 0) * width];
            for (var i = 0; i < result.Length; i++)
                result[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start + i / width * stride + i % width * sizeof(float)));
            return result;
        }

        private int[] Indices(int index)
        {
            var accessor = _accessors[index];
            var size = Number(accessor, "componentType", 0) switch
            {
                5121 => 1,
                5123 => 2,
                5125 => 4,
                _ => throw new FormatException("indices are neither bytes, shorts nor ints"),
            };
            var view = _views[accessor.GetProperty("bufferView").GetInt32()];
            var start = binStart + Number(view, "byteOffset", 0) + Number(accessor, "byteOffset", 0);
            var result = new int[Number(accessor, "count", 0)];
            for (var i = 0; i < result.Length; i++)
            {
                var at = bytes.AsSpan(start + i * size);
                result[i] = size switch
                {
                    1 => at[0],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(at),
                    _ => (int)BinaryPrimitives.ReadUInt32LittleEndian(at),
                };
            }
            return result;
        }
    }

    /// <summary>The triangles of one material: how many texture pixels each has per meter, and how much area each covers.</summary>
    private sealed class Surface
    {
        /// <summary>Below one pixel per meter a triangle shows a single color of the texture.</summary>
        private const float FlatBelow = 1f;

        private readonly List<(float PixelsPerMeter, float Area)> _samples = [];
        private double _area;
        private double _flatArea;

        public void Add(Vector3[] points, float[] uvs, int[] indices, ModelImage image)
        {
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                var area = Vector3.Cross(points[b] - points[a], points[c] - points[a]).Length() / 2;
                if (area < 1e-10f)
                    continue;
                var u = new Vector2(uvs[b * 2] - uvs[a * 2], uvs[b * 2 + 1] - uvs[a * 2 + 1]);
                var v = new Vector2(uvs[c * 2] - uvs[a * 2], uvs[c * 2 + 1] - uvs[a * 2 + 1]);
                var pixels = MathF.Abs(u.X * v.Y - u.Y * v.X) / 2 * image.Width * image.Height;
                var density = MathF.Sqrt(pixels / area);
                if (density < FlatBelow)
                {
                    _flatArea += area;
                    continue;
                }
                _samples.Add((density, area));
                _area += area;
            }
        }

        public float? PixelsPerMeter()
        {
            if (_samples.Count == 0 || _flatArea > _area)
                return null;
            _samples.Sort((a, b) => a.PixelsPerMeter.CompareTo(b.PixelsPerMeter));
            var sum = 0.0;
            foreach (var (density, area) in _samples)
            {
                sum += area;
                if (sum >= _area / 2)
                    return density;
            }
            return _samples[^1].PixelsPerMeter;
        }
    }
}
