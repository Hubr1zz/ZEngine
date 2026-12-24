using System.Numerics;

namespace ZEngine.Render;

/// <summary>Bounding sphere of a light or decal in world space; <see cref="Radius"/> 0 or less = reaches every cell (directional lights).</summary>
public readonly record struct ClusterSphere(Vector3 Center, float Radius);

/// <summary>
/// The cluster grid lights and decals share (预研规划 第 5 节 P1 聚簇贴花, docs/渲染收尾.md 第 4 节): the view frustum cut
/// into <see cref="SizeX"/> x <see cref="SizeY"/> screen tiles and <see cref="SizeZ"/> depth slices (exponential between
/// near and far, the last slice also holds everything beyond far). <see cref="Build"/> runs on the CPU once per frame and
/// fills one table: per cell (offset, light count | decal count &lt;&lt; 16) into <see cref="Items"/>, where the cell's
/// light indices come first (ascending, so the lighting sum keeps its order) and its decal indices after them.
/// cluster.wgsl finds the cell of a pixel with the same formulas; the ranges written here are widened by
/// <see cref="PixelMargin"/> pixels and <see cref="DepthMargin"/> so jitter and rounding never miss an item.
/// </summary>
public sealed class ClusterGrid
{
    public const int SizeX = 16;
    public const int SizeY = 9;
    public const int SizeZ = 24;
    public const int CellCount = SizeX * SizeY * SizeZ;
    public const int MaxItems = 1 << 18;
    public const float PixelMargin = 2f;
    public const float DepthMargin = 1e-3f;

    private readonly int[] _lightCounts = new int[CellCount];
    private readonly int[] _decalCounts = new int[CellCount];
    private readonly int[] _cursors = new int[CellCount];
    private CellRange[] _ranges = [];

    /// <summary>Two values per cell: offset into <see cref="Items"/>, light count | decal count &lt;&lt; 16.</summary>
    public uint[] Cells { get; } = new uint[CellCount * 2];

    /// <summary>Light indices then decal indices of each cell; the first <see cref="ItemCount"/> entries are valid.</summary>
    public uint[] Items { get; } = new uint[MaxItems];

    public int ItemCount { get; private set; }

    /// <summary>Entries that did not fit <see cref="MaxItems"/> in the last build (0 in any sane scene).</summary>
    public int Dropped { get; private set; }

    /// <summary>Depth slice of a view depth (m in front of the camera); the shader mirror is cluster_cell.</summary>
    public static int Slice(float depth, float near, float far)
    {
        var slice = MathF.Floor(MathF.Log(MathF.Max(depth, near) / near) * SliceScale(near, far));
        return (int)Math.Clamp(slice, 0f, SizeZ - 1);
    }

    /// <summary>Slices per unit of ln(depth / near).</summary>
    public static float SliceScale(float near, float far) => SizeZ / MathF.Log(far / near);

    public static int CellIndex(int x, int y, int slice) => (slice * SizeY + y) * SizeX + x;

    /// <summary>Lights and decals of the cell, in the order the shader walks them.</summary>
    public (uint[] Lights, uint[] Decals) Cell(int index)
    {
        var offset = (int)Cells[index * 2];
        var lights = (int)(Cells[index * 2 + 1] & 0xFFFF);
        var decals = (int)(Cells[index * 2 + 1] >> 16);
        return (Items.AsSpan(offset, lights).ToArray(), Items.AsSpan(offset + lights, decals).ToArray());
    }

    /// <summary>
    /// Cells a sphere can touch: tile range from the tangent lines of the sphere through the camera, slice range from its
    /// depth extent; null when it is behind the camera. <paramref name="view"/> and <paramref name="projection"/> are the
    /// unjittered camera matrices (System.Numerics conventions: row vectors, the camera looks down -Z).
    /// </summary>
    public static CellRange? Range(ClusterSphere sphere, Matrix4x4 view, Matrix4x4 projection, float near, float far, Vector2 viewport)
    {
        if (sphere.Radius <= 0f)
            return new CellRange(0, SizeX - 1, 0, SizeY - 1, 0, SizeZ - 1);
        var center = Vector3.Transform(sphere.Center, view);
        var depth = -center.Z;
        var radius = sphere.Radius;
        if (depth + radius < near)
            return null;
        var slice0 = Slice((depth - radius) * (1f - DepthMargin), near, far);
        var slice1 = Slice((depth + radius) * (1f + DepthMargin), near, far);
        var (x0, x1) = (0, SizeX - 1);
        var (y0, y1) = (0, SizeY - 1);
        // A sphere that reaches the camera plane covers an unbounded part of the screen: keep every tile.
        if (depth - radius > near)
        {
            var (left, right) = TangentBounds(center.X, depth, radius);
            var (bottom, top) = TangentBounds(center.Y, depth, radius);
            var px0 = (left * projection.M11 * 0.5f + 0.5f) * viewport.X - PixelMargin;
            var px1 = (right * projection.M11 * 0.5f + 0.5f) * viewport.X + PixelMargin;
            var py0 = (0.5f - top * projection.M22 * 0.5f) * viewport.Y - PixelMargin;
            var py1 = (0.5f - bottom * projection.M22 * 0.5f) * viewport.Y + PixelMargin;
            if (px1 < 0f || py1 < 0f || px0 >= viewport.X || py0 >= viewport.Y)
                return null;
            x0 = Tile(px0, viewport.X, SizeX);
            x1 = Tile(px1, viewport.X, SizeX);
            y0 = Tile(py0, viewport.Y, SizeY);
            y1 = Tile(py1, viewport.Y, SizeY);
        }
        return new CellRange(x0, x1, y0, y1, slice0, slice1);
    }

