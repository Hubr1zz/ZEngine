using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// The voxels of one tile of a <see cref="GiWindow"/>, joined from the surfels of every region that reaches into it. Its
/// buffers are used again for the next tile, so loading allocates only while they grow.
/// </summary>
public sealed class VoxelTop
{
    private const int KeyCount = VoxelScene.TopBricks * 64;

    /// <summary>By key (brick in the top x 64 + bit): surfels of the voxel, then where its next one goes.</summary>
    private readonly byte[] _counts = new byte[KeyCount];
    private readonly int[] _next = new int[KeyCount];
    private VoxelSurfel[] _parts = new VoxelSurfel[4096];
    private int _partCount;
    private uint[] _voxels = new uint[2048];
    private VoxelSurfel[] _surfels = new VoxelSurfel[4096];

    /// <summary>Per brick its mask and its first voxel record, counted from those of the tile.</summary>
    internal uint[] Bricks { get; } = new uint[VoxelScene.TopBricks * VoxelScene.BrickWords];

    internal uint[] Blocks { get; } = new uint[VoxelScene.TopBlocks * VoxelScene.MaskWords];

    internal uint[] Top { get; } = new uint[VoxelScene.MaskWords];

    /// <summary>As <see cref="VoxelScene.Voxels"/>, counted from the surfels of the tile.</summary>
    internal Span<uint> Voxels => _voxels.AsSpan(0, VoxelCount);

    internal ReadOnlySpan<VoxelSurfel> Surfels => _surfels.AsSpan(0, SurfelCount);

    public int VoxelCount { get; private set; }

    public int SurfelCount { get; private set; }

    /// <summary>Forgets everything.</summary>
    public void Clear() => _partCount = 0;

    /// <summary>Room for the surfels of a region, with <see cref="VoxelSurfel.Voxel"/> as <see cref="VoxelScene.BuildTop"/> gives it.</summary>
    public Span<VoxelSurfel> Add(int count)
    {
        if (_partCount + count > _parts.Length)
            Array.Resize(ref _parts, Math.Max(_partCount + count, _parts.Length * 2));
        _partCount += count;
        return _parts.AsSpan(_partCount - count, count);
    }

    /// <summary>Joins what was added.</summary>
    /// <param name="place"><see cref="BoxWindow.Place"/> of the tile.</param>
    public void Join(int place)
    {
        Array.Clear(_counts);
        Array.Clear(Bricks);
        Array.Clear(Blocks);
        Array.Clear(Top);
        (VoxelCount, SurfelCount) = (0, 0);
        var parts = _parts.AsSpan(0, _partCount);
        foreach (ref readonly var part in parts)
        {
            if (_counts[part.Voxel] == VoxelScene.MaxSurfels)
                continue;
            if (_counts[part.Voxel]++ == 0)
            {
                Bricks[(part.Voxel >> 6) * VoxelScene.BrickWords + (part.Voxel >> 5 & 1)] |= 1u << (int)(part.Voxel & 31);
                VoxelCount++;
            }
            SurfelCount++;
        }
        if (_voxels.Length < VoxelCount)
            _voxels = new uint[Math.Max(VoxelCount, _voxels.Length * 2)];
        if (_surfels.Length < SurfelCount)
            _surfels = new VoxelSurfel[Math.Max(SurfelCount, _surfels.Length * 2)];
        var (voxel, surfel) = (0, 0);
        for (var brick = 0; brick < VoxelScene.TopBricks; brick++)
        {
            var word = brick * VoxelScene.BrickWords;
            var mask = Bricks[word] | (ulong)Bricks[word + 1] << 32;
            if (mask == 0)
                continue;
            Bricks[word + 2] = (uint)voxel;
            VoxelScene.MarkParents(brick, Blocks, Top);
            for (; mask != 0; mask &= mask - 1)
            {
                var key = brick << 6 | BitOperations.TrailingZeroCount(mask);
                _next[key] = surfel;
                _voxels[voxel++] = (uint)surfel << VoxelScene.CountBits | _counts[key];
                surfel += _counts[key];
            }
        }
        foreach (ref readonly var part in parts)
        {
            if (_counts[part.Voxel] == 0)
                continue;
            _counts[part.Voxel]--;
            _surfels[_next[part.Voxel]++] = part with { Voxel = (uint)place << 18 | part.Voxel };
        }
    }
}
