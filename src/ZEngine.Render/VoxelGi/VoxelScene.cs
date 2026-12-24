using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>What a voxel surface does with light: reflectance or emission (raw physical units, as in <see cref="ProbeBaker"/>).</summary>
/// <param name="Reflect">Albedo of a surface, or the radiance of a lamp when <paramref name="Emissive"/>.</param>
/// <param name="Sky">Radiance under a sky of 1 (sky panels), 0 for everything else.</param>
public readonly record struct VoxelMaterial(float Reflect, float Sky, bool Emissive);

/// <summary>
/// A piece of surface in one voxel, 16 bytes (voxel_gi_common.wgsl): all triangles of the voxel that face the same of the
/// six axis directions become one plane, so the two sides of a wall thinner than a voxel stay apart.
/// </summary>
/// <param name="Place">Area-weighted center in the voxel (moved out from under other surfaces), 9 bits per axis; bit 27 casts shadows, 28 double-sided, 29 emissive.</param>
/// <param name="Normal">Octahedral normal, 2 x snorm16.</param>
/// <param name="Light">Square root of the reflectance as unorm8, then the box in the voxel that the surface reaches (3 x 4 bits
/// lowest, 3 x 4 bits highest). Emissive: <see cref="VoxelMaterial"/> as two halves, emission and sky, and no box.</param>
/// <param name="Voxel">Brick index x 64 + bit of the voxel in its brick.</param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct VoxelSurfel(uint Place, uint Normal, uint Light, uint Voxel)
{
    public const uint CastsShadow = 1u << 27;
    public const uint DoubleSided = 1u << 28;
    public const uint Emissive = 1u << 29;
}

/// <summary>An emissive triangle that is partly outside the voxels, such as a sky backdrop (FarTriangle in voxel_gi_common.wgsl).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct FarTriangle(in BvhTriangle triangle, uint light)
{
    public readonly Vector3 Corner = triangle.A;
    public readonly uint Light = light;
    public readonly Vector3 Edge1 = triangle.B - triangle.A;
    private readonly uint _pad0;
    public readonly Vector3 Edge2 = triangle.C - triangle.A;
    private readonly uint _pad1;
}

/// <summary>Closest surfel along a ray: distance in meters, index, whether its front was hit.</summary>
public readonly record struct VoxelHit(float Distance, int Surfel, bool Front);

/// <summary>
/// Sparse voxels of a scene for tracing rays with a hierarchical DDA (D22, real-time probes). Occupancy has three levels
/// of 64-bit masks, each bit a 4x4x4 step finer: tops of 64 voxels, blocks of 16, bricks of 4. A brick also knows how many
/// occupied voxels come before it, so the voxel records need no page table. The bricks and blocks of a top lie together, so
/// a streamed world can replace one top (<see cref="BuildTop"/>). An occupied voxel holds up to six <see cref="VoxelSurfel"/>s; a ray hits a voxel only where it crosses one of their planes, which keeps surfaces at their
/// true depth and stops a surface from shadowing itself. Built on the CPU, deterministic; <see cref="Trace"/> mirrors
/// voxel_trace of voxel_gi_common.wgsl.
/// </summary>
public sealed class VoxelScene
{
    public const int BrickWords = 3;
    public const int MaskWords = 2;
    public const int TopVoxels = 64;

    /// <summary>Bricks and blocks of a top.</summary>
    public const int TopBricks = 4096;
    public const int TopBlocks = 64;

    /// <summary>A voxel record is its first surfel shifted by this, plus their number: six per region that reaches into the voxel (<see cref="MaxSurfels"/> at most).</summary>
    public const int CountBits = 4;
    public const int MaxSurfels = (1 << CountBits) - 1;

    /// <summary>A plane also counts this far outside its voxel (voxels), so that rays cannot slip between tilted neighbors.</summary>
    public const float PlaneSlack = 0.1f;

