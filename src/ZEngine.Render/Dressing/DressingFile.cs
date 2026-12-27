using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Render;

/*
 * ZEngine scene dressing (.dressing): foliage cards (D20 hanging / growing atmosphere objects) and projected decals
 * (D21 secondary rows). Next to the scene file with the same base name (a2_shaft.glb -> a2_shaft.dressing). Shared text
 * rules of docs/模拟状态与回放格式.md §1 (one `key = value` per line, ordinal key order, LF, strict reading: unknown or
 * missing keys are errors). Coordinates are glTF world space (Y up), meters.
 *
 *   dressing.tiles = <path>                  atlas tile index (atlas.tiles, written by testbed/dressing/gen_atlas.py)
 *   dressing.foliage_atlas = <path>          linear RGBA: R luminance, G secondary-row mask, A coverage
 *   dressing.decal_atlas = <path>            linear RGBA: R intensity mask, G core mask
 *                                            (paths relative to the .dressing file)
 *   material.<name>.row = <row>              primary palette row of the cards
 *   material.<name>.row2 = none|<row>        secondary row painted where atlas G = 1 (stems, roots, dry leaves)
 *   material.<name>.row2_weight = 0..1       weight of row2 at G = 1
 *   material.<name>.alpha_cutoff = 0..1      alpha test threshold (dithered by the TAA frame noise)
 *   material.<name>.wrap = >= 0              wrap lighting: N·L -> (N·L + wrap) / (1 + wrap)
 *   material.<name>.wind = >= 0              multiplier of wind.strength
 *   material.<name>.transmission = 0..4      light through the cards (transmission.wgsl), as in .materials files; where
 *                                            atlas G = 1 (stems, roots) none gets through. Optional (0), like the next two:
 *   material.<name>.transmission_row = none|<row>    palette row that colors it
 *   material.<name>.transmission_depth = 0..1        thickest body it gets through, m (0.02)
 *   material.<name>.avg_color = RRGGBB       sRGB of the atlas mid value (受光位置 texture-luma reference)
 *   foliage.<group>.<id> = <kind> <material> <tile> <px py pz> <ax ay az> <nx ny nz> <width> <height> <bend> <lum>
 *       kind card  : upright quad, bottom centre at p, grows along a, faces n; tip leans along n by bend x height
 *       kind cross : three cards at 60° around a (ferns, bushes, weeds)
 *       kind hang  : 8-segment strip hanging from p along a (a points down), faces n, arcs along n by bend x height
 *       kind flat  : quad lying on a surface with normal n, tile up along a (litter, wall ivy), no wind
 *       lum        : luminance multiplier of the tile (per-instance variation)
 *   decal.<group>.<id> = <tile> <px py pz> <nx ny nz> <ux uy uz> <width> <height> <depth> <wr wg wb wa> <cr cg cb ca>
 *       box centred on p, local +Z = n (surface normal, projection axis), tile up = u; gbuffer.decal channels
 *       (r, g, b, a) = w x atlas R + c x atlas G (blend max). Channel meaning: params decal.row_r / row_g / row_b and
 *       decal.dark_strength.
 *   moisture.foliage.<group> = <lo> <hi>     optional density by the scene moisture field (MoistureData): share of the
 *   moisture.decal.<group> = <lo> <hi>       group kept = saturate((moisture - lo) / (hi - lo)) at each item; lo above hi
 *                                            = a group for dry places. Foliage: the item stays when a fixed pick from its
 *                                            key is below the share; decals: weights x share. The name covers the group
 *                                            itself and groups starting with it and '_' (moss covers moss_wall). Without
 *                                            moisture.* in the scene .params nothing is thinned.
 */

/// <summary>One atlas tile of <c>atlas.tiles</c>: rect in pixels, pivot (0..1, v down), suggested world size.</summary>
public readonly record struct AtlasTile(string Name, string Atlas, Vector4 Rect, Vector2 Pivot, Vector2 Size);

/// <summary>Counts of what <see cref="DressingFile.Apply"/> added to a scene.</summary>
public readonly record struct DressingStats(int Foliage, int Decals, int Materials, int Vertices);

/// <summary>
/// Reads <c>.dressing</c> files and adds their foliage (as GPU-driven instances, <see cref="Scene.DrawInstances"/>),
/// materials, atlases and decals to a scene.
/// </summary>
public static class DressingFile
{
    public const string Extension = ".dressing";

    /// <summary>Probability-preserving alpha mips use this cutoff (the typical card cutoff).</summary>
    private const float MipCoverageCutoff = 0.5f;

