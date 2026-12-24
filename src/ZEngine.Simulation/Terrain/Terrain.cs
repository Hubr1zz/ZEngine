using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>
/// Axis-aligned box: a wall, ledge or rock standing on the terrain, its bottom face left open (it sits in the ground); a
/// box whose bottom is above the highest the heightfield can reach floats, and gets a bottom face (a ceiling, S8).
/// </summary>
public readonly record struct TerrainBlock(Vector3 Center, Vector3 Size);

/// <summary>
/// Procedural terrain description: a square heightfield of value-noise bumps centered on the origin, plus boxes. Small
/// enough to live in the state export (keys under <c>terrain.</c>), so a replay rebuilds the exact same ground (the mesh
/// itself is derived data). Scenes describe it with <see cref="TerrainComponent"/> and <see cref="TerrainBlockComponent"/>.
/// </summary>
public sealed record TerrainDesc
{
    public const string Prefix = "terrain.";
    public const int MaxBlocks = 64;

    public ulong Seed { get; init; }

    /// <summary>Side of the square heightfield in meters, centered on the origin.</summary>
    public float Size { get; init; } = 16f;

    /// <summary>Grid spacing in meters.</summary>
    public float Cell { get; init; } = 0.25f;

    /// <summary>Peak height of the bumps in meters (0 = flat ground at y = 0).</summary>
    public float Amplitude { get; init; }

    /// <summary>Bumps per meter of the first noise octave.</summary>
    public float Frequency { get; init; } = 0.4f;

    public int Octaves { get; init; } = 2;

    public ImmutableArray<TerrainBlock> Blocks { get; init; } = [];

    public void Write(ParamWriter writer, string prefix = Prefix)
    {
        writer.Set(prefix + "seed", Seed);
        writer.Set(prefix + "size", Size);
        writer.Set(prefix + "cell", Cell);
        writer.Set(prefix + "amplitude", Amplitude);
        writer.Set(prefix + "frequency", Frequency);
        writer.Set(prefix + "octaves", Octaves);
        writer.Set(prefix + "block_count", Blocks.Length);
        for (var i = 0; i < Blocks.Length; i++)
        {
            var key = $"{prefix}block.{i}.";
            WriteVector(writer, key + "center", Blocks[i].Center);
            WriteVector(writer, key + "size", Blocks[i].Size);
        }
    }

    /// <summary>Reads the keys written by <see cref="Write"/> (reader prefix included in <paramref name="prefix"/>); validates ranges.</summary>
    public static TerrainDesc Read(ParamReader reader, string prefix = Prefix)
    {
        var count = reader.GetInt32(prefix + "block_count");
        if (count is < 0 or > MaxBlocks)
            throw new FormatException($"{reader.Prefix}{prefix}block_count must be 0..{MaxBlocks}");
        var blocks = ImmutableArray.CreateBuilder<TerrainBlock>(count);
        for (var i = 0; i < count; i++)
        {
            var key = $"{prefix}block.{i}.";
            blocks.Add(new TerrainBlock(ReadVector(reader, key + "center"), ReadVector(reader, key + "size")));
        }
        var desc = new TerrainDesc
        {
            Seed = reader.GetUInt64(prefix + "seed"),
            Size = ReadFinite(reader, prefix + "size"),
            Cell = ReadFinite(reader, prefix + "cell"),
            Amplitude = ReadFinite(reader, prefix + "amplitude"),
            Frequency = ReadFinite(reader, prefix + "frequency"),
            Octaves = reader.GetInt32(prefix + "octaves"),
            Blocks = blocks.MoveToImmutable(),
        };
        desc.Validate($"{reader.Prefix}{prefix}");
        return desc;
    }

    /// <summary>The scene's <see cref="TerrainComponent"/> with its <see cref="TerrainBlockComponent"/> entities as blocks, in ordinal id order.</summary>
    public static TerrainDesc FromScene(ComposedScene scene)
    {
        if (scene.Single<TerrainComponent>() is not { } found)
            throw new FormatException($"{scene.Files[0].Path}: no entity has a 'terrain'");
        var terrain = found.Component;
        var blocks = ImmutableArray.CreateBuilder<TerrainBlock>();
        foreach (var (entity, block) in scene.Each<TerrainBlockComponent>())
        {
            if (entity.IsTurned)
                throw new FormatException($"{entity.Id}: a terrain block cannot be rotated");
            blocks.Add(new TerrainBlock(entity.Position, entity.WorldExtent(block.Size)));
        }
        var desc = new TerrainDesc
        {
            Seed = terrain.Seed,
            Size = terrain.Size,
            Cell = terrain.Cell,
            Amplitude = terrain.Amplitude,
            Frequency = terrain.Frequency,
            Octaves = terrain.Octaves,
            Blocks = blocks.ToImmutable(),
        };
        desc.Validate($"{found.Entity.Id}.terrain.");
        return desc;
    }