    /// <summary>A surface also counts this far outside its box in the voxel (voxels). The box keeps edges in place: slits stay as wide as they are.</summary>
    public const float EdgeSlack = 0.05f;

    /// <summary>Highest size of the occupancy and surfel buffers (default maxStorageBufferBindingSize); larger scenes get larger voxels.</summary>
    public const long MaxBufferBytes = 128L << 20;

    /// <summary>The grid starts this share of a voxel off whole multiples of the voxel size: surfaces at round coordinates would lie on voxel borders and count twice.</summary>
    public const float GridShift = 0.37f;

    private const float MinArea = 1e-5f;
    private const int MaxSteps = 4096;

    private VoxelScene(Vector3 origin, float size, (int X, int Y, int Z) tops)
    {
        Origin = origin;
        Size = size;
        Tops = tops;
        BrickCount = tops.X * tops.Y * tops.Z * TopBricks;
        BlockOffset = BrickCount * BrickWords;
        TopOffset = BlockOffset + tops.X * tops.Y * tops.Z * TopBlocks * MaskWords;
        Occupancy = new uint[TopOffset + tops.X * tops.Y * tops.Z * MaskWords];
        Voxels = [];
        Surfels = [];
        FarTriangles = [];
    }

    public Vector3 Origin { get; }

    /// <summary>Edge of a voxel in meters.</summary>
    public float Size { get; }

    /// <summary>Cells of 64 voxels per axis.</summary>
    public (int X, int Y, int Z) Tops { get; }

    public int BrickCount { get; }

    /// <summary>Word offset of the block masks in <see cref="Occupancy"/>.</summary>
    public int BlockOffset { get; }

    /// <summary>Word offset of the top masks in <see cref="Occupancy"/>.</summary>
    public int TopOffset { get; }

    /// <summary>Per brick its mask (2 words) and first voxel record; then the block masks, then the top masks.</summary>
    public uint[] Occupancy { get; }

    /// <summary>Per occupied voxel its first surfel &lt;&lt; <see cref="CountBits"/> | number of surfels, in the order of the bricks and bits.</summary>
    public uint[] Voxels { get; private set; }

    public VoxelSurfel[] Surfels { get; private set; }

    /// <summary>Emissive triangles that reach out of the grid; they are not in the voxels.</summary>
    public FarTriangle[] FarTriangles { get; private set; }

    /// <summary>Voxelizes <paramref name="triangles"/>. Only emissive ones may reach out of <paramref name="bounds"/> (<see cref="FarTriangles"/>); the voxels grow from <paramref name="size"/> until the buffers fit <see cref="MaxBufferBytes"/>.</summary>
    public static VoxelScene Build(IReadOnlyList<BvhTriangle> triangles, VoxelMaterial[] materials, (Vector3 Min, Vector3 Max) bounds, float size, TextWriter? log = null)
    {
        var near = new List<BvhTriangle>(triangles.Count);
        var far = new List<FarTriangle>();
        foreach (var triangle in triangles)
        {
            var material = materials[triangle.Material];
            var (min, max) = (Vector3.Min(triangle.A, Vector3.Min(triangle.B, triangle.C)), Vector3.Max(triangle.A, Vector3.Max(triangle.B, triangle.C)));
            if (material.Emissive && (min != Vector3.Max(min, bounds.Min) || max != Vector3.Min(max, bounds.Max)))
                far.Add(new FarTriangle(triangle, PackLight(material)));
            else
                near.Add(triangle);
        }
        if (far.Count > 256)
            log?.WriteLine($"voxels: {far.Count} emissive triangles reach out of the scene; every ray tests each of them");
        while (true)
        {
            var origin = bounds.Min - new Vector3((1f + GridShift) * size);
            var cells = (bounds.Max - origin) / (size * TopVoxels);
            var tops = ((int)MathF.Floor(cells.X) + 1, (int)MathF.Floor(cells.Y) + 1, (int)MathF.Floor(cells.Z) + 1);
            var bytes = (long)tops.Item1 * tops.Item2 * tops.Item3 * (TopBricks * BrickWords + TopBlocks * MaskWords + MaskWords) * sizeof(uint);
            if (bytes <= MaxBufferBytes)
            {
                var scene = new VoxelScene(origin, size, tops);
                scene.Fill(near, materials);
                scene.FarTriangles = [.. far];
                if (scene.Surfels.LongLength * 16 <= MaxBufferBytes)
                    return scene;
            }
            log?.WriteLine($"voxels: {size:0.###} m does not fit {MaxBufferBytes >> 20} MiB per buffer; using {size * 1.25f:0.###} m");
            size *= 1.25f;
        }
    }

