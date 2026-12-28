using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// The derived files of one world: per region a table of contents with its parts (<c>&lt;region&gt;-&lt;hash&gt;.region</c>) and,
/// when it rains, its heights (<c>.heights</c>, <see cref="RainHeights"/>), its baked light (<c>.probes</c>, <see cref="ProbeBlocks"/>),
/// its voxels (<c>.voxels</c>, <see cref="WorldVoxels"/>), and meshes and textures named by their content, shared by all
/// regions. Nothing here is edited or checked in; deleting the folder only costs the time to derive it again. Files never change once written (they are written beside and renamed),
/// so loader threads and other processes can read while a build runs.
/// </summary>
public sealed class StreamCache
{
    private const uint Magic = 0x4E47525A; // "ZRGN"

    private const uint HeightsMagic = 0x5248525A; // "ZRHR"

    private const uint ProbesMagic = 0x4252505A; // "ZPRB"

    private const uint VoxelsMagic = 0x4C58565A; // "ZVXL"

    private const string ProbesExtension = ".probes";
    private const string VoxelsExtension = ".voxels";

    private static readonly TimeSpan _keepUnused = TimeSpan.FromDays(7);

    private readonly string _folder;

    private readonly ConcurrentDictionary<string, Lock> _writing = new(StringComparer.OrdinalIgnoreCase);

    public StreamCache(string folder)
    {
        _folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(_folder);
    }

    internal string RegionPath(string name, string hash) => Path.Combine(_folder, $"{name}-{hash}.region");

    /// <param name="hash">Of the region (<see cref="RegionPath"/>).</param>
    /// <param name="suffix">What the heights depend on besides (<see cref="RainHeights.Suffix"/>).</param>
    internal string HeightsPath(string name, string hash, string suffix) => Path.Combine(_folder, $"{name}-{hash}-{suffix}.heights");

    /// <param name="key">Hash of everything the probes are made from (<see cref="WorldProbes"/>).</param>
    internal string ProbesPath(string name, string key) => Path.Combine(_folder, $"{name}-{key}{ProbesExtension}");

    /// <param name="key">Hash of everything the voxels are made from (<see cref="WorldVoxels"/>).</param>
    internal string VoxelsPath(string name, string key) => Path.Combine(_folder, $"{name}-{key}{VoxelsExtension}");

    private string MeshPath(string key) => Path.Combine(_folder, key + ".mesh");

    private string TexturePath(string key) => Path.Combine(_folder, key + ".texture");

    internal void SaveMesh(string key, Mesh mesh) => WriteNew(MeshPath(key), writer =>
    {
        Write(writer, mesh.CullMin);
        Write(writer, mesh.CullMax);
        writer.Write(mesh.Lods.Count);
        foreach (var level in mesh.Levels())
        {
            writer.Write(level.Name);
            WriteArray<float>(writer, level.Vertices);
            WriteArray<uint>(writer, level.Indices);
        }
    });

    public Mesh LoadMesh(string key)
    {
        using var reader = Open(MeshPath(key));
        var (min, max) = (Read<Vector3>(reader), Read<Vector3>(reader));
        var lods = new Mesh[reader.ReadInt32()];
        var mesh = ReadLevel(reader);
        for (var i = 0; i < lods.Length; i++)
            lods[i] = ReadLevel(reader);
        mesh.SetLods(lods, min, max);
        return mesh;

        static Mesh ReadLevel(BinaryReader reader) => new(reader.ReadString(), ReadArray<float>(reader), ReadArray<uint>(reader));
    }

    internal void SaveTexture(string key, TextureImage image) => WriteNew(TexturePath(key), writer =>
    {
        writer.Write(image.Name);
        writer.Write((int)image.Usage);
        writer.Write(image.Width);
        writer.Write(image.Height);
        foreach (var mip in image.Mips)
            WriteArray<byte>(writer, mip);
    });