    /// <summary>Throws when a value is out of range; <paramref name="label"/> starts the message.</summary>
    public void Validate(string label)
    {
        if (!(Size > 0f) || !(Cell > 0f) || Size / Cell > 1024f)
            throw new FormatException($"{label}size / cell must be positive with at most 1024 cells per side");
        if (Octaves is < 1 or > 8)
            throw new FormatException($"{label}octaves must be 1..8");
        if (Blocks.Length > MaxBlocks)
            throw new FormatException($"{label}: at most {MaxBlocks} blocks");
        for (var i = 0; i < Blocks.Length; i++)
        {
            if (!(Blocks[i].Size.X > 0f && Blocks[i].Size.Y > 0f && Blocks[i].Size.Z > 0f))
                throw new FormatException($"{label}block.{i}.size must be positive");
        }
    }

    /// <summary>Writes <c>key.x</c>, <c>key.y</c>, <c>key.z</c>.</summary>
    public static void WriteVector(ParamWriter writer, string key, Vector3 value)
    {
        writer.Set(key + ".x", value.X);
        writer.Set(key + ".y", value.Y);
        writer.Set(key + ".z", value.Z);
    }

    /// <summary>Reads what <see cref="WriteVector"/> wrote; every component must be finite.</summary>
    public static Vector3 ReadVector(ParamReader reader, string key) => new(ReadFinite(reader, key + ".x"), ReadFinite(reader, key + ".y"), ReadFinite(reader, key + ".z"));

    /// <summary>A float that must be finite: NaN or infinity would reach the collision mesh and every later tick.</summary>
    public static float ReadFinite(ParamReader reader, string key)
    {
        var value = reader.GetFloat(key);
        if (!float.IsFinite(value))
            throw new FormatException($"{reader.Prefix}{key} must be finite");
        return value;
    }
}

/// <summary>
/// Terrain geometry built from a <see cref="TerrainDesc"/>: the triangle mesh given to collision (and to rendering), plus
/// exact analytic queries on the same triangles, used by metrics as ground truth independent of the collision library.
/// </summary>
public sealed class Terrain
{
    private readonly float[] _heights;

    public Terrain(TerrainDesc desc)
    {
        Desc = desc;
        Resolution = Math.Max(1, (int)MathF.Round(desc.Size / desc.Cell));
        Origin = -desc.Size * 0.5f;
        Step = desc.Size / Resolution;
        _heights = new float[(Resolution + 1) * (Resolution + 1)];
        for (var z = 0; z <= Resolution; z++)
        {
            for (var x = 0; x <= Resolution; x++)
                _heights[z * (Resolution + 1) + x] = NoiseHeight(Origin + x * Step, Origin + z * Step);
        }
    }

    public TerrainDesc Desc { get; }

    /// <summary>Cells per side.</summary>
    public int Resolution { get; }

    /// <summary>World X and Z of the first grid vertex.</summary>
    public float Origin { get; }

    /// <summary>Grid spacing actually used (Size / Resolution).</summary>
    public float Step { get; }

    /// <summary>Height of the triangulated heightfield (exactly the collision mesh) at x, z; clamped to the grid edge outside.</summary>
    public float HeightAt(float x, float z) => HeightAndNormal(x, z).Height;

    /// <summary>Height and upward face normal of the heightfield triangle under x, z.</summary>
    public (float Height, Vector3 Normal) HeightAndNormal(float x, float z)
    {
        var fx = Math.Clamp((x - Origin) / Step, 0f, Resolution);
        var fz = Math.Clamp((z - Origin) / Step, 0f, Resolution);
        var ix = Math.Min((int)fx, Resolution - 1);
        var iz = Math.Min((int)fz, Resolution - 1);
        var u = fx - ix;
        var v = fz - iz;
        var a = Height(ix, iz);
        var b = Height(ix + 1, iz);
        var c = Height(ix, iz + 1);
        var d = Height(ix + 1, iz + 1);
        if (u + v <= 1f)
            return (a + (b - a) * u + (c - a) * v, Vector3.Normalize(new Vector3(a - b, Step, a - c)));
        return (d + (c - d) * (1f - u) + (b - d) * (1f - v), Vector3.Normalize(new Vector3(c - d, Step, b - d)));
    }