    /// <summary>Voxelizes one top of a grid that starts at <paramref name="origin"/>; triangles that reach out of it are cut off.</summary>
    public static VoxelScene BuildTop(IReadOnlyList<BvhTriangle> triangles, VoxelMaterial[] materials, Vector3 origin, float size)
    {
        var scene = new VoxelScene(origin, size, (1, 1, 1));
        scene.Fill(triangles, materials);
        return scene;
    }

    private void Fill(IReadOnlyList<BvhTriangle> triangles, VoxelMaterial[] materials)
    {
        const int trianglesPerChunk = 64;
        const int voxelsPerChunk = 4096;
        var found = new List<ulong>?[(triangles.Count + trianglesPerChunk - 1) / trianglesPerChunk];
        WorkerPool.Shared.Run(new RasterJob(this, triangles, found, trianglesPerChunk), triangles.Count, trianglesPerChunk);
        var entries = new ulong[found.Sum(list => list!.Count)];
        var count = 0;
        for (var i = 0; i < found.Length; i++)
        {
            found[i]!.CopyTo(entries, count);
            count += found[i]!.Count;
            found[i] = null;
        }
        Array.Sort(entries);

        var starts = new List<int>();
        for (var i = 0; i < entries.Length; i++)
        {
            var voxel = (uint)(entries[i] >> 32);
            if (i > 0 && voxel == (uint)(entries[i - 1] >> 32))
                continue;
            var brick = (int)(voxel >> 6);
            if ((Occupancy[brick * BrickWords] | Occupancy[brick * BrickWords + 1]) == 0)
                Occupancy[brick * BrickWords + 2] = (uint)starts.Count;
            Occupancy[brick * BrickWords + (int)(voxel >> 5 & 1)] |= 1u << (int)(voxel & 31);
            starts.Add(i);
        }
        starts.Add(entries.Length);
        MarkParents();

        Voxels = new uint[starts.Count - 1];
        var surfels = new List<VoxelSurfel>?[(Voxels.Length + voxelsPerChunk - 1) / voxelsPerChunk];
        WorkerPool.Shared.Run(new SurfelJob(this, triangles, materials, entries, starts, surfels, voxelsPerChunk), Voxels.Length, voxelsPerChunk);
        Surfels = new VoxelSurfel[surfels.Sum(list => list!.Count)];
        count = 0;
        for (var i = 0; i < surfels.Length; i++)
        {
            surfels[i]!.CopyTo(Surfels, count);
            count += surfels[i]!.Count;
        }
        var first = 0u;
        for (var i = 0; i < Voxels.Length; i++)
        {
            var own = Voxels[i];
            Voxels[i] = first << CountBits | own;
            first += own;
        }
    }

    private void MarkParents()
    {
        for (var brick = 0; brick < BrickCount; brick++)
        {
            if ((Occupancy[brick * BrickWords] | Occupancy[brick * BrickWords + 1]) != 0)
                MarkParents(brick, Occupancy.AsSpan(BlockOffset), Occupancy.AsSpan(TopOffset));
        }
    }