    /// <summary>
    /// Rebuilds the table for this frame. A light or decal whose index is <paramref name="everywhere"/> (the main light,
    /// whose shadow the wet sheen reads on every pixel) goes into every cell whatever its sphere.
    /// </summary>
    public void Build(Matrix4x4 view, Matrix4x4 projection, float near, float far, Vector2 viewport, ReadOnlySpan<ClusterSphere> lights, ReadOnlySpan<ClusterSphere> decals, int everywhere = -1)
    {
        var total = lights.Length + decals.Length;
        if (_ranges.Length < total)
            _ranges = new CellRange[total];
        Array.Clear(_lightCounts);
        Array.Clear(_decalCounts);
        for (var i = 0; i < total; i++)
        {
            var sphere = i < lights.Length ? lights[i] : decals[i - lights.Length];
            if (i == everywhere)
                sphere = sphere with { Radius = 0f };
            var range = Range(sphere, view, projection, near, far, viewport) ?? CellRange.Empty;
            _ranges[i] = range;
            var counts = i < lights.Length ? _lightCounts : _decalCounts;
            for (var z = range.Slice0; z <= range.Slice1; z++)
            {
                for (var y = range.Y0; y <= range.Y1; y++)
                {
                    var row = CellIndex(0, y, z);
                    for (var x = range.X0; x <= range.X1; x++)
                        counts[row + x]++;
                }
            }
        }
        var offset = 0;
        Dropped = 0;
        for (var cell = 0; cell < CellCount; cell++)
        {
            var lightCount = Math.Min(_lightCounts[cell], Math.Min(MaxItems - offset, 0xFFFF));
            var decalCount = Math.Min(_decalCounts[cell], Math.Min(MaxItems - offset - lightCount, 0xFFFF));
            Dropped += _lightCounts[cell] - lightCount + _decalCounts[cell] - decalCount;
            _lightCounts[cell] = lightCount;
            _decalCounts[cell] = decalCount;
            Cells[cell * 2] = (uint)offset;
            Cells[cell * 2 + 1] = (uint)lightCount | ((uint)decalCount << 16);
            _cursors[cell] = offset;
            offset += lightCount + decalCount;
        }
        ItemCount = offset;
        Fill(0, lights.Length, 0, _lightCounts);
        Fill(lights.Length, total, lights.Length, _decalCounts);
    }

    /// <summary>Writes the indices of items [first, end) into their cells; <paramref name="room"/> = entries each cell still takes.</summary>
    private void Fill(int first, int end, int indexBase, int[] room)
    {
        for (var i = first; i < end; i++)
        {
            var range = _ranges[i];
            for (var z = range.Slice0; z <= range.Slice1; z++)
            {
                for (var y = range.Y0; y <= range.Y1; y++)
                {
                    var row = CellIndex(0, y, z);
                    for (var x = range.X0; x <= range.X1; x++)
                    {
                        if (room[row + x] == 0)
                            continue;
                        room[row + x]--;
                        Items[_cursors[row + x]++] = (uint)(i - indexBase);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Range of coordinate / depth over a circle of <paramref name="radius"/> at (<paramref name="coordinate"/>,
    /// <paramref name="depth"/>) seen from the origin (depth above radius): the slopes of its two tangent lines.
    /// </summary>
    private static (float Low, float High) TangentBounds(float coordinate, float depth, float radius)
    {
        var tangent = MathF.Sqrt(MathF.Max(coordinate * coordinate + depth * depth - radius * radius, 0f));
        var low = (coordinate * tangent - radius * depth) / (depth * tangent + radius * coordinate);
        var high = (coordinate * tangent + radius * depth) / MathF.Max(depth * tangent - radius * coordinate, 1e-6f);
        return (low, high);
    }

    private static int Tile(float pixel, float size, int tiles) => (int)Math.Clamp(MathF.Floor(pixel / size * tiles), 0f, tiles - 1);
}

/// <summary>Inclusive cell range of an item in the <see cref="ClusterGrid"/>.</summary>
public readonly record struct CellRange(int X0, int X1, int Y0, int Y1, int Slice0, int Slice1)
{
    /// <summary>A range no loop enters.</summary>
    public static CellRange Empty => new(0, -1, 0, -1, 0, -1);
}