    /// <summary>
    /// Approximate signed distance to the terrain surface (negative inside): heightfield distance along the local face
    /// normal, combined with exact box distances. Exact on planar patches and box faces.
    /// </summary>
    public float SignedDistance(Vector3 point)
    {
        var (height, normal) = HeightAndNormal(point.X, point.Z);
        var distance = (point.Y - height) * normal.Y;
        foreach (var block in Desc.Blocks)
            distance = MathF.Min(distance, BoxDistance(point, block));
        return distance;
    }

    /// <summary>Collision and render mesh: heightfield triangles first, then 5 faces per block (6 when it floats); counter-clockwise seen from outside.</summary>
    public (Vector3[] Vertices, int[] Indices) BuildMesh()
    {
        var vertices = new List<Vector3>((Resolution + 1) * (Resolution + 1) + Desc.Blocks.Length * 20);
        var indices = new List<int>(Resolution * Resolution * 6 + Desc.Blocks.Length * 30);
        for (var z = 0; z <= Resolution; z++)
        {
            for (var x = 0; x <= Resolution; x++)
                vertices.Add(new Vector3(Origin + x * Step, Height(x, z), Origin + z * Step));
        }
        for (var z = 0; z < Resolution; z++)
        {
            for (var x = 0; x < Resolution; x++)
            {
                var a = z * (Resolution + 1) + x;
                var c = a + Resolution + 1;
                indices.AddRange([a, c, a + 1, a + 1, c, c + 1]);
            }
        }
        Vector3[] faceNormals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY];
        foreach (var block in Desc.Blocks)
        {
            var half = block.Size * 0.5f;
            var faces = block.Center.Y - half.Y > MathF.Abs(Desc.Amplitude) ? 6 : 5;
            foreach (var n in faceNormals.AsSpan(0, faces))
            {
                // cross(u, v) = n, so corners in (-,-), (+,-), (+,+), (-,+) order wind counter-clockwise seen from outside.
                var u = new Vector3(n.Y + n.Z, 0f, -n.X);
                var v = Vector3.Cross(n, u);
                var start = vertices.Count;
                foreach (var (su, sv) in (ReadOnlySpan<(float, float)>)[(-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f)])
                    vertices.Add(block.Center + (n + u * su + v * sv) * half);
                indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
            }
        }
        return ([.. vertices], [.. indices]);
    }

    private float Height(int x, int z) => _heights[z * (Resolution + 1) + x];

    private static float BoxDistance(Vector3 point, TerrainBlock block)
    {
        var q = Vector3.Abs(point - block.Center) - block.Size * 0.5f;
        var outside = Vector3.Max(q, Vector3.Zero).Length();
        return outside + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
    }

    // Value noise: integer-hashed lattice values, smoothstep blended, octaves halving in amplitude. Pure integer hashing
    // and float arithmetic, so the same description always gives the same heights.
    private float NoiseHeight(float x, float z)
    {
        if (Desc.Amplitude == 0f)
            return 0f;
        var sum = 0f;
        var norm = 0f;
        var amplitude = 1f;
        var frequency = Desc.Frequency;
        for (var octave = 0; octave < Desc.Octaves; octave++)
        {
            sum += amplitude * (ValueNoise(x * frequency, z * frequency, (ulong)octave) * 2f - 1f);
            norm += amplitude;
            amplitude *= 0.5f;
            frequency *= 2f;
        }
        return Desc.Amplitude * sum / norm;
    }

    private float ValueNoise(float x, float z, ulong octave)
    {
        var x0 = (int)MathF.Floor(x);
        var z0 = (int)MathF.Floor(z);
        var tx = Smooth(x - x0);
        var tz = Smooth(z - z0);
        var a = Lattice(x0, z0, octave);
        var b = Lattice(x0 + 1, z0, octave);
        var c = Lattice(x0, z0 + 1, octave);
        var d = Lattice(x0 + 1, z0 + 1, octave);
        var top = a + (b - a) * tx;
        var bottom = c + (d - c) * tx;
        return top + (bottom - top) * tz;
    }

    private static float Smooth(float t) => t * t * (3f - 2f * t);

    private float Lattice(int x, int z, ulong octave)
    {
        var h = Desc.Seed ^ (octave * 0xD6E8FEB86659FD93UL);
        h += (ulong)(uint)x * 0x9E3779B97F4A7C15UL;
        h ^= h >> 31;
        h += (ulong)(uint)z * 0xC2B2AE3D27D4EB4FUL;
        h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
        h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return (h >> 40) * (1f / (1UL << 24));
    }
}