    public TextureImage LoadTexture(string key)
    {
        using var reader = Open(TexturePath(key));
        var name = reader.ReadString();
        var usage = (TextureUsage)reader.ReadInt32();
        var width = reader.ReadInt32();
        var height = reader.ReadInt32();
        var mips = new List<byte[]>();
        for (var level = 0; level < TextureImage.MipCount(width, height); level++)
            mips.Add(ReadArray<byte>(reader));
        return TextureImage.FromMips(name, usage, mips, width, height);
    }

    internal void SaveRegion(string path, RegionIndex index, PartData[] parts)
    {
        using var blobs = new MemoryStream();
        using var blob = new BinaryWriter(blobs);
        var offsets = new long[parts.Length + 1];
        for (var i = 0; i < parts.Length; i++)
        {
            WritePart(blob, parts[i], index.Meshes);
            blob.Flush();
            offsets[i + 1] = blobs.Position;
        }
        WriteFile(path, writer =>
        {
            writer.Write(Magic);
            writer.Write(RegionBuilder.Version);
            writer.Write(index.Materials.Count);
            foreach (var material in index.Materials)
                WriteMaterial(writer, material);
            writer.Write(index.Textures.Count);
            foreach (var texture in index.Textures)
            {
                writer.Write(texture.Key);
                writer.Write(texture.Bytes);
            }
            writer.Write(index.Meshes.Count);
            foreach (var mesh in index.Meshes)
                writer.Write(mesh);
            writer.Write(index.Dressing != null);
            if (index.Dressing != null)
                WriteDressing(writer, index.Dressing);
            writer.Write(index.ModelSuns.Count);
            foreach (var sun in index.ModelSuns)
                WriteLight(writer, sun);
            writer.Write(index.Lit != null);
            if (index.Lit is { } lit)
            {
                Write(writer, lit.Min);
                Write(writer, lit.Max);
            }
            writer.Write(index.ModelCameras.Count);
            foreach (var camera in index.ModelCameras)
            {
                writer.Write(camera.Name);
                Write(writer, camera.Pose);
            }
            writer.Write(parts.Length);
            for (var i = 0; i < parts.Length; i++)
                WriteInfo(writer, index.Parts[i] with { Offset = offsets[i], Length = (int)(offsets[i + 1] - offsets[i]) });
            writer.Write(blobs.GetBuffer().AsSpan(0, (int)blobs.Length));
        }, File.Exists(path));
    }

