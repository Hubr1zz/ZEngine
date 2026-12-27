using System.Numerics;

namespace ZEngine.Render;

/// <summary>An eave found on the rain map (上面湿、下面空): a segment just outside a height step, where drips fall from.</summary>
/// <param name="Floor">Lowest surface the drips can land on.</param>
public readonly record struct RainEave(Vector3 A, Vector3 B, float Floor)
{
    public float Length => Vector3.Distance(A, B);
}

/// <summary>
/// Rain map (docs/雨淋潮湿.md 第 4 节): the highest scene surface over each cell of a grid on the rain projection plane,
/// rasterized on the CPU from the scene triangles and the water at rest when the scene loads (derived data, never saved). A world point p falls
/// in cell ((p.x + p.y tilt.x - origin.x) / cell, (p.z + p.y tilt.y - origin.y) / cell) (where a drop through p
/// lands at height 0) and is in the rain when it is not
/// below that height. A second channel holds the puddle potential (lowness, flatness and the author mask), and
/// <see cref="Eaves"/> lists the height steps that drip after the rain.
/// </summary>
public sealed class RainMap
{
    /// <summary>Height of a cell no triangle covers (open sky). Finite, so the shader's bilinear weights stay finite.</summary>
    public const float Empty = -1e6f;
    public const int MaxEaves = 64;
    /// <summary>Eave grouping block (m): each block and direction gives at most one segment.</summary>
    public const float EaveBlock = 2f;
    /// <summary>Distance (m) the drip line sits outside the step and below its top.</summary>
    public const float EaveOffset = 0.03f;

    private RainMap(Vector2 origin, float cell, int width, int height, Vector2 tilt, float[] heights, float[] potential, IReadOnlyList<RainEave> eaves)
    {
        Origin = origin;
        Cell = cell;
        Width = width;
        Height = height;
        Tilt = tilt;
        Heights = heights;
        Potential = potential;
        Eaves = eaves;
    }

    /// <summary>Projection-plane coordinates of the corner of cell (0, 0).</summary>
    public Vector2 Origin { get; }
    public float Cell { get; }
    public int Width { get; }
    public int Height { get; }
    public Vector2 Tilt { get; }
    /// <summary>Row-major (x fastest) top surface heights, <see cref="Empty"/> where nothing covers the cell.</summary>
    public float[] Heights { get; }
    /// <summary>What the texture holds in place of the puddle potential of a cell under water. Same as RAIN_FLOODED in rain_map.wgsl.</summary>
    public const float Flooded = -1f;

    /// <summary>Row-major puddle potential 0..1, <see cref="Flooded"/> where the height is that of the water.</summary>
    public float[] Potential { get; }
    public IReadOnlyList<RainEave> Eaves { get; }

    /// <summary>Projection-plane coordinates of a world point.</summary>
    public static Vector2 Project(Vector3 p, Vector2 tilt) => new(p.X + p.Y * tilt.X, p.Z + p.Y * tilt.Y);

    /// <summary>Top height of the cell under world point <paramref name="p"/> (nearest cell), <see cref="Empty"/> outside the grid.</summary>
    public float HeightAt(Vector3 p)
    {
        var (x, y) = CellOf(p);
        if (x < 0 || y < 0 || x >= Width || y >= Height)
            return Empty;
        return Heights[y * Width + x];
    }

    /// <summary>Puddle potential of the cell under <paramref name="p"/>, 0 outside the grid.</summary>
    public float PotentialAt(Vector3 p)
    {
        var (x, y) = CellOf(p);
        if (x < 0 || y < 0 || x >= Width || y >= Height)
            return 0f;
        return MathF.Max(Potential[y * Width + x], 0f);
    }

    /// <summary>True when nothing above <paramref name="p"/> (more than <paramref name="bias"/>) blocks the rain.</summary>
    public bool IsExposed(Vector3 p, float bias) => p.Y + bias >= HeightAt(p);

    private (int X, int Y) CellOf(Vector3 p)
    {
        var q = (Project(p, Tilt) - Origin) / Cell;
        return ((int)MathF.Floor(q.X), (int)MathF.Floor(q.Y));
    }

    /// <summary>
    /// Rasterizes the scene's mesh instances and its water. Excluded: foliage cards, which do not stop rain, and scripted
    /// movers, which are not where the map would keep them.
    /// </summary>
    public static RainMap Build(Scene scene, RainSettings settings)
    {
        var triangles = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        var movers = scene.Movers.Select(mover => mover.Instance).ToHashSet();
        for (var k = 0; k < scene.Instances.Count; k++)
        {
            if (movers.Contains(k))
                continue;
            var instance = scene.Instances[k];
            if (instance.MaterialIndex >= 0 && instance.MaterialIndex < scene.Materials.Count && scene.Materials[instance.MaterialIndex].Foliage)
                continue;
            var mesh = scene.Meshes[instance.MeshIndex];
            var v = mesh.Vertices;
            var idx = mesh.Indices;
            for (var i = 0; i + 2 < idx.Length; i += 3)
                triangles.Add((Vertex(v, idx[i], instance.World), Vertex(v, idx[i + 1], instance.World), Vertex(v, idx[i + 2], instance.World)));
        }
        return Build(triangles, settings, scene.Water);
    }