    private static readonly string[] MaterialFields = ["alpha_cutoff", "avg_color", "row", "row2", "row2_weight", "transmission", "transmission_depth", "transmission_row", "wind", "wrap"];

    public static string PathFor(string scenePath) => Path.ChangeExtension(scenePath, Extension);

    /// <summary>
    /// Applies the dressing of the scene: the file its <see cref="DressingComponent"/> names, or for a bare glTF file the
    /// .dressing file next to it. Returns its path, or null when there is none.
    /// </summary>
    public static string? ApplyIfPresent(Scene scene, string scenePath, Palette palette, TextWriter log)
    {
        var path = PathFor(scenePath);
        if (scene.Source != null)
            path = scene.Source.Single<DressingComponent>() is { } dressing ? scene.ResolveAsset(dressing.Component.Source) : "";
        if (!File.Exists(path))
            return null;
        var stats = Apply(scene, File.ReadAllText(path), path, palette);
        scene.NoteFixed();
        log.WriteLine($"dressing: {path} ({stats.Foliage} foliage cards in {stats.Materials} materials, {stats.Vertices} vertices, {stats.Decals} decals)");
        return path;
    }

    /// <summary>Strict parse and apply; throws <see cref="FormatException"/> naming <paramref name="source"/>.</summary>
    public static DressingStats Apply(Scene scene, string text, string source, Palette palette)
    {
        var data = Read(text, source);
        var firstMaterial = scene.Materials.Count;
        var firstCard = scene.DrawInstances.Count;
        var atlas = LoadAtlases(scene, data.FoliageAtlas, data.DecalAtlas);
        try
        {
            foreach (var material in data.Materials)
                scene.Materials.Add(material.Resolve(palette, atlas));
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
        foreach (var card in data.Cards)
            scene.DrawInstances.Add(card.ShiftMaterial(firstMaterial));
        foreach (var gate in data.Gates)
            scene.FoliageGates.Add(gate with { First = gate.First + firstCard });
        scene.Decals.AddRange(data.Decals);
        if (data.Bounds is { } added)
        {
            var bounds = scene.DrawInstanceBounds ?? added;
            scene.DrawInstanceBounds = (Vector3.Min(bounds.Min, added.Min), Vector3.Max(bounds.Max, added.Max));
        }
        return new DressingStats(data.Foliage, scene.Decals.Count, data.Materials.Count, data.Vertices);
    }

    /// <summary>Strict parse without a scene; of the atlases only their sizes are read. Throws <see cref="FormatException"/> naming <paramref name="source"/>.</summary>
    /// <param name="source">Path of the file; the paths in it are relative to its folder.</param>
    public static DressingData Read(string text, string source)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        try
        {
            return ReadParsed(new ParamReader(file), source);
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
    }

    /// <summary>Adds the foliage atlas to the textures of <paramref name="scene"/> and sets its decal atlas; returns the texture index of the foliage atlas.</summary>
    public static int LoadAtlases(Scene scene, string foliageAtlas, string decalAtlas)
    {
        var foliage = LoadAtlas(foliageAtlas, true);
        scene.DecalAtlas = LoadAtlas(decalAtlas, false);
        scene.Textures.Add(foliage);
        return scene.Textures.Count - 1;
    }

    /// <summary>
    /// SHA-256 of everything <see cref="Read"/> depends on: the file, its tile index and the sizes of its atlases, but not
    /// their pixels, so a repainted atlas derives nothing again.
    /// </summary>
    public static byte[] SourceHash(string path)
    {
        // Only the lines with the paths: parsing all of them takes longer than hashing. The others stay as blank lines for the line numbers of errors.
        var lines = File.ReadLines(path).Select(line => line.TrimStart().StartsWith("dressing.", StringComparison.Ordinal) ? line : "");
        if (!ParamFile.TryParse(string.Join('\n', lines), out var file, out var error))
            throw new FormatException($"{path}: {error}");
        try
        {
            var (tiles, foliageAtlas, decalAtlas) = ReadPaths(new ParamReader(file), path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(File.ReadAllBytes(path));
            hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"\n{TextureImage.ReadSize(foliageAtlas)} {TextureImage.ReadSize(decalAtlas)}\n")));
            hash.AppendData(File.ReadAllBytes(tiles));
            return hash.GetHashAndReset();
        }
        catch (FormatException e)
        {
            throw new FormatException($"{path}: {e.Message}", e);
        }
    }

    private static (string Tiles, string FoliageAtlas, string DecalAtlas) ReadPaths(ParamReader reader, string source)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(source)) ?? ".";
        return (Full("dressing.tiles"), Full("dressing.foliage_atlas"), Full("dressing.decal_atlas"));

        string Full(string key) => Path.GetFullPath(Path.Combine(folder, reader.GetString(key)));
    }

    private static DressingData ReadParsed(ParamReader reader, string source)
    {
        var (tilesPath, foliageAtlas, decalAtlas) = ReadPaths(reader, source);
        var tiles = LoadTiles(tilesPath);
        var foliageSize = TextureImage.ReadSize(foliageAtlas);
        var decalSize = TextureImage.ReadSize(decalAtlas);

        var materials = new List<DressingMaterial>();
        var builders = new Dictionary<string, FoliageMeshBuilder>(StringComparer.Ordinal);
        foreach (var name in Groups(reader.Keys, "material.", 1))
        {
            builders.Add(name, new FoliageMeshBuilder(materials.Count));
            materials.Add(ReadMaterial(reader, name));
        }

        var data = new DressingData { FoliageAtlas = foliageAtlas, DecalAtlas = decalAtlas, Materials = materials };
        var foliageGates = ReadGates(reader, "moisture.foliage.");
        var decalGates = ReadGates(reader, "moisture.decal.");
        foreach (var key in reader.Keys.Where(key => key.StartsWith("foliage.", StringComparison.Ordinal)))
        {
            var first = data.Cards.Count;
            var anchor = AddFoliage(key, reader.GetString(key), builders, tiles, foliageSize, data.Cards);
            if (FindGate(foliageGates, key) is { } gate)
                data.Gates.Add(new FoliageGate(first, data.Cards.Count - first, anchor, gate, (Fnv1a64.Hash(key) >> 40) / (float)(1 << 24)));
            data.Foliage++;
        }
        // Cards are GPU-driven instances (S5); the baked per-material meshes are only built for the scene bounds (the
        // instanced vertex shader reproduces the same vertices) and the vertex count of the log line.
        foreach (var (name, builder) in builders)
        {
            if (builder.IsEmpty)
                continue;
            var mesh = builder.Build($"dressing.{name}");
            data.Vertices += mesh.VertexCount;
            var bounds = data.Bounds ?? (mesh.BoundsMin, mesh.BoundsMax);
            data.Bounds = (Vector3.Min(bounds.Min, mesh.BoundsMin), Vector3.Max(bounds.Max, mesh.BoundsMax));
        }

        foreach (var key in reader.Keys.Where(key => key.StartsWith("decal.", StringComparison.Ordinal)))
            data.Decals.Add(ReadDecal(key, reader.GetString(key), tiles, decalSize) with { Gate = FindGate(decalGates, key) ?? default });
        reader.EnsureAllRead();
        return data;
    }

    /// <summary>Distinct key segments after <paramref name="prefix"/> (the next <paramref name="segments"/> segments).</summary>
    private static IEnumerable<string> Groups(IEnumerable<string> keys, string prefix, int segments)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var parts = key[prefix.Length..].Split('.');
            if (parts.Length > segments)
                names.Add(string.Join('.', parts.Take(segments)));
        }
        return names;
    }

    /// <summary>Gates <c>prefix&lt;group&gt; = lo hi</c> by group name.</summary>
    private static Dictionary<string, Vector2> ReadGates(ParamReader reader, string prefix)
    {
        var gates = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        foreach (var key in reader.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var range = ParseFloats(reader.GetString(key).Split(' ', StringSplitOptions.RemoveEmptyEntries), key);
            if (range.Length != 2 || range[0] == range[1])
                throw new FormatException($"'{key}': expected two different numbers (lo hi)");
            gates.Add(key[prefix.Length..], new Vector2(range[0], range[1]));
        }
        return gates;
    }

    /// <summary>Gate of the group of <paramref name="key"/> (kind.group.id): the longest gate name equal to the group or followed by '_' in it.</summary>
    private static Vector2? FindGate(Dictionary<string, Vector2> gates, string key)
    {
        if (gates.Count == 0)
            return null;
        var group = key.Split('.')[1];
        Vector2? best = null;
        var length = -1;
        foreach (var (name, range) in gates)
        {
            if (name.Length <= length || !group.StartsWith(name, StringComparison.Ordinal))
                continue;
            if (group.Length != name.Length && group[name.Length] != '_')
                continue;
            best = range;
            length = name.Length;
        }
        return best;
    }

    private static DressingMaterial ReadMaterial(ParamReader reader, string name)
    {
        var prefix = $"material.{name}.";
        foreach (var key in reader.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (!MaterialFields.Contains(key[prefix.Length..]))
                throw new FormatException($"unknown key '{key}'");
        }
        var row2Weight = Math.Clamp(reader.GetFloat(prefix + "row2_weight"), 0f, 1f);
        var average = OkLab.SrgbToLinear(PaletteFile.ReadColor(reader, prefix + "avg_color"));
        var alphaCutoff = Math.Clamp(reader.GetFloat(prefix + "alpha_cutoff"), 0.01f, 0.99f);
        var wrap = MathF.Max(reader.GetFloat(prefix + "wrap"), 0f);
        var wind = MathF.Max(reader.GetFloat(prefix + "wind"), 0f);
        var (transmission, transmissionRow, transmissionDepth) = MaterialsFile.ReadTransmission(reader, prefix);
        return new DressingMaterial(name, reader.GetString(prefix + "row"), reader.GetString(prefix + "row2"), row2Weight, average, alphaCutoff, wrap, wind) { Transmission = transmission, TransmissionRow = transmissionRow, TransmissionDepth = transmissionDepth };
    }

    /// <summary>Adds the instances of one foliage entry; returns its anchor.</summary>
    private static Vector3 AddFoliage(string key, string value, Dictionary<string, FoliageMeshBuilder> builders, Dictionary<string, AtlasTile> tiles, (int Width, int Height) atlas, List<GpuDrawInstance> instances)
    {
        var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 16)
            throw new FormatException($"'{key}': expected 16 fields (kind material tile p a n width height bend lum), got {fields.Length}");
        if (!builders.TryGetValue(fields[1], out var builder))
            throw new FormatException($"'{key}': unknown material '{fields[1]}'");
        var tile = FindTile(tiles, fields[2], "foliage", key);
        var numbers = ParseFloats(fields.AsSpan(3), key);
        RequirePositive(key, numbers[9], numbers[10]);
        var card = new FoliageCard(
            new Vector3(numbers[0], numbers[1], numbers[2]),
            Normalize(new Vector3(numbers[3], numbers[4], numbers[5]), key),
            Normalize(new Vector3(numbers[6], numbers[7], numbers[8]), key),
            numbers[9], numbers[10], numbers[11], numbers[12],
            UvRect(tile, atlas));
        var material = builder.MaterialIndex;
        switch (fields[0])
        {
            case "card":
                builder.AddCard(card);
                FoliageInstances.AddCard(instances, card, material);
                break;
            case "cross":
                builder.AddCross(card);
                FoliageInstances.AddCross(instances, card, material);
                break;
            case "hang":
                builder.AddHang(card);
                FoliageInstances.AddHang(instances, card, material);
                break;
            case "flat":
                builder.AddFlat(card);
                FoliageInstances.AddFlat(instances, card, material);
                break;
            default:
                throw new FormatException($"'{key}': unknown foliage kind '{fields[0]}' (card, cross, hang, flat)");
        }
        return card.Position;
    }

    private static Decal ReadDecal(string key, string value, Dictionary<string, AtlasTile> tiles, (int Width, int Height) atlas)
    {
        var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 21)
            throw new FormatException($"'{key}': expected 21 fields (tile p n u width height depth w c), got {fields.Length}");
        var tile = FindTile(tiles, fields[0], "decal", key);
        var v = ParseFloats(fields.AsSpan(1), key);
        RequirePositive(key, v[9], v[10], v[11]);
        var position = new Vector3(v[0], v[1], v[2]);
        var z = Normalize(new Vector3(v[3], v[4], v[5]), key);
        var up = new Vector3(v[6], v[7], v[8]);
        var y = up - z * Vector3.Dot(up, z);
        if (y.LengthSquared() < 1e-8f)
            y = MathF.Abs(z.Y) < 0.9f ? Vector3.UnitY - z * z.Y : Vector3.UnitX - z * z.X;
        y = Vector3.Normalize(y);
        var x = Vector3.Cross(y, z);
        var world = new Matrix4x4(
            x.X * v[9], x.Y * v[9], x.Z * v[9], 0f,
            y.X * v[10], y.Y * v[10], y.Z * v[10], 0f,
            z.X * v[11], z.Y * v[11], z.Z * v[11], 0f,
            position.X, position.Y, position.Z, 1f);
        return new Decal(key, world, UvRect(tile, atlas), new Vector4(v[12], v[13], v[14], v[15]), new Vector4(v[16], v[17], v[18], v[19]));
    }

    private static void RequirePositive(string key, params ReadOnlySpan<float> sizes)
    {
        foreach (var size in sizes)
        {
            if (size <= 0f)
                throw new FormatException($"'{key}': sizes must be positive, got {size.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static Vector3 Normalize(Vector3 v, string key)
    {
        if (v.LengthSquared() < 1e-12f)
            throw new FormatException($"'{key}': zero direction");
        return Vector3.Normalize(v);
    }

    private static float[] ParseFloats(ReadOnlySpan<string> fields, string key)
    {
        var result = new float[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            if (!float.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]) || !float.IsFinite(result[i]))
                throw new FormatException($"'{key}': field '{fields[i]}' is not a number");
        }
        return result;
    }

    private static AtlasTile FindTile(Dictionary<string, AtlasTile> tiles, string name, string atlas, string key)
    {
        if (!tiles.TryGetValue(name, out var tile))
            throw new FormatException($"'{key}': unknown tile '{name}'");
        if (tile.Atlas != atlas)
            throw new FormatException($"'{key}': tile '{name}' is in the {tile.Atlas} atlas, not {atlas}");
        return tile;
    }

    /// <summary>Tile rect in uv (u0, v0, du, dv), inset half a texel.</summary>
    private static Vector4 UvRect(AtlasTile tile, (int Width, int Height) atlas)
    {
        var w = (float)atlas.Width;
        var h = (float)atlas.Height;
        return new Vector4((tile.Rect.X + 0.5f) / w, (tile.Rect.Y + 0.5f) / h, (tile.Rect.Z - 1f) / w, (tile.Rect.W - 1f) / h);
    }

    /// <summary>Strict parse of an atlas.tiles file (format: testbed/dressing/gen_atlas.py).</summary>
    public static Dictionary<string, AtlasTile> LoadTiles(string path)
    {
        var file = ParamFile.Load(path);
        var reader = new ParamReader(file);
        var tiles = new Dictionary<string, AtlasTile>(StringComparer.Ordinal);
        try
        {
            foreach (var name in Groups(reader.Keys, "tile.", 1))
            {
                var prefix = $"tile.{name}.";
                var rect = ParseFloats(reader.GetString(prefix + "rect").Split(' ', StringSplitOptions.RemoveEmptyEntries), prefix + "rect");
                var pivot = ParseFloats(reader.GetString(prefix + "pivot").Split(' ', StringSplitOptions.RemoveEmptyEntries), prefix + "pivot");
                var size = ParseFloats(reader.GetString(prefix + "size").Split(' ', StringSplitOptions.RemoveEmptyEntries), prefix + "size");
                if (rect.Length != 4 || pivot.Length != 2 || size.Length != 2)
                    throw new FormatException($"tile '{name}': rect needs 4 numbers, pivot and size 2");
                tiles.Add(name, new AtlasTile(name, reader.GetString(prefix + "atlas"), new Vector4(rect[0], rect[1], rect[2], rect[3]), new Vector2(pivot[0], pivot[1]), new Vector2(size[0], size[1])));
            }
            reader.EnsureAllRead();
        }
        catch (FormatException e)
        {
            throw new FormatException($"{path}: {e.Message}", e);
        }
        return tiles;
    }

    /// <summary>
    /// Loads a linear atlas. Foliage atlases get coverage-preserving alpha mips: each mip's alpha is scaled so the share
    /// of texels above <see cref="MipCoverageCutoff"/> matches mip 0, otherwise alpha-tested cards thin out with distance.
    /// </summary>
    private static TextureImage LoadAtlas(string path, bool preserveCoverage)
    {
        var image = DecodeAtlas(path, preserveCoverage);
        image.SourcePath = Path.GetFullPath(path);
        image.Reload = () => DecodeAtlas(path, preserveCoverage);
        return image;
    }

    private static TextureImage DecodeAtlas(string path, bool preserveCoverage)
    {
        var image = TextureImage.Decode(Path.GetFileName(path), File.ReadAllBytes(path), false);
        if (!preserveCoverage)
            return image;
        var target = Coverage(image.Mips[0], 1f);
        for (var level = 1; level < image.Mips.Count; level++)
        {
            var mip = image.Mips[level];
            var low = 0.5f;
            var high = 8f;
            for (var i = 0; i < 12; i++)
            {
                var mid = 0.5f * (low + high);
                if (Coverage(mip, mid) < target)
                    low = mid;
                else
                    high = mid;
            }
            for (var p = 3; p < mip.Length; p += 4)
                mip[p] = (byte)Math.Min(255f, mip[p] * high + 0.5f);
        }
        return image;
    }

    private static float Coverage(byte[] rgba, float scale)
    {
        var threshold = MipCoverageCutoff * 255f / scale;
        var count = 0;
        for (var p = 3; p < rgba.Length; p += 4)
        {
            if (rgba[p] > threshold)
                count++;
        }
        return count / (float)(rgba.Length / 4);
    }
}