    /// <summary>Sets the bits of an occupied brick in the masks of its block and its top.</summary>
    public static void MarkParents(int brick, Span<uint> blocks, Span<uint> tops)
    {
        var (x, y, z) = (brick & 15, brick >> 4 & 15, brick >> 8 & 15);
        var top = brick / TopBricks;
        var block = top * TopBlocks + Bit(x >> 2, y >> 2, z >> 2);
        Mark(blocks, block * MaskWords, Bit(x, y, z));
        Mark(tops, top * MaskWords, Bit(x >> 2, y >> 2, z >> 2));
    }

    private static void Mark(Span<uint> words, int word, int bit) => words[word + (bit >> 5)] |= 1u << (bit & 31);

    private bool IsMarked(int word, int bit) => (Occupancy[word + (bit >> 5)] >> (bit & 31) & 1) != 0;

    private static int Bit(int x, int y, int z) => (x & 3) + 4 * (y & 3) + 16 * (z & 3);

    private int Top(int x, int y, int z) => (x >> 6) + Tops.X * ((y >> 6) + Tops.Y * (z >> 6));

    private int Block(int x, int y, int z) => Top(x, y, z) * TopBlocks + Bit(x >> 4, y >> 4, z >> 4);

    private uint VoxelKey(int x, int y, int z) => (uint)(Top(x, y, z) * TopBricks + (x >> 2 & 15) + 16 * (y >> 2 & 15) + 256 * (z >> 2 & 15)) << 6 | (uint)Bit(x, y, z);

    private (int X, int Y, int Z) VoxelOf(uint key)
    {
        var brick = (int)(key >> 6);
        var top = brick / TopBricks;
        var (x, y, z) = (top % Tops.X, top / Tops.X % Tops.Y, top / (Tops.X * Tops.Y));
        return (x * TopVoxels + (brick & 15) * 4 + (int)(key & 3), y * TopVoxels + (brick >> 4 & 15) * 4 + (int)(key >> 2 & 3), z * TopVoxels + (brick >> 8 & 15) * 4 + (int)(key >> 4 & 3));
    }

    /// <summary>World position and unit normal of a surfel.</summary>
    public (Vector3 Position, Vector3 Normal) Surface(int surfel)
    {
        var s = Surfels[surfel];
        var (x, y, z) = VoxelOf(s.Voxel);
        return (Origin + (new Vector3(x, y, z) + Place(s)) * Size, UnpackNormal(s.Normal));
    }

    private static Vector3 Place(in VoxelSurfel s) => new((s.Place & 511) / 511f, (s.Place >> 9 & 511) / 511f, (s.Place >> 18 & 511) / 511f);

    /// <summary>Closest surfel within <paramref name="maxDistance"/> meters; <paramref name="direction"/> must be unit length. With <paramref name="shadow"/> any that casts shadows.</summary>
    public bool Trace(Vector3 origin, Vector3 direction, float maxDistance, bool shadow, out VoxelHit hit)
    {
        hit = default;
        var o = (origin - Origin) / Size;
        var inverse = Vector3.Zero;
        var dims = new Vector3(Tops.X, Tops.Y, Tops.Z) * TopVoxels;
        var (near, far) = (0f, maxDistance / Size);
        for (var a = 0; a < 3; a++)
        {
            if (MathF.Abs(direction[a]) < 1e-7f)
                direction[a] = 1e-7f;
            inverse[a] = 1f / direction[a];
            var (t0, t1) = (-o[a] * inverse[a], (dims[a] - o[a]) * inverse[a]);
            near = MathF.Max(near, MathF.Min(t0, t1));
            far = MathF.Min(far, MathF.Max(t0, t1));
        }
        if (near >= far)
            return false;
        Span<int> cell = stackalloc int[3];
        for (var a = 0; a < 3; a++)
            cell[a] = Math.Clamp((int)MathF.Floor(o[a] + direction[a] * near), 0, (int)dims[a] - 1);
        var t = near;
        for (var step = 0; step < MaxSteps; step++)
        {
            var size = EmptySize(cell[0], cell[1], cell[2]);
            var exit = float.PositiveInfinity;
            var axis = 0;
            for (var a = 0; a < 3; a++)
            {
                var low = cell[a] & -Math.Max(size, 1);
                var border = direction[a] > 0f ? low + Math.Max(size, 1) : low;
                var at = (border - o[a]) * inverse[a];
                if (at < exit)
                    (exit, axis) = (at, a);
            }
            if (size == 0 && Cross(cell[0], cell[1], cell[2], o, direction, t - PlaneSlack, MathF.Min(exit + PlaneSlack, far), shadow, out hit))
                return true;
            if (exit >= far)
                return false;
            size = Math.Max(size, 1);
            t = MathF.Max(t, exit);
            for (var a = 0; a < 3; a++)
            {
                var low = cell[a] & -size;
                if (a == axis)
                    cell[a] = direction[a] > 0f ? low + size : low - 1;
                else
                    cell[a] = Math.Clamp((int)MathF.Floor(o[a] + direction[a] * exit), low, low + size - 1);
            }
            if (cell[axis] < 0 || cell[axis] >= (int)dims[axis])
                return false;
        }
        return false;
    }