    internal static Vector3 Vertex(float[] vertices, uint index, Matrix4x4 world)
    {
        var o = (int)index * Mesh.FloatsPerVertex;
        return Vector3.Transform(new Vector3(vertices[o], vertices[o + 1], vertices[o + 2]), world);
    }

    /// <summary>Rasterizes world-space triangles, then the water (the testable core of <see cref="Build(Scene, RainSettings)"/>).</summary>
    public static RainMap Build(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> triangles, RainSettings settings, WaterPatch? water = null)
    {
        var tilt = settings.Tilt;
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var (a, b, c) in triangles)
        {
            foreach (var p in (ReadOnlySpan<Vector3>)[a, b, c])
            {
                var q = Project(p, tilt);
                min = Vector2.Min(min, q);
                max = Vector2.Max(max, q);
            }
        }
        if (triangles.Count == 0)
        {
            min = Vector2.Zero;
            max = Vector2.One;
        }
        min -= Vector2.One;
        max += Vector2.One;
        var cell = MathF.Max(settings.Cell, MathF.Max(max.X - min.X, max.Y - min.Y) / RainSettings.MaxCells);
        var width = Math.Clamp((int)MathF.Ceiling((max.X - min.X) / cell), 2, RainSettings.MaxCells);
        var height = Math.Clamp((int)MathF.Ceiling((max.Y - min.Y) / cell), 2, RainSettings.MaxCells);
        var heights = new float[width * height];
        Array.Fill(heights, Empty);
        foreach (var (a, b, c) in triangles)
            Rasterize(heights, width, height, min, cell, tilt, a, b, c);
        var flooded = new List<int>();
        if (water != null)
            Flood(heights, width, min, cell, tilt, water, flooded);
        var potential = new float[heights.Length];
        ComputePotential(heights, potential, width, height, cell, settings, 0);
        var eaves = new List<RainEave>();
        FindEaves(heights, width, height, 0, min, cell, tilt, settings.DripDrop, new EaveGroup[EaveGroups(width, height, cell)], eaves);
        // Stable: longest first, ties keep the block order.
        eaves = [.. eaves.OrderByDescending(eave => eave.Length).Take(MaxEaves)];
        var map = new RainMap(min, cell, width, height, tilt, heights, potential, eaves);
        ApplyMasks(settings.PuddleMasks, heights, potential, width, min, cell, tilt);
        foreach (var i in flooded)
            potential[i] = Flooded;
        return map;
    }

    /// <summary>
    /// Raises the cells whose top surface lies under water to the level of the water at rest, so the rain ends there and the
    /// bed is sheltered; <paramref name="flooded"/> gets their indices (no puddles there).
    /// </summary>
    private static void Flood(float[] heights, int width, Vector2 origin, float cell, Vector2 tilt, WaterPatch water, List<int> flooded)
    {
        var level = water.Level;
        for (var i = 0; i < heights.Length; i++)
        {
            if (heights[i] >= level)
                continue;
            var point = World(new Vector2(i % width + 0.5f, i / width + 0.5f), level, origin, cell, tilt);
            if (!water.Covers(point.X, point.Z))
                continue;
            heights[i] = level;
            flooded.Add(i);
        }
    }

    /// <summary>Raises the cells under a triangle to its height; <paramref name="origin"/> is the projection-plane corner of cell (0, 0).</summary>
    internal static void Rasterize(float[] heights, int width, int height, Vector2 origin, float cell, Vector2 tilt, Vector3 a, Vector3 b, Vector3 c)
    {
        var pa = (Project(a, tilt) - origin) / cell;
        var pb = (Project(b, tilt) - origin) / cell;
        var pc = (Project(c, tilt) - origin) / cell;
        var area = Cross(pb - pa, pc - pa);
        // Edge-on triangles (walls seen from above) cover no cell centre; their top edge is caught by the faces next to it.
        if (MathF.Abs(area) < 1e-8f)
            return;
        var x0 = Math.Max((int)MathF.Floor(MathF.Min(pa.X, MathF.Min(pb.X, pc.X))), 0);
        var x1 = Math.Min((int)MathF.Ceiling(MathF.Max(pa.X, MathF.Max(pb.X, pc.X))), width - 1);
        var y0 = Math.Max((int)MathF.Floor(MathF.Min(pa.Y, MathF.Min(pb.Y, pc.Y))), 0);
        var y1 = Math.Min((int)MathF.Ceiling(MathF.Max(pa.Y, MathF.Max(pb.Y, pc.Y))), height - 1);
        var inverse = 1f / area;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                var wa = Cross(pb - p, pc - p) * inverse;
                var wb = Cross(pc - p, pa - p) * inverse;
                var wc = 1f - wa - wb;
                if (wa < -1e-5f || wb < -1e-5f || wc < -1e-5f)
                    continue;
                var h = wa * a.Y + wb * b.Y + wc * c.Y;
                var i = y * width + x;
                if (h > heights[i])
                    heights[i] = h;
            }
        }
    }

    private static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    /// <summary>
    /// Lowness (mean height of 24 ring samples within puddle_radius minus own height, each difference clamped to ±4 x
    /// puddle_depth so a nearby roof does not count) over puddle_depth, plus puddle_flat, on cells whose steepest neighbour
    /// step is within puddle_slope; then the author mask discs.
    /// </summary>
    /// <param name="border">Cells along the edge that only serve as neighbours and get no potential.</param>
    internal static void ComputePotential(float[] heights, float[] potential, int width, int height, float cell, RainSettings settings, int border)
    {
        Array.Clear(potential);
        var clamp = 4f * settings.PuddleDepth;
        var maxStep = settings.PuddleSlope * cell;
        for (var y = border; y < height - border; y++)
        {
            for (var x = border; x < width - border; x++)
            {
                var h = heights[y * width + x];
                if (h <= Empty)
                    continue;
                if (Step(heights, width, height, x, y, h) > maxStep)
                    continue;
                var sum = 0f;
                var count = 0;
                for (var ring = 1; ring <= 3; ring++)
                {
                    var r = settings.PuddleRadius * ring / 3f / cell;
                    for (var k = 0; k < 8; k++)
                    {
                        var angle = k * MathF.PI / 4f;
                        var sx = (int)MathF.Round(x + MathF.Cos(angle) * r);
                        var sy = (int)MathF.Round(y + MathF.Sin(angle) * r);
                        if (sx < 0 || sy < 0 || sx >= width || sy >= height)
                            continue;
                        var hn = heights[sy * width + sx];
                        if (hn <= Empty)
                            continue;
                        sum += Math.Clamp(hn - h, -clamp, clamp);
                        count++;
                    }
                }
                var lowness = count > 0 ? sum / count : 0f;
                potential[y * width + x] = Math.Clamp(settings.PuddleFlat + lowness / settings.PuddleDepth, 0f, 1f);
            }
        }
    }

    /// <summary>Largest absolute height step to a covered 4-neighbour.</summary>
    private static float Step(float[] heights, int width, int height, int x, int y, float h)
    {
        var step = 0f;
        foreach (var (dx, dy) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
        {
            var nx = x + dx;
            var ny = y + dy;
            if (nx < 0 || ny < 0 || nx >= width || ny >= height)
                continue;
            var hn = heights[ny * width + nx];
            if (hn <= Empty)
                continue;
            step = MathF.Max(step, MathF.Abs(hn - h));
        }
        return step;
    }

    /// <summary>Adds the author mask discs (x, z, radius, delta; soft over the outer 20 %) and clamps to 0..1.</summary>
    internal static void ApplyMasks(IReadOnlyList<Vector4> masks, float[] heights, float[] potential, int width, Vector2 origin, float cell, Vector2 tilt)
    {
        if (masks.Count == 0)
            return;
        var lowest = float.MaxValue;
        var highest = float.MinValue;
        foreach (var h in heights)
        {
            if (h <= Empty)
                continue;
            lowest = MathF.Min(lowest, h);
            highest = MathF.Max(highest, h);
        }
        if (lowest > highest)
            return;
        var depth = heights.Length / width;
        foreach (var mask in masks)
        {
            // Cells the disc can reach at the heights there are, with one to spare for rounding.
            var center = new Vector2(mask.X, mask.Y);
            var from = (center + Vector2.Min(lowest * tilt, highest * tilt) - new Vector2(mask.Z) - origin) / cell;
            var to = (center + Vector2.Max(lowest * tilt, highest * tilt) + new Vector2(mask.Z) - origin) / cell;
            var x1 = Math.Min((int)MathF.Ceiling(to.X) + 1, width);
            var y1 = Math.Min((int)MathF.Ceiling(to.Y) + 1, depth);
            for (var y = Math.Max((int)MathF.Floor(from.Y) - 1, 0); y < y1; y++)
            {
                for (var x = Math.Max((int)MathF.Floor(from.X) - 1, 0); x < x1; x++)
                {
                    var i = y * width + x;
                    if (heights[i] <= Empty)
                        continue;
                    // The disc is in world x, z at the cell's own height.
                    var q = origin + new Vector2(x + 0.5f, y + 0.5f) * cell;
                    var world = new Vector2(q.X - heights[i] * tilt.X, q.Y - heights[i] * tilt.Y);
                    var d = Vector2.Distance(world, new Vector2(mask.X, mask.Y)) / mask.Z;
                    if (d >= 1f)
                        continue;
                    var weight = Math.Clamp((1f - d) / 0.2f, 0f, 1f);
                    potential[i] = Math.Clamp(potential[i] + mask.W * weight, 0f, 1f);
                }
            }
        }
    }

    /// <summary>The steps of one block and direction while <see cref="FindEaves"/> collects them.</summary>
    internal struct EaveGroup
    {
        public float Min;
        public float Max;
        public float Across;
        public float Top;
        public float Floor;
        public int Count;
    }

    private static int BlockCells(float cell) => Math.Max((int)MathF.Round(EaveBlock / cell), 1);

    /// <summary>Length of the working memory <see cref="FindEaves"/> needs for so many cells.</summary>
    internal static int EaveGroups(int width, int height, float cell)
    {
        var block = BlockCells(cell);
        return ((width - 1) / block + 1) * ((height - 1) / block + 1) * 4;
    }

    /// <summary>
    /// Adds the height steps larger than <paramref name="drop"/> from a cell to a covered 4-neighbour,
    /// grouped by <see cref="EaveBlock"/> block and direction into segments.
    /// </summary>
    /// <param name="border">Cells along the edge that only serve as neighbours.</param>
    internal static void FindEaves(float[] heights, int width, int height, int border, Vector2 origin, float cell, Vector2 tilt, float drop, EaveGroup[] groups, List<RainEave> eaves)
    {
        Array.Clear(groups);
        var block = BlockCells(cell);
        var rows = (height - 2 * border - 1) / block + 1;
        ReadOnlySpan<(int Dx, int Dy)> directions = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        for (var y = border; y < height - border; y++)
        {
            for (var x = border; x < width - border; x++)
            {
                var h = heights[y * width + x];
                if (h <= Empty)
                    continue;
                for (var dir = 0; dir < 4; dir++)
                {
                    var (dx, dy) = directions[dir];
                    var nx = x + dx;
                    var ny = y + dy;
                    // Only steps down onto something: the outer rim of the scene (ground edge over the void) does not drip.
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height)
                        continue;
                    var hn = heights[ny * width + nx];
                    if (hn <= Empty || h - hn <= drop)
                        continue;
                    // Along: the coordinate parallel to the step; across: the boundary coordinate, pushed outward.
                    var along = dx != 0 ? y + 0.5f : x + 0.5f;
                    var across = dx != 0 ? x + 0.5f + dx * 0.5f : y + 0.5f + dy * 0.5f;
                    across += (dx + dy) * EaveOffset / cell;
                    ref var g = ref groups[((x - border) / block * rows + (y - border) / block) * 4 + dir];
                    if (g.Count == 0)
                        g = new EaveGroup { Min = float.MaxValue, Max = float.MinValue, Floor = float.MaxValue };
                    g.Min = MathF.Min(g.Min, along - 0.5f);
                    g.Max = MathF.Max(g.Max, along + 0.5f);
                    g.Across += across;
                    g.Top += h;
                    g.Floor = MathF.Min(g.Floor, hn);
                    g.Count++;
                }
            }
        }
        for (var i = 0; i < groups.Length; i++)
        {
            var g = groups[i];
            if (g.Count == 0)
                continue;
            var isAlongY = directions[i % 4].Dx != 0;
            var across = g.Across / g.Count;
            var top = g.Top / g.Count - EaveOffset;
            var a = isAlongY ? new Vector2(across, g.Min) : new Vector2(g.Min, across);
            var b = isAlongY ? new Vector2(across, g.Max) : new Vector2(g.Max, across);
            eaves.Add(new RainEave(World(a, top, origin, cell, tilt), World(b, top, origin, cell, tilt), g.Floor));
        }
    }

    private static Vector3 World(Vector2 cellCoord, float y, Vector2 origin, float cell, Vector2 tilt)
    {
        var q = origin + cellCoord * cell;
        return new Vector3(q.X - y * tilt.X, y, q.Y - y * tilt.Y);
    }

    /// <summary>Interleaved height, potential pairs for the RG32Float texture.</summary>
    public float[] Texels()
    {
        var texels = new float[Heights.Length * 2];
        for (var i = 0; i < Heights.Length; i++)
        {
            texels[2 * i] = Heights[i];
            texels[2 * i + 1] = Potential[i];
        }
        return texels;
    }
}
