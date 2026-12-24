using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Which probes of a <see cref="ProbeVolume"/> are baked and which are interpolated (D22 "多级密度"). The grid is cut into
/// bricks of <see cref="BrickCells"/>³ cells, and each brick takes one density level: at level L it has probes every 2^L
/// cells, the coarsest level that keeps every triangle more than one of its own cells away from the brick. Probes and
/// bricks sit on multiples of their size from the world origin, so grids of neighboring areas share their probes. Depends
/// on the geometry only.
/// <para>
/// A probe takes the finest level of the bricks that touch it and is baked when its coordinates are multiples of that
/// level's step; the others are trilinear between the baked corners of their cell (<see cref="Expand"/>). The corners are
/// always baked: they belong to the same brick.
/// </para>
/// </summary>
public sealed class ProbeBricks
{
    /// <summary>Finest cells of a brick along each axis; also the step of the coarsest level, so every level fits a brick.</summary>
    public const int BrickCells = 4;

    /// <summary>Finest spacing x1, x2 and x4.</summary>
    public const int MaxLevels = 3;

    /// <summary>Most probes of a graded grid once expanded (textures and arrays hold all of them), whatever the baked count.</summary>
    public const int MaxExpandedCount = 4_000_000;

    private readonly int _dimX;
    private readonly int _dimY;
    private readonly int _dimZ;
    private readonly byte[] _pointLevels;

    /// <param name="brickLevels">Level of every brick of the grid, x fastest, then y, then z.</param>
    public ProbeBricks(int dimX, int dimY, int dimZ, int levels, byte[] brickLevels)
    {
        if (levels is < 1 or > MaxLevels || dimX % BrickCells != 1 || dimY % BrickCells != 1 || dimZ % BrickCells != 1)
            throw new ArgumentException($"ProbeBricks: {dimX}x{dimY}x{dimZ} probes in {levels} level(s) is not a whole number of bricks");
        if (brickLevels.Length != BrickCount(dimX, dimY, dimZ) || brickLevels.Any(level => level >= levels))
            throw new ArgumentException($"ProbeBricks: {brickLevels.Length} brick level(s) do not fit {dimX}x{dimY}x{dimZ} probes in {levels} level(s)");
        (_dimX, _dimY, _dimZ) = (dimX, dimY, dimZ);
        Levels = levels;
        BrickLevels = brickLevels;
        _pointLevels = PointLevels();
        Baked = [.. Enumerable.Range(0, _pointLevels.Length).Where(IsBaked)];
    }

    private ProbeBricks(int dimX, int dimY, int dimZ, byte[] pointLevels)
    {
        (_dimX, _dimY, _dimZ) = (dimX, dimY, dimZ);
        Levels = MaxLevels;
        BrickLevels = [];
        _pointLevels = pointLevels;
        Baked = [];
    }

    /// <summary>
    /// A part cut out of a larger graded grid, for <see cref="ExpandAll"/> only. <paramref name="pointLevels"/> has the level of
    /// every probe (<see cref="Level"/>) and may be filled again for another part.
    /// </summary>
    public static ProbeBricks OfPoints(int dimX, int dimY, int dimZ, byte[] pointLevels) => new(dimX, dimY, dimZ, pointLevels);

    public int Levels { get; }

    public byte[] BrickLevels { get; }

    /// <summary>Indices of the baked probes in the volume, ascending.</summary>
    public int[] Baked { get; }

    public static long BrickCount(int dimX, int dimY, int dimZ) => (long)(dimX / BrickCells) * (dimY / BrickCells) * (dimZ / BrickCells);

    /// <summary>Levels between <paramref name="spacing"/> and <paramref name="maxSpacing"/> (x1, x2, x4): 1 = every probe is baked.</summary>
    public static int LevelsFor(float spacing, float maxSpacing)
    {
        var levels = 1;
        while (levels < MaxLevels && spacing * (1 << levels) <= maxSpacing * (1f + 1e-4f))
            levels++;
        return levels;
    }

