using System.Numerics;

namespace ZEngine.Render;

/// <summary>A world-space triangle for the probe bake: vertices in glTF winding (CCW = front), material, face flags.</summary>
public readonly record struct BvhTriangle(Vector3 A, Vector3 B, Vector3 C, int Material, bool DoubleSided, bool CastsShadow);

/// <summary>Closest hit of a ray: distance along the (unit) direction, triangle index, barycentrics, geometric back face.</summary>
public struct RayHit
{
    public float Distance;
    public int Triangle;
    public float U;
    public float V;
    /// <summary>The ray hit the side opposite the CCW winding normal (regardless of <see cref="BvhTriangle.DoubleSided"/>).</summary>
    public bool BackFace;
}

/// <summary>
/// Bounding volume hierarchy over world-space triangles for CPU ray casts (probe bake): binned SAH build (16 bins per
/// axis, leaves of at most 4 triangles; below depth <see cref="MaxSahDepth"/> a median split on the longest centroid axis,
/// so the depth stays under MaxSahDepth + log2(n) and the fixed traversal stack cannot overflow), stack traversal nearest child first, Möller–Trumbore intersection without face
/// culling. Self-written: no small managed BVH library fits and the engine must stay Native AOT compatible.
/// The build is deterministic (no randomness, stable partitions), so the same triangles give the same tree.
/// </summary>
public sealed class TriangleBvh
{
    public const int MaxLeafSize = 4;

    /// <summary>Nodes deeper than this split at the median instead of by SAH (degenerate inputs make SAH peel a few triangles per level).</summary>
    public const int MaxSahDepth = 48;
    private const int Bins = 16;
    private const int StackSize = 128;

    private struct Node
    {
        public Vector3 Min;
        /// <summary>Leaf: first triangle; internal: left child (right = left + 1).</summary>
        public int Start;
        public Vector3 Max;
        /// <summary>Triangles in a leaf, 0 for internal nodes.</summary>
        public int Count;
    }

    private readonly Vector3[] _v0;
    private readonly Vector3[] _e1;
    private readonly Vector3[] _e2;
    private readonly Vector3[] _normals;
    private readonly BvhTriangle[] _triangles;
    private readonly List<Node> _buildNodes = [];
    private readonly Node[] _nodes;

    public TriangleBvh(IReadOnlyList<BvhTriangle> triangles)
    {
        var count = triangles.Count;
        var order = new int[count];
        var centroids = new Vector3[count];
        var mins = new Vector3[count];
        var maxs = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            var t = triangles[i];
            order[i] = i;
            mins[i] = Vector3.Min(t.A, Vector3.Min(t.B, t.C));
            maxs[i] = Vector3.Max(t.A, Vector3.Max(t.B, t.C));
            centroids[i] = (t.A + t.B + t.C) / 3f;
        }
        _buildNodes.Add(default);
        if (count > 0)
            Build(0, 0, count, 0, order, centroids, mins, maxs);
        else
            _buildNodes[0] = new Node { Min = Vector3.Zero, Max = Vector3.Zero, Start = 0, Count = 0 };
        // Traversal holds at most one pending sibling per level plus the two children of the current node.
        if (Depth + 2 > StackSize)
            throw new InvalidOperationException($"TriangleBvh: depth {Depth} exceeds the traversal stack ({StackSize})");
        _nodes = [.. _buildNodes];
        _buildNodes.Clear();

