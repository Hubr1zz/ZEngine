using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>A drawn mesh of a part: key of the mesh in the cache and the material's index within the region.</summary>
public readonly record struct PartInstance(string Mesh, int Material, Matrix4x4 World, Vector4 BaseColor);

/// <summary>Dressing of a part: cards by <see cref="InstanceKind"/>, and decals.</summary>
public readonly record struct DressingCounts(int Flats, int Cards, int Hangs, int Decals)
{
    public bool Any => Flats > 0 || Cards > 0 || Hangs > 0 || Decals > 0;

    /// <summary>The room they take.</summary>
    public DressingRoom Room => new(InstanceLayout.GroupsFor(Flats), InstanceLayout.GroupsFor(Cards), InstanceLayout.GroupsFor(Hangs), Decals);
}

/// <summary>Dressing cards and decals of a part, before the moisture thins them.</summary>
public sealed class PartDressing
{
    /// <summary>Sorted by kind; their material index counts into <see cref="RegionDressing.Materials"/>.</summary>
    public required GpuDrawInstance[] Cards { get; init; }

    /// <summary>Of the gated entries among <see cref="Cards"/>, ascending.</summary>
    public required FoliageGate[] Gates { get; init; }

    public required Decal[] Decals { get; init; }
}

/// <summary>What one region puts into one cell, as loaded from the cache.</summary>
public sealed class PartData
{
    /// <summary>Entities whose origin is in the cell, in id order: sound sources, region volumes and everything else belongs here.</summary>
    public required string[] Entities { get; init; }

    public required PartInstance[] Instances { get; init; }

    /// <summary>Point and spot lights whose origin is in the cell.</summary>
    public required Light[] Lights { get; init; }

    /// <summary>World-space triangles of every solid that reaches into the cell, counter-clockwise from outside (<see cref="TerrainCollision"/>).</summary>
    public required Vector3[] ColliderVertices { get; init; }

    public required int[] ColliderIndices { get; init; }

    /// <summary>Null when the part has none, or it was not asked for.</summary>
    public PartDressing? Dressing { get; internal set; }
}

/// <summary>
/// Entry of a part in its region's table of contents; stays in memory for the whole world, so it is small.
/// <paramref name="Min"/> and <paramref name="Max"/> bound the drawn meshes, lights, cards and decals.
/// </summary>
public sealed record PartInfo(CellId Cell, int Entities, int Instances, int Lights, DressingCounts Dressing, int ColliderTriangles, long MeshBytes, Vector3 Min, Vector3 Max, long Offset, int Length)
{
    /// <summary>Index of the region in the world.</summary>
    public int Region { get; init; }

    public bool IsDrawn => Instances > 0 || Lights > 0 || Dressing.Any;
}

/// <summary>A texture used by a region's materials.</summary>
public readonly record struct TextureInfo(string Key, long Bytes);

/// <summary>Heights of a region over one tile of a layer of the rain map (<see cref="RainWindow"/>); compressed bytes in the region's file of heights.</summary>
public readonly record struct RainTile(int Layer, int X, int Z, long Offset, int Length);

/// <summary>Table of contents of what a region holds against the rain. Tiles it does not reach into are missing.</summary>
public sealed record RegionHeights(string Path, IReadOnlyList<RainTile> Tiles);

/// <summary>What the dressing of a region has in common. Atlas paths are relative to the asset root, with '/'.</summary>
/// <param name="HasGates">Some of it depends on the moisture.</param>
public sealed record RegionDressing(string FoliageAtlas, string DecalAtlas, IReadOnlyList<DressingMaterial> Materials, bool HasGates);

/// <summary>Table of contents of a region in the cache. Texture indices of the materials count into <see cref="Textures"/>.</summary>
public sealed record RegionIndex(string Path, IReadOnlyList<Material> Materials, IReadOnlyList<TextureInfo> Textures, IReadOnlyList<string> Meshes, IReadOnlyList<PartInfo> Parts, RegionDressing? Dressing)
{
    /// <summary>The directional lights its models bring (<c>model.lights = 1</c>), at their places in the world; those of the light components are read from the text.</summary>
    public IReadOnlyList<Light> ModelSuns { get; init; } = [];

    /// <summary>Bounds of what it draws that takes light (<see cref="ProbeBaker.ProbeBounds"/>: no glowing backdrop, no foliage); null = it draws nothing. Its probes stay inside.</summary>
    public (Vector3 Min, Vector3 Max)? Lit { get; init; }

    /// <summary>The cameras its models bring (<c>model.cameras = 1</c>), in file order; those of the camera components are read from the text.</summary>
    public IReadOnlyList<NamedCamera> ModelCameras { get; init; } = [];
}