    /// <summary>Level of probe <paramref name="index"/>: its distance to the next one is the finest spacing x 2^level.</summary>
    public int Level(int index) => _pointLevels[index];

    public bool IsBaked(int index)
    {
        var mask = (1 << _pointLevels[index]) - 1;
        return ((index % _dimX | index / _dimX % _dimY | index / (_dimX * _dimY)) & mask) == 0;
    }

    /// <summary>
    /// Graded grid over <paramref name="bounds"/>, grown to whole bricks. The spacing grows until at
    /// most <paramref name="maxCount"/> probes are baked and the expanded grid fits <see cref="MaxExpandedCount"/> and the
    /// 3D texture limit (<see cref="ProbeVolume.Layers"/>). Two bricks per axis are the smallest grid
    /// (the bounds may lie across the world origin): that one is taken whatever <paramref name="maxCount"/> says.
    /// </summary>
    public static ProbeVolume CreateGrid((Vector3 Min, Vector3 Max) bounds, float spacing, int levels, int maxCount, TriangleBvh bvh, TextWriter? log)
    {
        var requested = spacing;
        while (true)
        {
            var brick = spacing * BrickCells;
            var ((x0, y0, z0), (x1, y1, z1)) = Cover(bounds.Min, bounds.Max, spacing);
            var x = (x1 - x0) * BrickCells + 1;
            var y = (y1 - y0) * BrickCells + 1;
            var z = (z1 - z0) * BrickCells + 1;
            var longest = Math.Max(Math.Max(x, y), z * ProbeVolume.Layers);
            var share = MathF.Max(MathF.Cbrt((float)((double)x * y * z / MaxExpandedCount)), (float)longest / ProbeBaker.MaxAxisCount);
            if (share <= 1f)
            {
                var bricks = new ProbeBricks(x, y, z, levels, Grade((x0, y0, z0), (x1 - x0, y1 - y0, z1 - z0), spacing, levels, bvh));
                if (bricks.Baked.Length <= maxCount || Math.Max(x, Math.Max(y, z)) <= 2 * BrickCells + 1)
                {
                    if (spacing != requested)
                        log?.WriteLine($"probes: {requested:0.###} m spacing exceeds probe.max_count {maxCount}, {MaxExpandedCount} expanded probes or {ProbeBaker.MaxAxisCount} per axis; using {spacing:0.###} m");
                    return new ProbeVolume(new Vector3(x0, y0, z0) * brick, spacing, x, y, z, bricks);
                }
                share = MathF.Cbrt((float)bricks.Baked.Length / maxCount);
            }
            spacing *= MathF.Max(1.01f, share);
        }
    }

    /// <summary>
    /// Graded grid over the world bricks [<paramref name="first"/>, <paramref name="end"/>), or null when it would have more
    /// than <see cref="MaxExpandedCount"/> probes. For streamed worlds: the spacing never changes, and no texture holds it whole.
    /// </summary>
    public static ProbeVolume? TryCreateGrid((int X, int Y, int Z) first, (int X, int Y, int Z) end, float spacing, int levels, TriangleBvh bvh)
    {
        var (x, y, z) = (end.X - first.X, end.Y - first.Y, end.Z - first.Z);
        if (((long)x * BrickCells + 1) * ((long)y * BrickCells + 1) * ((long)z * BrickCells + 1) > MaxExpandedCount)
            return null;
        var (dimX, dimY, dimZ) = (x * BrickCells + 1, y * BrickCells + 1, z * BrickCells + 1);
        return new ProbeVolume(new Vector3(first.X, first.Y, first.Z) * (spacing * BrickCells), spacing, dimX, dimY, dimZ, new ProbeBricks(dimX, dimY, dimZ, levels, Grade(first, (x, y, z), spacing, levels, bvh)));
    }