    /// <summary>Edge of the largest empty cell around a voxel, 0 when the voxel itself is occupied.</summary>
    private int EmptySize(int x, int y, int z)
    {
        var top = Top(x, y, z);
        if ((Occupancy[TopOffset + top * MaskWords] | Occupancy[TopOffset + top * MaskWords + 1]) == 0)
            return 64;
        if (!IsMarked(TopOffset + top * MaskWords, Bit(x >> 4, y >> 4, z >> 4)))
            return 16;
        if (!IsMarked(BlockOffset + Block(x, y, z) * MaskWords, Bit(x >> 2, y >> 2, z >> 2)))
            return 4;
        var key = VoxelKey(x, y, z);
        return IsMarked((int)(key >> 6) * BrickWords, (int)(key & 63)) ? 0 : 1;
    }

    private bool Cross(int x, int y, int z, Vector3 o, Vector3 direction, float from, float to, bool shadow, out VoxelHit hit)
    {
        var key = VoxelKey(x, y, z);
        var brick = (int)(key >> 6) * BrickWords;
        var mask = Occupancy[brick] | (ulong)Occupancy[brick + 1] << 32;
        var record = Voxels[Occupancy[brick + 2] + BitOperations.PopCount(mask & (1UL << (int)(key & 63)) - 1)];
        var best = to;
        hit = new VoxelHit(0f, -1, false);
        for (var i = 0; i < (record & MaxSurfels); i++)
        {
            var index = (int)(record >> CountBits) + i;
            var s = Surfels[index];
            if (shadow && (s.Place & VoxelSurfel.CastsShadow) == 0)
                continue;
            var normal = UnpackNormal(s.Normal);
            var slope = Vector3.Dot(direction, normal);
            // The twin of a double-sided surfel stands for its back.
            if (MathF.Abs(slope) < 1e-5f || slope > 0f && (s.Place & VoxelSurfel.DoubleSided) != 0)
                continue;
            var at = Vector3.Dot(new Vector3(x, y, z) + Place(s) - o, normal) / slope;
            if (at <= 0f || at < from || at >= best || !IsInBox(s, o + direction * at - new Vector3(x, y, z)))
                continue;
            best = at;
            hit = new VoxelHit(at * Size, index, slope < 0f);
        }
        return hit.Surfel >= 0;
    }

    private static bool IsInBox(in VoxelSurfel s, Vector3 p)
    {
        if ((s.Place & VoxelSurfel.Emissive) != 0)
            return true;
        var low = new Vector3(s.Light >> 8 & 15, s.Light >> 12 & 15, s.Light >> 16 & 15) / 15f - new Vector3(EdgeSlack);
        var high = new Vector3(s.Light >> 20 & 15, s.Light >> 24 & 15, s.Light >> 28) / 15f + new Vector3(EdgeSlack);
        return p == Vector3.Clamp(p, low, high);
    }

