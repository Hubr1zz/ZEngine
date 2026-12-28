using System.Numerics;

namespace ZEngine.Render;

/// <summary>A light of a streamed world that is not as it was baked: what it was (null = not there), and what it is now (null = off).</summary>
public readonly record struct GiLightChange(Light? Baked, Light? Now);

/// <summary>
/// The box around the camera in which the indirect light follows lights that are not as they were baked (D22 "流式世界的实时更新"):
/// 64x32x64 probes, and the voxels of the same box, in tiles of 8 probes or one top of a <see cref="VoxelScene"/>. It does
/// not move on its own: <see cref="StreamedProbes"/> first fades out what leaves (<see cref="Release"/>).
/// </summary>
public sealed class GiWindow(RenderSettings settings) : BoxWindow(settings.ProbeSpacing, TileCells)
{
    /// <summary>Probes along a tile.</summary>
    public const int TileCells = 8;

    public const int ProbesPerTile = TileCells * TileCells * TileCells;

    private (int X, int Y, int Z)? _next;

    public float Spacing { get; } = settings.ProbeSpacing;

    /// <summary>
    /// Rays per probe: those of the bake, in the same directions, so that what a lamp gave when baked cancels out. With others
    /// a lamp that goes out leaves the difference of their noise as stains in the dark.
    /// </summary>
    public int Rays { get; } = settings.ProbeRays;

    /// <summary>Edge of a voxel (m), so that a tile is one top.</summary>
    public float VoxelSize { get; } = settings.ProbeSpacing * TileCells / VoxelScene.TopVoxels;

    /// <summary>
    /// The light is asked for; whoever streams the world says so, and never takes it back. Until then the window is not
    /// placed, no voxels are derived, and <see cref="StreamedProbes"/> holds nothing on the GPU (probe.realtime not written:
    /// a world in which nothing changes pays nothing).
    /// </summary>
    public bool IsWanted { get; set; }

    /// <summary>The lights that differ from the bake; whoever streams the world fills it.</summary>
    public List<GiLightChange> Changes { get; } = [];

    /// <summary>The things that move, wherever they are in the world; whoever streams the world fills it. They are not in the bake.</summary>
    public List<GiObject> Objects { get; } = [];

    /// <summary>The lights of the world that are as they were baked; only asked for while <see cref="Objects"/> are near.</summary>
    public List<Light> Lights { get; } = [];

    /// <summary>Lowest corner of the voxels of a tile.</summary>
    public Vector3 VoxelOrigin((int X, int Y, int Z) tile) => new Vector3(tile.X, tile.Y, tile.Z) * TileSize - new Vector3(VoxelScene.GridShift * VoxelSize);

    /// <summary>Lets the window go to <paramref name="next"/> with the next <see cref="Step"/>.</summary>
    internal void Release((int X, int Y, int Z) next) => _next = next;

    /// <summary>The window may be moved now: it covers nothing yet, was released, or <paramref name="isFree"/> (pictures that wait for everything).</summary>
    public void Step(Vector3 camera, bool isFree)
    {
        if (isFree || !IsPlaced)
            Follow(camera);
        else if (_next is { } next)
            MoveTo(next);
        _next = null;
    }
}