    /// <summary>World bricks [first, end) that cover a box with <see cref="ProbeBaker.GridPadding"/>.</summary>
    public static ((int X, int Y, int Z) First, (int X, int Y, int Z) End) Cover(Vector3 min, Vector3 max, float spacing)
    {
        var brick = spacing * BrickCells;
        var (x0, x1) = Bricks(min.X, max.X, brick);
        var (y0, y1) = Bricks(min.Y, max.Y, brick);
        var (z0, z1) = Bricks(min.Z, max.Z, brick);
        return ((x0, y0, z0), (x1, y1, z1));
    }

    /// <summary>World bricks [first, last) that cover min..max with <see cref="ProbeBaker.GridPadding"/>.</summary>
    private static (int First, int Last) Bricks(float min, float max, float brick)
    {
        var first = (int)MathF.Floor((min - ProbeBaker.GridPadding) / brick);
        return (first, Math.Max((int)MathF.Ceiling((max + ProbeBaker.GridPadding) / brick), first + 1));
    }

    /// <summary>Per brick the coarsest level that has no triangle within one of its cells of the brick.</summary>
    private static byte[] Grade((int X, int Y, int Z) first, (int X, int Y, int Z) count, float spacing, int levels, TriangleBvh bvh)
    {
        var result = new byte[count.X * count.Y * count.Z];
        for (var brick = 0; brick < result.Length; brick++)
        {
            var min = new Vector3(first.X + brick % count.X, first.Y + brick / count.X % count.Y, first.Z + brick / (count.X * count.Y)) * (BrickCells * spacing);
            var max = min + new Vector3(BrickCells * spacing);
            var level = levels - 1;
            while (level > 0 && bvh.Overlaps(min - new Vector3(spacing * (1 << level)), max + new Vector3(spacing * (1 << level))))
                level--;
            result[brick] = (byte)level;
        }
        return result;
    }

    /// <summary>Per probe the finest level of the up to eight bricks it touches.</summary>
    private byte[] PointLevels()
    {
        var levels = new byte[_dimX * _dimY * _dimZ];
        Array.Fill(levels, byte.MaxValue);
        var bricksX = _dimX / BrickCells;
        var bricksY = _dimY / BrickCells;
        for (var brick = 0; brick < BrickLevels.Length; brick++)
        {
            var level = BrickLevels[brick];
            var x0 = brick % bricksX * BrickCells;
            var y0 = brick / bricksX % bricksY * BrickCells;
            var z0 = brick / (bricksX * bricksY) * BrickCells;
            for (var z = z0; z <= z0 + BrickCells; z++)
            {
                for (var y = y0; y <= y0 + BrickCells; y++)
                {
                    foreach (ref var point in levels.AsSpan(x0 + _dimX * (y + _dimY * z), BrickCells + 1))
                        point = Math.Min(point, level);
                }
            }
        }
        return levels;
    }

    /// <summary>
    /// Fills the interpolated probes of <paramref name="sh"/> from the baked ones: trilinear over the valid corners of the
    /// probe's cell, zero where the probe itself is not valid (<see cref="ExpandAux"/> comes first).
    /// </summary>
    public void Expand(ProbeVolume volume, float[] sh) => WorkerPool.Shared.Run(new ExpandJob(this, volume, sh), volume.Count, 1024);

    /// <summary>
    /// Fills AO, validity, <see cref="ProbeVolume.Walls"/> and the bounce row of the interpolated probes: valid when at least
    /// half of the corner weight is, the row of the corner that contributes most to it, with the weights of the corners that share it.
    /// </summary>
    public void ExpandAux(ProbeVolume volume) => WorkerPool.Shared.Run(new ExpandJob(this, volume, null), volume.Count, 1024);

    /// <summary><see cref="ExpandAux"/> and <see cref="Expand"/> for all coefficients of a small grid, on the calling thread.</summary>
    public void ExpandAll(ProbeVolume volume)
    {
        new ExpandJob(this, volume, null).Execute(0, volume.Count, 0);
        new ExpandJob(this, volume, volume.ShOpen).Execute(0, volume.Count, 0);
        new ExpandJob(this, volume, volume.Sky).Execute(0, volume.Count, 0);
        if (volume.HasTwoStates)
            new ExpandJob(this, volume, volume.ShClosed).Execute(0, volume.Count, 0);
    }