    private static uint PackSurface(float reflect, Vector3 min, Vector3 max)
    {
        var bits = (uint)MathF.Round(MathF.Sqrt(Math.Clamp(reflect, 0f, 1f)) * 255f);
        for (var axis = 0; axis < 3; axis++)
        {
            bits |= (uint)Math.Clamp((int)MathF.Floor(min[axis] * 15f), 0, 15) << 8 + axis * 4;
            bits |= (uint)Math.Clamp((int)MathF.Ceiling(max[axis] * 15f), 0, 15) << 20 + axis * 4;
        }
        return bits;
    }

    private static uint PackLight(in VoxelMaterial material) => BitConverter.HalfToUInt16Bits((Half)MathF.Min(material.Reflect, ProbeResources.MaxHalf)) | (uint)BitConverter.HalfToUInt16Bits((Half)MathF.Min(material.Sky, ProbeResources.MaxHalf)) << 16;

    internal static uint PackNormal(Vector3 n)
    {
        n /= MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        var (x, y) = (n.X, n.Y);
        if (n.Z < 0f)
            (x, y) = ((1f - MathF.Abs(n.Y)) * MathF.CopySign(1f, n.X), (1f - MathF.Abs(n.X)) * MathF.CopySign(1f, n.Y));
        return (ushort)(short)MathF.Round(x * 32767f) | (uint)(ushort)(short)MathF.Round(y * 32767f) << 16;
    }

    internal static Vector3 UnpackNormal(uint packed)
    {
        var n = new Vector3((short)packed / 32767f, (short)(packed >> 16) / 32767f, 0f);
        n.Z = 1f - MathF.Abs(n.X) - MathF.Abs(n.Y);
        var fold = MathF.Max(-n.Z, 0f);
        n.X -= MathF.CopySign(fold, n.X);
        n.Y -= MathF.CopySign(fold, n.Y);
        return Vector3.Normalize(n);
    }

    /// <summary>Triangle corners in voxels from the grid origin.</summary>
    private (Vector3 A, Vector3 B, Vector3 C) ToGrid(in BvhTriangle triangle) => ((triangle.A - Origin) / Size, (triangle.B - Origin) / Size, (triangle.C - Origin) / Size);

