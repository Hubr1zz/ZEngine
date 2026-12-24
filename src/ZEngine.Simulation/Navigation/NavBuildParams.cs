using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>What a navigation node is, by its true surface normal: something to stand on, to cling to, or to hang from.</summary>
public enum SurfaceClass : byte
{
    Ground,
    Wall,
    Ceiling,
}

/// <summary>
/// How two navigation nodes are joined: along one surface, around an inner corner (floor to wall, wall to ceiling), over
/// an outer edge (wall to ledge top), or by letting go and falling (one way; phase 1 builds none, the kind and its costs
/// stay for the transitions of phase 2).
/// </summary>
public enum LinkKind : byte
{
    Surface,
    Concave,
    Convex,
    Drop,
}

/// <summary>What fills a voxel.</summary>
public enum NavMedium : byte
{
    Air,
    Solid,
    Water,
}

/// <summary>
/// Parameters of the navigation build (S8). Scene keys of the <c>navigation</c> component, copied into the state export
/// under <c>nav.</c>: they decide the node indices every navigation state refers to. Units: meters unless noted.
/// </summary>
public sealed record NavBuildParams
{
    /// <summary>Voxel edge length: the spacing of navigation nodes. Geometry thinner than this may vanish.</summary>
    public float Cell { get; init; } = 0.25f;

    /// <summary>Edge length of a chunk on a terrain; a whole multiple of four voxels. A streamed world uses its stream cell instead.</summary>
    public float Chunk { get; init; } = 16f;

    /// <summary>Voxels along a chunk boundary that share one crossing (a portal): paths change chunks only there.</summary>
    public int Portal { get; init; } = 4;

    /// <summary>A node whose normal's Y is at least this is ground.</summary>
    public float GroundMinUp { get; init; } = 0.7f;

    /// <summary>A node whose normal's Y is at most this is ceiling; in between is wall.</summary>
    public float CeilingMaxUp { get; init; } = -0.7f;

    /// <summary>Neighbors whose normals have at least this dot product are joined by a <see cref="LinkKind.Surface"/> link, others by a corner link.</summary>
    public float FlatDot { get; init; } = 0.85f;

    /// <summary>Shortest and longest fall that becomes a <see cref="LinkKind.Drop"/> link. Not read in phase 1 (no drops are built).</summary>
    public float MinDrop { get; init; } = 0.5f;

    public float MaxDrop { get; init; } = 4f;

    /// <summary>Voxels along a chunk edge.</summary>
    public int ChunkVoxels => (int)MathF.Round(Chunk / Cell);

    public void Write(ParamWriter writer, string prefix)
    {
        writer.Set(prefix + "cell", Cell);
        writer.Set(prefix + "chunk", Chunk);
        writer.Set(prefix + "portal", Portal);
        writer.Set(prefix + "ground_min_up", GroundMinUp);
        writer.Set(prefix + "ceiling_max_up", CeilingMaxUp);
        writer.Set(prefix + "flat_dot", FlatDot);
        writer.Set(prefix + "min_drop", MinDrop);
        writer.Set(prefix + "max_drop", MaxDrop);
    }

    public static NavBuildParams Read(ParamReader reader, string prefix)
    {
        var build = new NavBuildParams
        {
            Cell = TerrainDesc.ReadFinite(reader, prefix + "cell"),
            Chunk = TerrainDesc.ReadFinite(reader, prefix + "chunk"),
            Portal = reader.GetInt32(prefix + "portal"),
            GroundMinUp = TerrainDesc.ReadFinite(reader, prefix + "ground_min_up"),
            CeilingMaxUp = TerrainDesc.ReadFinite(reader, prefix + "ceiling_max_up"),
            FlatDot = TerrainDesc.ReadFinite(reader, prefix + "flat_dot"),
            MinDrop = TerrainDesc.ReadFinite(reader, prefix + "min_drop"),
            MaxDrop = TerrainDesc.ReadFinite(reader, prefix + "max_drop"),
        };
        build.Validate($"{reader.Prefix}{prefix}");
        return build;
    }

    /// <summary>Throws when a value is out of range; <paramref name="label"/> starts the message.</summary>
    public void Validate(string label)
    {
        if (Cell is < 0.02f or > 4f || GroundMinUp is <= 0f or > 1f || CeilingMaxUp is >= 0f or < -1f || FlatDot is <= 0f or > 1f)
            throw new FormatException($"{label}: cell must be 0.02..4, ground_min_up in (0, 1], ceiling_max_up in [-1, 0), flat_dot in (0, 1]");
        if (!(MinDrop >= Cell) || !(MaxDrop >= MinDrop) || MaxDrop > 1000f)
            throw new FormatException($"{label}: min_drop must be at least cell, max_drop between min_drop and 1000");
        var voxels = ChunkVoxels;
        if (!(Chunk > 0f) || voxels is < 8 or > 128 || voxels % 4 != 0 || MathF.Abs(voxels * Cell - Chunk) > Cell * 1e-3f)
            throw new FormatException($"{label}: chunk must be a whole multiple of 4 cells, 8 to 128 cells long (got {ParamWriter.FormatFloat(Chunk)} m of {ParamWriter.FormatFloat(Cell)} m cells)");
        if (Portal < 1 || Portal > voxels)
            throw new FormatException($"{label}: portal must be 1..{voxels} cells");
    }

    /// <summary>Canonical text (cache key material).</summary>
    public string ToText()
    {
        var writer = new ParamWriter();
        Write(writer, "");
        return writer.ToString();
    }
}