    /// <summary>Interpolates probes [start, end); writes only interpolated probes and reads only baked ones.</summary>
    private readonly struct ExpandJob(ProbeBricks bricks, ProbeVolume volume, float[]? sh) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            Span<int> corners = stackalloc int[8];
            Span<float> weights = stackalloc float[8];
            for (var index = start; index < end; index++)
            {
                if (bricks.IsBaked(index))
                    continue;
                var count = Corners(index, corners, weights);
                if (sh == null)
                    Aux(index, corners[..count], weights[..count]);
                else
                    Sh(sh, index, corners[..count], weights[..count]);
            }
        }

        /// <summary>The corners of the probe's cell that have a trilinear weight.</summary>
        private int Corners(int index, Span<int> corners, Span<float> weights)
        {
            var step = 1 << bricks.Level(index);
            var x = index % volume.DimX;
            var y = index / volume.DimX % volume.DimY;
            var z = index / (volume.DimX * volume.DimY);
            var (fx, fy, fz) = (x % step / (float)step, y % step / (float)step, z % step / (float)step);
            var origin = volume.Index(x - x % step, y - y % step, z - z % step);
            var count = 0;
            for (var corner = 0; corner < 8; corner++)
            {
                var (dx, dy, dz) = (corner & 1, (corner >> 1) & 1, corner >> 2);
                var weight = (dx == 1 ? fx : 1f - fx) * (dy == 1 ? fy : 1f - fy) * (dz == 1 ? fz : 1f - fz);
                if (weight <= 0f)
                    continue;
                corners[count] = origin + step * (dx + volume.DimX * (dy + volume.DimY * dz));
                weights[count++] = weight;
            }
            return count;
        }

        private void Sh(float[] values, int index, ReadOnlySpan<int> corners, ReadOnlySpan<float> weights)
        {
            var target = values.AsSpan(index * ProbeVolume.Coefficients, ProbeVolume.Coefficients);
            target.Clear();
            if (!volume.IsValid(index))
                return;
            var total = 0f;
            for (var i = 0; i < corners.Length; i++)
            {
                if (!volume.IsValid(corners[i]))
                    continue;
                total += weights[i];
                for (var c = 0; c < ProbeVolume.Coefficients; c++)
                    target[c] += values[corners[i] * ProbeVolume.Coefficients + c] * weights[i];
            }
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
                target[c] /= total;
        }

        private void Aux(int index, ReadOnlySpan<int> corners, ReadOnlySpan<float> weights)
        {
            var aux = volume.Aux;
            var target = aux.AsSpan(index * ProbeVolume.AuxBytes, ProbeVolume.AuxBytes);
            target.Clear();
            volume.Walls[index] = 0;
            var valid = 0f;
            var ao = 0f;
            var validAo = 0f;
            var best = -1;
            var bestWeight = 0f;
            for (var i = 0; i < corners.Length; i++)
            {
                var corner = corners[i] * ProbeVolume.AuxBytes;
                ao += aux[corner] * weights[i];
                if (!volume.IsValid(corners[i]))
                    continue;
                valid += weights[i];
                validAo += aux[corner] * weights[i];
                var rowWeight = aux[corner + 3] * weights[i];
                if (rowWeight > bestWeight)
                    (best, bestWeight) = (aux[corner + 2], rowWeight);
            }
            if (valid < 0.5f)
            {
                target[0] = (byte)MathF.Round(ao);
                return;
            }
            target[0] = (byte)MathF.Round(validAo / valid);
            target[1] = byte.MaxValue;
            volume.Walls[index] = uint.MaxValue;
            if (best < 0)
                return;
            var share = 0f;
            for (var i = 0; i < corners.Length; i++)
            {
                var corner = corners[i] * ProbeVolume.AuxBytes;
                if (volume.IsValid(corners[i]) && aux[corner + 2] == best)
                    share += aux[corner + 3] * weights[i];
            }
            target[2] = (byte)best;
            target[3] = (byte)MathF.Round(share / valid);
        }
    }
}
