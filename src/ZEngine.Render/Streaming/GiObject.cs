using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// A thing that moves in a streamed world, for its indirect light: it is not in the bake, and near the camera it takes light
/// away and gives light where it is (<see cref="GiWindow.Objects"/>). Its voxels are one top in its own space, so moving it costs nothing.
/// </summary>
public sealed class GiObject
{
    /// <summary>Voxels along its longest side at most; the rest of the top is room for the shift of the grid.</summary>
    private const int LargestSide = VoxelScene.TopVoxels - 3;

    /// <param name="triangles">In its own space.</param>
    /// <param name="voxelSize">Edge of its voxels (m); larger when it does not fit one top.</param>
    public GiObject(IReadOnlyList<BvhTriangle> triangles, VoxelMaterial[] materials, float voxelSize)
    {
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (var triangle in triangles)
        {
            min = Vector3.Min(min, Vector3.Min(triangle.A, Vector3.Min(triangle.B, triangle.C)));
            max = Vector3.Max(max, Vector3.Max(triangle.A, Vector3.Max(triangle.B, triangle.C)));
        }
        var size = max - min;
        VoxelSize = MathF.Max(voxelSize, MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / LargestSide);
        Origin = min - new Vector3((1f + VoxelScene.GridShift) * VoxelSize);
        Center = (min + max) * 0.5f;
        // Planes count a little outside of their voxels.
        Radius = size.Length() * 0.5f + VoxelSize;
        Surfels = VoxelScene.BuildTop(triangles, materials, Origin, VoxelSize).Surfels;
    }

    public float VoxelSize { get; }

    /// <summary>Lowest corner of its voxels, in its own space.</summary>
    public Vector3 Origin { get; }

    /// <summary>Middle of a sphere around it, in its own space.</summary>
    public Vector3 Center { get; }

    public float Radius { get; }

    internal VoxelSurfel[] Surfels { get; }

    public Vector3 Position { get; set; }

    public Quaternion Rotation { get; set; } = Quaternion.Identity;
}