    /// <summary>Reads the table of contents; null when the file or one it names is missing, damaged or of another version (the region is derived again then).</summary>
    internal RegionIndex? TryLoadRegion(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var reader = Open(path);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != RegionBuilder.Version)
                return null;
            var materials = new Material[reader.ReadInt32()];
            for (var i = 0; i < materials.Length; i++)
                materials[i] = ReadMaterial(reader);
            var textures = new TextureInfo[reader.ReadInt32()];
            for (var i = 0; i < textures.Length; i++)
                textures[i] = new TextureInfo(reader.ReadString(), reader.ReadInt64());
            var meshes = new string[reader.ReadInt32()];
            for (var i = 0; i < meshes.Length; i++)
                meshes[i] = reader.ReadString();
            var dressing = reader.ReadBoolean() ? ReadDressing(reader) : null;
            var suns = new Light[reader.ReadInt32()];
            for (var i = 0; i < suns.Length; i++)
                suns[i] = ReadLight(reader);
            (Vector3 Min, Vector3 Max)? lit = reader.ReadBoolean() ? (Read<Vector3>(reader), Read<Vector3>(reader)) : null;
            var cameras = new NamedCamera[reader.ReadInt32()];
            for (var i = 0; i < cameras.Length; i++)
                cameras[i] = new NamedCamera(reader.ReadString(), Read<CameraPose>(reader));
            var parts = new PartInfo[reader.ReadInt32()];
            for (var i = 0; i < parts.Length; i++)
                parts[i] = ReadInfo(reader);
            var data = reader.BaseStream.Position;
            for (var i = 0; i < parts.Length; i++)
                parts[i] = parts[i] with { Offset = parts[i].Offset + data };
            if (parts.Length > 0 && parts[^1].Offset + parts[^1].Length > reader.BaseStream.Length)
                return null;
            if (!meshes.All(key => File.Exists(MeshPath(key))) || !textures.All(texture => File.Exists(TexturePath(texture.Key))))
                return null;
            return new RegionIndex(path, materials, textures, meshes, parts, dressing) { ModelSuns = suns, ModelCameras = cameras, Lit = lit };
        }
        catch (Exception e) when (e is EndOfStreamException or FormatException or OverflowException)
        {
            return null;
        }
    }

    /// <param name="withDressing">Also reads its cards and decals, which only the picture needs.</param>
    public PartData LoadPart(RegionIndex region, PartInfo part, bool withDressing = false)
    {
        using var reader = Open(region.Path);
        reader.BaseStream.Position = part.Offset;
        var entities = new string[reader.ReadInt32()];
        for (var i = 0; i < entities.Length; i++)
            entities[i] = reader.ReadString();
        var instances = new PartInstance[reader.ReadInt32()];
        for (var i = 0; i < instances.Length; i++)
            instances[i] = new PartInstance(region.Meshes[reader.ReadInt32()], reader.ReadInt32(), Read<Matrix4x4>(reader), Read<Vector4>(reader));
        var lights = new Light[reader.ReadInt32()];
        for (var i = 0; i < lights.Length; i++)
            lights[i] = ReadLight(reader);
        var data = new PartData { Entities = entities, Instances = instances, Lights = lights, ColliderVertices = ReadArray<Vector3>(reader), ColliderIndices = ReadArray<int>(reader) };
        if (withDressing && part.Dressing.Any)
            data.Dressing = ReadPartDressing(reader);
        return data;
    }

    internal void SaveHeights(string path, List<(int Layer, int X, int Z, byte[] Heights)> tiles) => WriteFile(path, writer =>
    {
        writer.Write(HeightsMagic);
        writer.Write(tiles.Count);
        var offset = 0L;
        foreach (var (layer, x, z, heights) in tiles)
        {
            Write(writer, new RainTile(layer, x, z, offset, heights.Length));
            offset += heights.Length;
        }
        foreach (var (_, _, _, heights) in tiles)
            writer.Write(heights);
    }, File.Exists(path));

    /// <summary>Like <see cref="TryLoadRegion"/>.</summary>
    internal RegionHeights? TryLoadHeights(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var reader = Open(path);
            if (reader.ReadUInt32() != HeightsMagic)
                return null;
            var tiles = new RainTile[reader.ReadInt32()];
            for (var i = 0; i < tiles.Length; i++)
                tiles[i] = Read<RainTile>(reader);
            var data = reader.BaseStream.Position;
            for (var i = 0; i < tiles.Length; i++)
                tiles[i] = tiles[i] with { Offset = tiles[i].Offset + data };
            if (tiles.Length > 0 && tiles[^1].Offset + tiles[^1].Length > reader.BaseStream.Length)
                return null;
            return new RegionHeights(path, tiles);
        }
        catch (Exception e) when (e is EndOfStreamException or OverflowException)
        {
            return null;
        }
    }

    internal void LoadHeights(RegionHeights region, RainTile tile, float[] heights)
    {
        using var reader = Open(region.Path);
        reader.BaseStream.Position = tile.Offset;
        RainHeights.Decompress(reader.BaseStream, heights);
    }

    internal void SaveProbes(string path, float spacing, bool hasTwoStates, List<((int X, int Y, int Z) Tile, byte[] Data)> blocks) => SaveTiles(path, ProbesMagic, ProbeBlocks.Version, spacing, hasTwoStates, blocks);

    internal void SaveVoxels(string path, float size, List<((int X, int Y, int Z) Tile, byte[] Data)> blocks) => SaveTiles(path, VoxelsMagic, WorldVoxels.Version, size, false, blocks);

    private static void SaveTiles(string path, uint magic, int version, float spacing, bool hasTwoStates, List<((int X, int Y, int Z) Tile, byte[] Data)> blocks) => WriteFile(path, writer =>
    {
        writer.Write(magic);
        writer.Write(version);
        writer.Write(spacing);
        writer.Write(hasTwoStates);
        writer.Write(blocks.Count);
        var offset = 0L;
        foreach (var ((x, y, z), data) in blocks)
        {
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
            writer.Write(offset);
            writer.Write(data.Length);
            offset += data.Length;
        }
        foreach (var (_, data) in blocks)
            writer.Write(data);
    }, File.Exists(path));

    /// <summary>Like <see cref="TryLoadRegion"/>; null also when the grid is another one than asked for.</summary>
    internal static RegionTiles? TryLoadProbes(string path, float spacing, bool hasTwoStates) => TryLoadTiles(path, ProbesMagic, ProbeBlocks.Version, spacing, hasTwoStates);

    internal static RegionTiles? TryLoadVoxels(string path, float size) => TryLoadTiles(path, VoxelsMagic, WorldVoxels.Version, size, false);

    private static RegionTiles? TryLoadTiles(string path, uint magic, int version, float spacing, bool hasTwoStates)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var reader = Open(path);
            if (reader.ReadUInt32() != magic || reader.ReadInt32() != version || reader.ReadSingle() != spacing || reader.ReadBoolean() != hasTwoStates)
                return null;
            var count = reader.ReadInt32();
            var blocks = new Dictionary<(int, int, int), TileBlock>(count);
            var data = reader.BaseStream.Position + count * (4L * sizeof(int) + sizeof(long));
            var end = data;
            for (var i = 0; i < count; i++)
            {
                var tile = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                var block = new TileBlock(data + reader.ReadInt64(), reader.ReadInt32());
                blocks[tile] = block;
                end = Math.Max(end, block.Offset + block.Length);
            }
            if (end > reader.BaseStream.Length)
                return null;
            return new RegionTiles(path, blocks);
        }
        catch (Exception e) when (e is IOException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The probes a region had last, whatever they were made from.</summary>
    internal RegionTiles? TryLoadNewestProbes(string name, float spacing, bool hasTwoStates) => new DirectoryInfo(_folder).EnumerateFiles($"{name}-*{ProbesExtension}").OrderByDescending(file => file.LastWriteTimeUtc).Select(file => TryLoadProbes(file.FullName, spacing, hasTwoStates)).FirstOrDefault(probes => probes != null);

    internal static Stream OpenTile(RegionTiles region, TileBlock block)
    {
        var reader = Open(region.Path);
        reader.BaseStream.Position = block.Offset;
        return reader.BaseStream;
    }

    /// <summary>
    /// Deletes files no region of the world uses any more. Only ones a week old: a program that started before the last edit
    /// still reads the files of its version. Probes and voxels are left to <see cref="CleanProbes"/> and <see cref="CleanVoxels"/>.
    /// </summary>
    internal void Clean(IReadOnlyCollection<RegionIndex> regions, IEnumerable<RegionHeights> heights)
    {
        var used = new HashSet<string>(heights.Select(region => region.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var region in regions)
        {
            used.Add(region.Path);
            used.UnionWith(region.Meshes.Select(MeshPath));
            used.UnionWith(region.Textures.Select(texture => TexturePath(texture.Key)));
        }
        DeleteUnused(used, file => file.Extension is not (ProbesExtension or VoxelsExtension));
    }

    /// <summary>The same for probes, once it is known what every region's are made from.</summary>
    internal void CleanProbes(IEnumerable<string> paths) => DeleteUnused(new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase), file => file.Extension == ProbesExtension);

    internal void CleanVoxels(IEnumerable<string> paths) => DeleteUnused(new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase), file => file.Extension == VoxelsExtension);

    private void DeleteUnused(HashSet<string> used, Func<FileInfo, bool> isMeant)
    {
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles().Where(file => isMeant(file) && !used.Contains(file.FullName) && DateTime.UtcNow - file.LastWriteTimeUtc > _keepUnused).ToArray())
        {
            try
            {
                file.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // In use by another process: a later build deletes it.
            }
        }
    }

    private static void WriteInfo(BinaryWriter writer, PartInfo info)
    {
        Write(writer, info.Cell);
        writer.Write(info.Entities);
        writer.Write(info.Instances);
        writer.Write(info.Lights);
        Write(writer, info.Dressing);
        writer.Write(info.ColliderTriangles);
        writer.Write(info.MeshBytes);
        Write(writer, info.Min);
        Write(writer, info.Max);
        writer.Write(info.Offset);
        writer.Write(info.Length);
    }

    private static PartInfo ReadInfo(BinaryReader reader) => new(Read<CellId>(reader), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), Read<DressingCounts>(reader), reader.ReadInt32(), reader.ReadInt64(), Read<Vector3>(reader), Read<Vector3>(reader), reader.ReadInt64(), reader.ReadInt32());

    private static void WritePart(BinaryWriter writer, PartData part, IReadOnlyList<string> meshes)
    {
        var meshIndex = meshes.Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index, StringComparer.Ordinal);
        writer.Write(part.Entities.Length);
        foreach (var entity in part.Entities)
            writer.Write(entity);
        writer.Write(part.Instances.Length);
        foreach (var instance in part.Instances)
        {
            writer.Write(meshIndex[instance.Mesh]);
            writer.Write(instance.Material);
            Write(writer, instance.World);
            Write(writer, instance.BaseColor);
        }
        writer.Write(part.Lights.Length);
        foreach (var light in part.Lights)
            WriteLight(writer, light);
        WriteArray<Vector3>(writer, part.ColliderVertices);
        WriteArray<int>(writer, part.ColliderIndices);
        // Last, so that it can be left out when reading.
        if (part.Dressing != null)
            WritePartDressing(writer, part.Dressing);
    }

    private static void WritePartDressing(BinaryWriter writer, PartDressing dressing)
    {
        WriteArray<GpuDrawInstance>(writer, dressing.Cards);
        WriteArray<FoliageGate>(writer, dressing.Gates);
        writer.Write(dressing.Decals.Length);
        foreach (var decal in dressing.Decals)
        {
            writer.Write(decal.Name);
            Write(writer, decal.World);
            Write(writer, decal.Rect);
            Write(writer, decal.Weights);
            Write(writer, decal.CoreWeights);
            Write(writer, decal.Gate);
        }
    }

    private static PartDressing ReadPartDressing(BinaryReader reader)
    {
        var cards = ReadArray<GpuDrawInstance>(reader);
        var gates = ReadArray<FoliageGate>(reader);
        var decals = new Decal[reader.ReadInt32()];
        for (var i = 0; i < decals.Length; i++)
            decals[i] = new Decal(reader.ReadString(), Read<Matrix4x4>(reader), Read<Vector4>(reader), Read<Vector4>(reader), Read<Vector4>(reader), Read<Vector2>(reader));
        return new PartDressing { Cards = cards, Gates = gates, Decals = decals };
    }

    private static void WriteDressing(BinaryWriter writer, RegionDressing dressing)
    {
        writer.Write(dressing.FoliageAtlas);
        writer.Write(dressing.DecalAtlas);
        writer.Write(dressing.HasGates);
        writer.Write(dressing.Materials.Count);
        foreach (var material in dressing.Materials)
        {
            writer.Write(material.Name);
            writer.Write(material.Row);
            writer.Write(material.Row2);
            writer.Write(material.Row2Weight);
            Write(writer, material.AverageColor);
            writer.Write(material.AlphaCutoff);
            writer.Write(material.Wrap);
            writer.Write(material.Wind);
            writer.Write(material.Transmission);
            writer.Write(material.TransmissionRow);
            writer.Write(material.TransmissionDepth);
        }
    }

    private static RegionDressing ReadDressing(BinaryReader reader)
    {
        var (foliageAtlas, decalAtlas, hasGates) = (reader.ReadString(), reader.ReadString(), reader.ReadBoolean());
        var materials = new DressingMaterial[reader.ReadInt32()];
        for (var i = 0; i < materials.Length; i++)
            materials[i] = new DressingMaterial(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadSingle(), Read<Vector3>(reader), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())
            {
                Transmission = reader.ReadSingle(),
                TransmissionRow = reader.ReadString(),
                TransmissionDepth = reader.ReadSingle(),
            };
        return new RegionDressing(foliageAtlas, decalAtlas, materials, hasGates);
    }

    private static void WriteLight(BinaryWriter writer, Light light)
    {
        writer.Write((int)light.Type);
        Write(writer, light.Position);
        Write(writer, light.Direction);
        Write(writer, light.Color);
        writer.Write(light.Intensity);
        writer.Write(light.Range);
        writer.Write(light.InnerConeAngle);
        writer.Write(light.OuterConeAngle);
        writer.Write(light.Tint);
        writer.Write(light.Name);
        writer.Write(light.VolIntensity);
        writer.Write(light.VolRange);
        writer.Write(light.BounceRow);
        writer.Write(light.FollowsSky);
        writer.Write(light.HasBeam);
        writer.Write(light.IsGlow);
    }

    private static Light ReadLight(BinaryReader reader) => new((LightType)reader.ReadInt32(), Read<Vector3>(reader), Read<Vector3>(reader), Read<Vector3>(reader), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())
    {
        Name = reader.ReadString(),
        VolIntensity = reader.ReadSingle(),
        VolRange = reader.ReadSingle(),
        BounceRow = reader.ReadString(),
        FollowsSky = reader.ReadBoolean(),
        HasBeam = reader.ReadBoolean(),
        IsGlow = reader.ReadBoolean(),
    };

    // What GltfLoader and SceneLoader set; the rest comes from the .materials file when the world is opened.
    private static void WriteMaterial(BinaryWriter writer, Material material)
    {
        writer.Write(material.Name);
        Write(writer, material.AverageColor);
        writer.Write(material.Emissive);
        writer.Write(material.IsEngineDefault);
        writer.Write(material.BaseColorTexture);
        writer.Write(material.NormalTexture);
        writer.Write(material.OcclusionTexture);
        writer.Write(material.NormalScale);
        writer.Write(material.OcclusionStrength);
        writer.Write(material.CastsShadows);
        writer.Write(material.DoubleSided);
    }

    private static Material ReadMaterial(BinaryReader reader) => new(reader.ReadString(), 0, 0f, Read<Vector3>(reader), reader.ReadBoolean())
    {
        IsEngineDefault = reader.ReadBoolean(),
        BaseColorTexture = reader.ReadInt32(),
        NormalTexture = reader.ReadInt32(),
        OcclusionTexture = reader.ReadInt32(),
        NormalScale = reader.ReadSingle(),
        OcclusionStrength = reader.ReadSingle(),
        CastsShadows = reader.ReadBoolean(),
        DoubleSided = reader.ReadBoolean(),
    };

    private static void Write<T>(BinaryWriter writer, in T value) where T : unmanaged => WriteBytes(writer, new ReadOnlySpan<T>(in value));

    private static T Read<T>(BinaryReader reader) where T : unmanaged
    {
        T value = default;
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(new Span<T>(ref value)));
        return value;
    }

    private static void WriteArray<T>(BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged
    {
        writer.Write(values.Length);
        WriteBytes(writer, values);
    }

    private static void WriteBytes<T>(BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged => writer.Write(MemoryMarshal.AsBytes(values));

    private static T[] ReadArray<T>(BinaryReader reader) where T : unmanaged
    {
        var values = new T[reader.ReadInt32()];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    private static BinaryReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16));

    // Regions derived at the same time share meshes and textures: one thread writes a file, the others wait until it is there.
    private void WriteNew(string path, Action<BinaryWriter> write)
    {
        lock (_writing.GetOrAdd(path, _ => new Lock()))
        {
            if (!File.Exists(path))
                WriteFile(path, write, false);
        }
    }

    // Replace only a file that cannot be used (SafeFile says why).
    private static void WriteFile(string path, Action<BinaryWriter> write, bool replace)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var writer = new BinaryWriter(File.Create(temporary)))
            write(writer);
        try
        {
            SafeFile.Move(temporary, path, replace);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(path))
        {
            // Another process wrote the same content first.
            File.Delete(temporary);
        }
    }
}