        _triangles = new BvhTriangle[count];
        _v0 = new Vector3[count];
        _e1 = new Vector3[count];
        _e2 = new Vector3[count];
        _normals = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            var t = triangles[order[i]];
            _triangles[i] = t;
            _v0[i] = t.A;
            _e1[i] = t.B - t.A;
            _e2[i] = t.C - t.A;
            var n = Vector3.Cross(_e1[i], _e2[i]);
            var length = n.Length();
            _normals[i] = length > 0f ? n / length : Vector3.UnitY;
        }
    }

    /// <summary>Triangles of every drawn instance (volume primitives are never loaded), in instance order.</summary>
    public static TriangleBvh FromScene(Scene scene) => new(Triangles(scene));

    /// <summary>The triangles <see cref="FromScene"/> builds the tree of, in instance order; those of mirrored instances are turned round, so that they still face outward.</summary>
    public static List<BvhTriangle> Triangles(Scene scene)
    {
        var triangles = new List<BvhTriangle>();
        foreach (var instance in scene.Instances)
        {
            var mesh = scene.Meshes[instance.MeshIndex];
            var material = scene.Materials[instance.MaterialIndex];
            if (material.Foliage)
                continue; // dressing cards are thin alpha-tested quads: kept out of the probe bake
            var castsShadow = !material.Emissive && material.CastsShadows;
            var vertices = mesh.Vertices;
            var indices = mesh.Indices;
            var mirrored = instance.World.GetDeterminant() < 0f;
            for (var t = 0; t + 2 < indices.Length; t += 3)
            {
                var a = Vector3.Transform(Position(vertices, indices[t]), instance.World);
                var b = Vector3.Transform(Position(vertices, indices[mirrored ? t + 2 : t + 1]), instance.World);
                var c = Vector3.Transform(Position(vertices, indices[mirrored ? t + 1 : t + 2]), instance.World);
                triangles.Add(new BvhTriangle(a, b, c, instance.MaterialIndex, material.DoubleSided, castsShadow));
            }
        }
        return triangles;
    }

    private static Vector3 Position(float[] vertices, uint index)
    {
        var o = (int)index * Mesh.FloatsPerVertex;
        return new Vector3(vertices[o], vertices[o + 1], vertices[o + 2]);
    }

    public int TriangleCount => _triangles.Length;

    public int NodeCount => _nodes.Length;

    /// <summary>Deepest leaf level (root = 0).</summary>
    public int Depth { get; private set; }

    /// <summary>Triangle <paramref name="index"/> in BVH order (the order <see cref="RayHit.Triangle"/> refers to).</summary>
    public BvhTriangle Triangle(int index) => _triangles[index];

    /// <summary>Unit normal of the CCW winding (front side).</summary>
    public Vector3 GeometricNormal(int index) => _normals[index];

    /// <summary>Closest hit within (0, <paramref name="maxDistance"/>]; <paramref name="direction"/> must be unit length.</summary>
    public bool Intersect(Vector3 origin, Vector3 direction, float maxDistance, out RayHit hit)
    {
        hit = new RayHit { Distance = maxDistance, Triangle = -1 };
        if (_triangles.Length == 0)
            return false;
        var inverse = Inverse(direction);
        Span<int> stack = stackalloc int[StackSize];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodes[stack[--top]];
            if (SlabDistance(node.Min, node.Max, origin, inverse, hit.Distance) == float.MaxValue)
                continue;
            if (node.Count > 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                {
                    if (!IntersectTriangle(i, origin, direction, hit.Distance, out var t, out var u, out var v, out var back))
                        continue;
                    hit.Distance = t;
                    hit.Triangle = i;
                    hit.U = u;
                    hit.V = v;
                    hit.BackFace = back;
                }
                continue;
            }
            var left = node.Start;
            var right = left + 1;
            var leftDistance = SlabDistance(_nodes[left].Min, _nodes[left].Max, origin, inverse, hit.Distance);
            var rightDistance = SlabDistance(_nodes[right].Min, _nodes[right].Max, origin, inverse, hit.Distance);
            // Push the farther child first so the nearer one is visited first.
            if (leftDistance > rightDistance)
                (left, right, leftDistance, rightDistance) = (right, left, rightDistance, leftDistance);
            EnsureStack(top);
            if (rightDistance != float.MaxValue)
                stack[top++] = right;
            if (leftDistance != float.MaxValue)
                stack[top++] = left;
        }
        return hit.Triangle >= 0;
    }

    /// <summary>True when any shadow-casting triangle lies within (0, <paramref name="maxDistance"/>) (unit direction).</summary>
    public bool Occluded(Vector3 origin, Vector3 direction, float maxDistance)
    {
        if (_triangles.Length == 0)
            return false;
        var inverse = Inverse(direction);
        Span<int> stack = stackalloc int[StackSize];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodes[stack[--top]];
            if (SlabDistance(node.Min, node.Max, origin, inverse, maxDistance) == float.MaxValue)
                continue;
            if (node.Count == 0)
            {
                EnsureStack(top);
                stack[top++] = node.Start + 1;
                stack[top++] = node.Start;
                continue;
            }
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                if (_triangles[i].CastsShadow && IntersectTriangle(i, origin, direction, maxDistance, out _, out _, out _, out _))
                    return true;
            }
        }
        return false;
    }

    /// <summary>True when any triangle (emissive and shadowless ones too) touches the box, its faces included.</summary>
    public bool Overlaps(Vector3 min, Vector3 max)
    {
        if (_triangles.Length == 0)
            return false;
        var center = (min + max) * 0.5f;
        var half = (max - min) * 0.5f;
        Span<int> stack = stackalloc int[StackSize];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodes[stack[--top]];
            if (!AtLeast(node.Max, min) || !AtLeast(max, node.Min))
                continue;
            if (node.Count == 0)
            {
                EnsureStack(top);
                stack[top++] = node.Start + 1;
                stack[top++] = node.Start;
                continue;
            }
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                if (TouchesBox(i, center, half))
                    return true;
            }
        }
        return false;
    }

    private static bool AtLeast(Vector3 a, Vector3 b) => a.X >= b.X && a.Y >= b.Y && a.Z >= b.Z;

    /// <summary>Separating axis test (Akenine-Möller): the box axes, the triangle normal and the nine edge cross products.</summary>
    private bool TouchesBox(int index, Vector3 center, Vector3 half)
    {
        var a = _v0[index] - center;
        var b = a + _e1[index];
        var c = a + _e2[index];
        if (!AtLeast(half, Vector3.Min(a, Vector3.Min(b, c))) || !AtLeast(Vector3.Max(a, Vector3.Max(b, c)), -half))
            return false;
        if (IsSeparating(_normals[index], a, b, c, half))
            return false;
        Span<Vector3> edges = [b - a, c - b, a - c];
        foreach (var edge in edges)
        {
            if (IsSeparating(new Vector3(0f, -edge.Z, edge.Y), a, b, c, half) || IsSeparating(new Vector3(edge.Z, 0f, -edge.X), a, b, c, half) || IsSeparating(new Vector3(-edge.Y, edge.X, 0f), a, b, c, half))
                return false;
        }
        return true;
    }

    private static bool IsSeparating(Vector3 axis, Vector3 a, Vector3 b, Vector3 c, Vector3 half)
    {
        var pa = Vector3.Dot(axis, a);
        var pb = Vector3.Dot(axis, b);
        var pc = Vector3.Dot(axis, c);
        var radius = Vector3.Dot(Vector3.Abs(axis), half);
        return MathF.Min(pa, MathF.Min(pb, pc)) > radius || MathF.Max(pa, MathF.Max(pb, pc)) < -radius;
    }

    /// <summary>Throws instead of an index error when two more entries would not fit (unreachable for a tree built here).</summary>
    private static void EnsureStack(int top)
    {
        if (top + 2 > StackSize)
            throw new InvalidOperationException($"TriangleBvh: traversal stack overflow ({StackSize} entries)");
    }

    private static Vector3 Inverse(Vector3 direction)
    {
        return new Vector3(InverseComponent(direction.X), InverseComponent(direction.Y), InverseComponent(direction.Z));
    }

    private static float InverseComponent(float value)
    {
        if (MathF.Abs(value) < 1e-12f)
            return value < 0f ? -1e12f : 1e12f;
        return 1f / value;
    }

    /// <summary>Entry distance into the box, or float.MaxValue when the ray misses it within [0, maxDistance].</summary>
    private static float SlabDistance(Vector3 min, Vector3 max, Vector3 origin, Vector3 inverse, float maxDistance)
    {
        var t0 = (min - origin) * inverse;
        var t1 = (max - origin) * inverse;
        var near = Vector3.Min(t0, t1);
        var far = Vector3.Max(t0, t1);
        var enter = MathF.Max(MathF.Max(near.X, near.Y), MathF.Max(near.Z, 0f));
        var exit = MathF.Min(MathF.Min(far.X, far.Y), MathF.Min(far.Z, maxDistance));
        if (enter > exit)
            return float.MaxValue;
        return enter;
    }

    /// <summary>Möller–Trumbore, both faces; back = the ray travels along the CCW normal.</summary>
    private bool IntersectTriangle(int index, Vector3 origin, Vector3 direction, float maxDistance, out float t, out float u, out float v, out bool back)
    {
        t = 0f;
        u = 0f;
        v = 0f;
        back = false;
        var e1 = _e1[index];
        var e2 = _e2[index];
        var p = Vector3.Cross(direction, e2);
        var determinant = Vector3.Dot(e1, p);
        if (MathF.Abs(determinant) < 1e-12f)
            return false;
        var inverseDeterminant = 1f / determinant;
        var s = origin - _v0[index];
        u = Vector3.Dot(s, p) * inverseDeterminant;
        if (u < 0f || u > 1f)
            return false;
        var q = Vector3.Cross(s, e1);
        v = Vector3.Dot(direction, q) * inverseDeterminant;
        if (v < 0f || u + v > 1f)
            return false;
        t = Vector3.Dot(e2, q) * inverseDeterminant;
        if (t <= 1e-6f || t >= maxDistance)
            return false;
        back = determinant < 0f;
        return true;
    }

    private void Build(int nodeIndex, int start, int count, int depth, int[] order, Vector3[] centroids, Vector3[] mins, Vector3[] maxs)
    {
        Depth = Math.Max(Depth, depth);
        var boundsMin = new Vector3(float.MaxValue);
        var boundsMax = new Vector3(float.MinValue);
        var centroidMin = new Vector3(float.MaxValue);
        var centroidMax = new Vector3(float.MinValue);
        for (var i = start; i < start + count; i++)
        {
            var t = order[i];
            boundsMin = Vector3.Min(boundsMin, mins[t]);
            boundsMax = Vector3.Max(boundsMax, maxs[t]);
            centroidMin = Vector3.Min(centroidMin, centroids[t]);
            centroidMax = Vector3.Max(centroidMax, centroids[t]);
        }
        if (count <= MaxLeafSize)
        {
            _buildNodes[nodeIndex] = new Node { Min = boundsMin, Max = boundsMax, Start = start, Count = count };
            return;
        }

        var middle = start + count / 2;
        if (depth >= MaxSahDepth)
        {
            MedianSplit(start, count, order, centroids, LongestAxis(centroidMax - centroidMin));
        }
        else
        {
            var (axis, split) = FindSplit(start, count, order, centroids, mins, maxs, centroidMin, centroidMax);
            if (axis >= 0)
                middle = Partition(start, count, order, centroids, axis, split, centroidMin, centroidMax);
            if (middle == start || middle == start + count)
                middle = start + count / 2;
        }

        var left = _buildNodes.Count;
        _buildNodes.Add(default);
        _buildNodes.Add(default);
        _buildNodes[nodeIndex] = new Node { Min = boundsMin, Max = boundsMax, Start = left, Count = 0 };
        Build(left, start, middle - start, depth + 1, order, centroids, mins, maxs);
        Build(left + 1, middle, start + count - middle, depth + 1, order, centroids, mins, maxs);
    }

    /// <summary>Sorts the range by centroid along <paramref name="axis"/> (ties by triangle index, deterministic); the caller splits it in half.</summary>
    private static void MedianSplit(int start, int count, int[] order, Vector3[] centroids, int axis)
    {
        var comparer = Comparer<int>.Create((a, b) =>
        {
            var byAxis = Component(centroids[a], axis).CompareTo(Component(centroids[b], axis));
            if (byAxis != 0)
                return byAxis;
            return a.CompareTo(b);
        });
        Array.Sort(order, start, count, comparer);
    }

    private static int LongestAxis(Vector3 extent)
    {
        if (extent.X >= extent.Y && extent.X >= extent.Z)
            return 0;
        if (extent.Y >= extent.Z)
            return 1;
        return 2;
    }

    /// <summary>Best (axis, bin boundary) by the surface area heuristic over <see cref="Bins"/> centroid bins; axis -1 = none.</summary>
    private static (int Axis, int Split) FindSplit(int start, int count, int[] order, Vector3[] centroids, Vector3[] mins, Vector3[] maxs, Vector3 centroidMin, Vector3 centroidMax)
    {
        Span<int> binCounts = stackalloc int[Bins];
        Span<Vector3> binMin = stackalloc Vector3[Bins];
        Span<Vector3> binMax = stackalloc Vector3[Bins];
        Span<float> rightCost = stackalloc float[Bins];
        var bestCost = float.MaxValue;
        var bestAxis = -1;
        var bestSplit = 0;
        for (var axis = 0; axis < 3; axis++)
        {
            var low = Component(centroidMin, axis);
            var extent = Component(centroidMax, axis) - low;
            if (extent < 1e-9f)
                continue;
            binCounts.Clear();
            binMin.Fill(new Vector3(float.MaxValue));
            binMax.Fill(new Vector3(float.MinValue));
            var scale = Bins / extent;
            for (var i = start; i < start + count; i++)
            {
                var t = order[i];
                var bin = BinOf(Component(centroids[t], axis), low, scale);
                binCounts[bin]++;
                binMin[bin] = Vector3.Min(binMin[bin], mins[t]);
                binMax[bin] = Vector3.Max(binMax[bin], maxs[t]);
            }
            // rightCost[b] = count x area of bins [b, Bins).
            var accumulatedMin = new Vector3(float.MaxValue);
            var accumulatedMax = new Vector3(float.MinValue);
            var accumulatedCount = 0;
            for (var b = Bins - 1; b > 0; b--)
            {
                accumulatedCount += binCounts[b];
                accumulatedMin = Vector3.Min(accumulatedMin, binMin[b]);
                accumulatedMax = Vector3.Max(accumulatedMax, binMax[b]);
                rightCost[b] = accumulatedCount * Area(accumulatedMin, accumulatedMax);
            }
            accumulatedMin = new Vector3(float.MaxValue);
            accumulatedMax = new Vector3(float.MinValue);
            accumulatedCount = 0;
            for (var b = 0; b < Bins - 1; b++)
            {
                accumulatedCount += binCounts[b];
                accumulatedMin = Vector3.Min(accumulatedMin, binMin[b]);
                accumulatedMax = Vector3.Max(accumulatedMax, binMax[b]);
                if (accumulatedCount == 0 || accumulatedCount == count)
                    continue;
                var cost = accumulatedCount * Area(accumulatedMin, accumulatedMax) + rightCost[b + 1];
                if (cost >= bestCost)
                    continue;
                bestCost = cost;
                bestAxis = axis;
                bestSplit = b + 1;
            }
        }
        return (bestAxis, bestSplit);
    }

    /// <summary>Moves triangles with bin &lt; <paramref name="split"/> to the front (stable); returns the first right index.</summary>
    private static int Partition(int start, int count, int[] order, Vector3[] centroids, int axis, int split, Vector3 centroidMin, Vector3 centroidMax)
    {
        var low = Component(centroidMin, axis);
        var scale = Bins / (Component(centroidMax, axis) - low);
        var right = new List<int>();
        var write = start;
        for (var i = start; i < start + count; i++)
        {
            var t = order[i];
            if (BinOf(Component(centroids[t], axis), low, scale) < split)
                order[write++] = t;
            else
                right.Add(t);
        }
        var middle = write;
        foreach (var t in right)
            order[write++] = t;
        return middle;
    }

    private static int BinOf(float value, float low, float scale) => Math.Clamp((int)((value - low) * scale), 0, Bins - 1);

    private static float Component(Vector3 v, int axis) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };

    private static float Area(Vector3 min, Vector3 max)
    {
        var d = Vector3.Max(max - min, Vector3.Zero);
        return d.X * d.Y + d.Y * d.Z + d.Z * d.X;
    }
}