    /// <summary>The part of a triangle inside a voxel: twice its area vector, its centroid and its box, relative to the voxel.</summary>
    private static bool Clip(Vector3 a, Vector3 b, Vector3 c, Vector3 voxel, out Vector3 area, out Vector3 center, out (Vector3 Min, Vector3 Max) box)
    {
        Span<Vector3> polygon = stackalloc Vector3[10];
        Span<Vector3> clipped = stackalloc Vector3[10];
        polygon[0] = a - voxel;
        polygon[1] = b - voxel;
        polygon[2] = c - voxel;
        var count = 3;
        area = center = Vector3.Zero;
        box = default;
        for (var plane = 0; plane < 6; plane++)
        {
            var axis = plane >> 1;
            var kept = 0;
            for (var i = 0; i < count; i++)
            {
                var (p, q) = (polygon[i], polygon[(i + 1) % count]);
                var (dp, dq) = (p[axis], q[axis]);
                if ((plane & 1) != 0)
                    (dp, dq) = (1f - dp, 1f - dq);
                if (dp >= 0f)
                    clipped[kept++] = p;
                if (dp >= 0f != dq >= 0f)
                    clipped[kept++] = p + (q - p) * (dp / (dp - dq));
            }
            if (kept < 3)
                return false;
            clipped[..kept].CopyTo(polygon);
            count = kept;
        }
        var total = 0f;
        for (var i = 1; i + 1 < count; i++)
        {
            var part = Vector3.Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]);
            var weight = part.Length();
            area += part;
            center += (polygon[0] + polygon[i] + polygon[i + 1]) / 3f * weight;
            total += weight;
        }
        if (total < MinArea)
            return false;
        center /= total;
        box = (polygon[0], polygon[0]);
        foreach (var corner in polygon[1..count])
            box = (Vector3.Min(box.Min, corner), Vector3.Max(box.Max, corner));
        return true;
    }

    /// <summary>Finds the voxels of each triangle: columns along the axis it faces most, and in each only the depths its plane passes through.</summary>
    private readonly struct RasterJob(VoxelScene scene, IReadOnlyList<BvhTriangle> triangles, List<ulong>?[] found, int chunk) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            var list = new List<ulong>();
            for (var i = start; i < end; i++)
                Raster(i, list);
            found[start / chunk] = list;
        }

        private void Raster(int index, List<ulong> list)
        {
            var (a, b, c) = scene.ToGrid(triangles[index]);
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.LengthSquared() <= 0f)
                return;
            var size = Vector3.Abs(normal);
            var w = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
            var (u, v) = ((w + 1) % 3, (w + 2) % 3);
            var (min, max) = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
            var last = new Vector3(scene.Tops.X, scene.Tops.Y, scene.Tops.Z) * TopVoxels - Vector3.One;
            var (slopeU, slopeV) = (-normal[u] / normal[w], -normal[v] / normal[w]);
            var half = 0.5f * (MathF.Abs(slopeU) + MathF.Abs(slopeV)) + 1e-3f;
            Span<int> cell = stackalloc int[3];
            for (cell[u] = First(min[u]); cell[u] <= Last(max[u], last[u]); cell[u]++)
            {
                for (cell[v] = First(min[v]); cell[v] <= Last(max[v], last[v]); cell[v]++)
                {
                    var depth = a[w] + slopeU * (cell[u] + 0.5f - a[u]) + slopeV * (cell[v] + 0.5f - a[v]);
                    var end = Last(MathF.Min(depth + half, max[w]), last[w]);
                    for (cell[w] = First(MathF.Max(depth - half, min[w])); cell[w] <= end; cell[w]++)
                    {
                        if (Clip(a, b, c, new Vector3(cell[0], cell[1], cell[2]), out _, out _, out _))
                            list.Add((ulong)scene.VoxelKey(cell[0], cell[1], cell[2]) << 32 | (uint)index);
                    }
                }
            }
        }

        private static int First(float value) => Math.Max((int)MathF.Floor(value), 0);

        private static int Last(float value, float last) => (int)MathF.Min(MathF.Floor(value), last);
    }

    /// <summary>Joins the triangles of each voxel into surfels; <see cref="Voxels"/> gets their number.</summary>
    private readonly struct SurfelJob(VoxelScene scene, IReadOnlyList<BvhTriangle> triangles, VoxelMaterial[] materials, ulong[] entries, List<int> starts, List<VoxelSurfel>?[] surfels, int chunk) : IRangeJob
    {
        private struct Side
        {
            public Vector3 Normal;
            public Vector3 Center;
            public Vector3 Min;
            public Vector3 Max;
            public float Area;
            public float Largest;
            public int Triangle;
        }

        public void Execute(int start, int end, int worker)
        {
            var list = new List<VoxelSurfel>();
            Span<Side> sides = stackalloc Side[6];
            for (var i = start; i < end; i++)
            {
                sides.Clear();
                var key = (uint)(entries[starts[i]] >> 32);
                var (x, y, z) = scene.VoxelOf(key);
                for (var e = starts[i]; e < starts[i + 1]; e++)
                {
                    var index = (int)(uint)entries[e];
                    var triangle = triangles[index];
                    var (a, b, c) = scene.ToGrid(triangle);
                    if (!Clip(a, b, c, new Vector3(x, y, z), out var area, out var center, out var box))
                        continue;
                    Add(sides, area, center, box, index);
                    if (triangle.DoubleSided)
                        Add(sides, -area, center, box, index);
                }
                var before = list.Count;
                foreach (ref var side in sides)
                {
                    if (side.Normal.LengthSquared() <= 0f)
                        side.Area = 0f;
                    if (side.Area <= 0f)
                        continue;
                    side.Center /= side.Area;
                    side.Normal = Vector3.Normalize(side.Normal);
                }
                for (var side = 0; side < 6; side++)
                {
                    if (sides[side].Area > 0f)
                        list.Add(Pack(sides[side], VisiblePoint(sides, side, out var isBuried), isBuried, key));
                }
                scene.Voxels[i] = (uint)(list.Count - before);
            }
            surfels[start / chunk] = list;
        }

        private static void Add(Span<Side> sides, Vector3 area, Vector3 center, (Vector3 Min, Vector3 Max) box, int triangle)
        {
            var size = Vector3.Abs(area);
            var axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
            ref var side = ref sides[axis * 2 + (area[axis] < 0f ? 1 : 0)];
            var weight = area.Length();
            if (side.Area <= 0f)
                (side.Min, side.Max) = box;
            side.Min = Vector3.Min(side.Min, box.Min);
            side.Max = Vector3.Max(side.Max, box.Max);
            side.Normal += area;
            side.Center += center * weight;
            side.Area += weight;
            if (weight <= side.Largest)
                return;
            side.Largest = weight;
            side.Triangle = triangle;
        }

        /// <summary>
        /// Where a side is lit and lights others from: its center, moved out from under another surface that stands on it (a
        /// floor often runs on below the walls, and would there see the light of the other side). Buried = no such place, as
        /// inside a wall thinner than a voxel.
        /// </summary>
        private static Vector3 VisiblePoint(ReadOnlySpan<Side> sides, int own, out bool isBuried)
        {
            const float clearance = 0.02f;
            var point = sides[own].Center;
            isBuried = false;
            for (var pass = 0; pass < 2; pass++)
            {
                isBuried = false;
                foreach (ref readonly var other in sides)
                {
                    // At an outer edge each side is behind the other; only one that rises in front of this side covers it.
                    if (other.Area <= 0f || Vector3.Dot(other.Center - sides[own].Center, sides[own].Normal) < clearance)
                        continue;
                    var behind = clearance - Vector3.Dot(point - other.Center, other.Normal);
                    if (behind <= 0f || Vector3.Dot(sides[own].Normal, other.Normal) < -0.5f)
                        continue;
                    var along = other.Normal - sides[own].Normal * Vector3.Dot(other.Normal, sides[own].Normal);
                    var share = Vector3.Dot(along, other.Normal);
                    if (share < 0.1f)
                        continue;
                    point += along * (behind / share);
                    isBuried = true;
                }
                if (!isBuried)
                    break;
            }
            isBuried |= point != Vector3.Clamp(point, Vector3.Zero, Vector3.One);
            return point;
        }

        private VoxelSurfel Pack(in Side side, Vector3 point, bool isBuried, uint key)
        {
            var triangle = triangles[side.Triangle];
            var material = materials[triangle.Material];
            if (isBuried && !material.Emissive)
                material = default;
            var center = Vector3.Clamp(point, Vector3.Zero, Vector3.One) * 511f;
            var place = (uint)MathF.Round(center.X) | (uint)MathF.Round(center.Y) << 9 | (uint)MathF.Round(center.Z) << 18;
            if (triangle.CastsShadow)
                place |= VoxelSurfel.CastsShadow;
            if (triangle.DoubleSided)
                place |= VoxelSurfel.DoubleSided;
            if (material.Emissive)
                place |= VoxelSurfel.Emissive;
            var light = PackSurface(material.Reflect, side.Min, side.Max);
            if (material.Emissive)
                light = PackLight(material);
            return new VoxelSurfel(place, PackNormal(side.Normal), light, key);
        }
    }
}
