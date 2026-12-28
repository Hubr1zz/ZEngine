using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// Builds one <see cref="NavChunk"/> from collision triangles (S8), locally: it reads only the geometry around its own
/// cell, so any chunk can be built alone, on any thread, at any time, and two neighbors built apart still agree on what
/// lies on their shared boundary. Steps: (1) the triangles are sampled along every voxel-center line of the three axes
/// over the chunk plus a margin of <see cref="Margin"/> voxels (a layered depth image per axis; lines are placed by world
/// voxel index, so neighbors sample the very same lines); (2) a voxel is solid when on some axis the nearest surfaces on
/// its two sides enclose it: one seen from behind, the other not seen from the front (an open sheet has solid below it,
/// a single-sided wall behind it); (3) every solid voxel face of the chunk next to a free voxel becomes a node, moved onto
/// the triangle it came from; (4) each face has one neighbor per tangent direction (inner corner, flat, or outer edge),
/// plus diagonals on flat faces; (5) every node learns how big a body fits on it (<see cref="NavClearance"/>); (6) neighbors
/// in other chunks become portal crossings: per run of crossings of at most <see cref="NavBuildParams.Portal"/> voxels the
/// widest pair is kept, and one more for every other wide place a body could reach only through a narrower one. Pure
/// function of its inputs: fixed iteration order, no hashing of references, no randomness.
/// </summary>
public static class NavChunkBuilder
{
    /// <summary>Bumped whenever the same input would give a different chunk (invalidates cached files and states).</summary>
    public const int Version = 2;

    /// <summary>Voxels read around the chunk, whole leaves: enough to measure the clearance of a node one voxel outside it.</summary>
    public const int Margin = 12;

    /// <summary>Clearance steps per voxel: a node's clearance is the radius of the largest ball that fits on it, in this fraction of a voxel.</summary>
    public const int ClearancePerVoxel = NavClearance.PerVoxel;

    /// <summary>Largest clearance a node can have, in steps: a body wider than this needs a coarser grid.</summary>
    public const int MaxClearance = NavClearance.MaxVoxels * NavClearance.PerVoxel;

    private readonly record struct Crossing(float Depth, sbyte Sign, int Triangle);

    private readonly record struct Face(int X, int Y, int Z, int Direction);

    // A crossing into another chunk, with the key both sides sort it by: the neighbor, the two face directions (lower
    // cell first), and the world voxel of the lower cell's node.
    private readonly record struct Pair(int Own, int Offset, int TwinVoxel, int TwinDirection, LinkKind Kind, int Length, int Clearance, int FirstDirection, int SecondDirection, int FirstX, int FirstY, int FirstZ);

    public static NavChunk Build(CellId cell, NavBuildParams build, INavGeometry geometry)
    {
        var size = (int)MathF.Round(geometry.ChunkSize / build.Cell);
        if (size is < 8 or > 128 || size % 4 != 0 || MathF.Abs(size * build.Cell - geometry.ChunkSize) > build.Cell * 1e-3f)
            throw new FormatException($"navigation: a chunk of {ParamWriter.FormatFloat(geometry.ChunkSize)} m is not a whole multiple of 4 cells of {ParamWriter.FormatFloat(build.Cell)} m (8 to 128 cells)");
        var grid = new Grid(cell, size, build, geometry);
        var sets = new List<NavTriangles>();
        geometry.Collect(cell, sets);
        grid.Sample(sets);
        grid.Solidify(geometry.Range);
        return grid.Finish();
    }

    /// <summary>The k-th tangent direction (0..3) of a face on <paramref name="axis"/>: plus and minus the next axis, then plus and minus the one after.</summary>
    private static int Tangent(int axis, int k) => (axis + 1 + (k >> 1)) % 3 * 2 + (k & 1);

    private static int Step(int direction, int axis) => direction >> 1 != axis ? 0 : (direction & 1) == 0 ? 1 : -1;

    /// <summary>The voxels of the chunk and its margin while the chunk is built. Coordinates are local to this grid: the chunk itself starts at <see cref="Margin"/>.</summary>
    private sealed class Grid
    {
        private readonly CellId _cell;
        private readonly int _size;
        private readonly int _extent;
        private readonly NavBuildParams _build;
        private readonly double _voxel;
        private readonly int[] _first;
        private readonly bool[] _solid;
        private readonly bool[] _insideX;
        private readonly bool[] _insideZ;
        private readonly List<Crossing>?[][] _columns = new List<Crossing>?[3][];
        private readonly List<Vector3> _triangleNormals = [];

        public Grid(CellId cell, int size, NavBuildParams build, INavGeometry geometry)
        {
            _cell = cell;
            _size = size;
            _extent = size + 2 * Margin;
            _build = build;
            _voxel = build.Cell;
            _first = [cell.X * size - Margin, cell.Y * size - Margin, cell.Z * size - Margin];
            _solid = new bool[_extent * _extent * _extent];
            _insideX = new bool[_extent];
            _insideZ = new bool[_extent];
            for (var i = 0; i < _extent; i++)
            {
                _insideX[i] = geometry.Bounds is not { } box || (Center(0, i) >= box.Min.X && Center(0, i) < box.Max.X);
                _insideZ[i] = geometry.Bounds is not { } other || (Center(2, i) >= other.Min.Z && Center(2, i) < other.Max.Z);
            }
            for (var axis = 0; axis < 3; axis++)
                _columns[axis] = new List<Crossing>?[_extent * _extent];
        }

        private double Center(int axis, int index) => (_first[axis] + index + 0.5d) * _voxel;

        private int Index(int x, int y, int z) => (z * _extent + y) * _extent + x;

        /// <summary>
        /// Layered depth images: per axis and per voxel-center line along it, where the line crosses a triangle and whether
        /// the surface there faces along the axis (+1) or against it (-1). A line through an edge two triangles share
        /// crosses exactly one of them (symbolic tie rule).
        /// </summary>
        public void Sample(List<NavTriangles> sets)
        {
            Span<double> v0 = stackalloc double[3];
            Span<double> v1 = stackalloc double[3];
            Span<double> v2 = stackalloc double[3];
            Span<double> n = stackalloc double[3];
            var h = _voxel;
            foreach (var set in sets)
            {
                for (var t = 0; t + 2 < set.Indices.Length; t += 3)
                {
                    Load(set.Vertices[set.Indices[t]], v0);
                    Load(set.Vertices[set.Indices[t + 1]], v1);
                    Load(set.Vertices[set.Indices[t + 2]], v2);
                    n[0] = (v1[1] - v0[1]) * (v2[2] - v0[2]) - (v1[2] - v0[2]) * (v2[1] - v0[1]);
                    n[1] = (v1[2] - v0[2]) * (v2[0] - v0[0]) - (v1[0] - v0[0]) * (v2[2] - v0[2]);
                    n[2] = (v1[0] - v0[0]) * (v2[1] - v0[1]) - (v1[1] - v0[1]) * (v2[0] - v0[0]);
                    var length = Math.Sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
                    if (!(length > 0d))
                        continue;
                    var triangle = -1;
                    for (var axis = 0; axis < 3; axis++)
                    {
                        if (n[axis] == 0d)
                            continue;
                        var b = (axis + 1) % 3;
                        var c = (axis + 2) % 3;
                        // Interior side of each edge in its canonical direction; a zero means the projection is degenerate.
                        var s0 = Side(v0[b], v0[c], v1[b], v1[c], v2[b], v2[c]);
                        var s1 = Side(v1[b], v1[c], v2[b], v2[c], v0[b], v0[c]);
                        var s2 = Side(v2[b], v2[c], v0[b], v0[c], v1[b], v1[c]);
                        if (s0 == 0d || s1 == 0d || s2 == 0d)
                            continue;
                        var firstB = Math.Max(_first[b], (int)Math.Ceiling(Math.Min(v0[b], Math.Min(v1[b], v2[b])) / h - 0.5d));
                        var lastB = Math.Min(_first[b] + _extent - 1, (int)Math.Floor(Math.Max(v0[b], Math.Max(v1[b], v2[b])) / h - 0.5d));
                        var firstC = Math.Max(_first[c], (int)Math.Ceiling(Math.Min(v0[c], Math.Min(v1[c], v2[c])) / h - 0.5d));
                        var lastC = Math.Min(_first[c] + _extent - 1, (int)Math.Floor(Math.Max(v0[c], Math.Max(v1[c], v2[c])) / h - 0.5d));
                        for (var ic = firstC; ic <= lastC; ic++)
                        {
                            var pc = (ic + 0.5d) * h;
                            for (var ib = firstB; ib <= lastB; ib++)
                            {
                                var pb = (ib + 0.5d) * h;
                                if (!Owns(Side(v0[b], v0[c], v1[b], v1[c], pb, pc), s0) || !Owns(Side(v1[b], v1[c], v2[b], v2[c], pb, pc), s1) || !Owns(Side(v2[b], v2[c], v0[b], v0[c], pb, pc), s2))
                                    continue;
                                if (triangle < 0)
                                {
                                    triangle = _triangleNormals.Count;
                                    _triangleNormals.Add(new Vector3((float)(n[0] / length), (float)(n[1] / length), (float)(n[2] / length)));
                                }
                                var depth = v0[axis] - (n[b] * (pb - v0[b]) + n[c] * (pc - v0[c])) / n[axis];
                                (_columns[axis][(ic - _first[c]) * _extent + ib - _first[b]] ??= []).Add(new Crossing((float)depth, (sbyte)Math.Sign(n[axis]), triangle));
                            }
                        }
                    }
                }
            }

            static void Load(Vector3 vertex, Span<double> target)
            {
                target[0] = vertex.X;
                target[1] = vertex.Y;
                target[2] = vertex.Z;
            }
        }

        /// <summary>
        /// Signed area of (a, b, p) with a and b put in lexicographic order first, so the two triangles sharing an edge get
        /// the very same number for the same point.
        /// </summary>
        private static double Side(double ax, double ay, double bx, double by, double px, double py)
        {
            if (ax > bx || (ax == bx && ay > by))
                (ax, ay, bx, by) = (bx, by, ax, ay);
            return (bx - ax) * (py - ay) - (by - ay) * (px - ax);
        }

        /// <summary>
        /// The point is on the triangle's side of the edge; a point exactly on the edge belongs to the triangle on the
        /// positive side (as if the point were nudged by an infinitesimal fixed vector), so exactly one of two neighbors owns it.
        /// </summary>
        private static bool Owns(double side, double interior) => side * interior > 0d || (side == 0d && interior > 0d);

        /// <summary>
        /// Solid where, along some axis, the nearest surface ahead shows its back and the nearest behind does not show its
        /// front, or the other way round; surfaces farther than <paramref name="range"/> do not count, and surfaces at the
        /// same place (two boxes touching) count together.
        /// </summary>
        public void Solidify(float range)
        {
            var slack = _voxel * 1e-3d;
            Span<int> coord = stackalloc int[3];
            for (var axis = 0; axis < 3; axis++)
            {
                var b = (axis + 1) % 3;
                var c = (axis + 2) % 3;
                for (var lane = 0; lane < _columns[axis].Length; lane++)
                {
                    var column = _columns[axis][lane];
                    if (column == null)
                        continue;
                    column.Sort(static (p, q) => p.Depth != q.Depth ? p.Depth.CompareTo(q.Depth) : p.Sign != q.Sign ? p.Sign.CompareTo(q.Sign) : p.Triangle.CompareTo(q.Triangle));
                    coord[b] = lane % _extent;
                    coord[c] = lane / _extent;
                    var next = 0;
                    for (var i = 0; i < _extent; i++)
                    {
                        var center = Center(axis, i);
                        while (next < column.Count && column[next].Depth < center)
                            next++;
                        var aheadBack = false;
                        var aheadFront = false;
                        if (next < column.Count && column[next].Depth - center <= range)
                        {
                            for (var j = next; j < column.Count && column[j].Depth <= column[next].Depth + slack; j++)
                            {
                                aheadBack |= column[j].Sign > 0;
                                aheadFront |= column[j].Sign < 0;
                            }
                        }
                        var behindBack = false;
                        var behindFront = false;
                        if (next > 0 && center - column[next - 1].Depth <= range)
                        {
                            for (var j = next - 1; j >= 0 && column[j].Depth >= column[next - 1].Depth - slack; j--)
                            {
                                behindBack |= column[j].Sign < 0;
                                behindFront |= column[j].Sign > 0;
                            }
                        }
                        if (!((aheadBack && !(behindFront && !behindBack)) || (behindBack && !(aheadFront && !aheadBack))))
                            continue;
                        coord[axis] = i;
                        _solid[Index(coord[0], coord[1], coord[2])] = true;
                    }
                }
            }
        }

        private bool IsSolid(int x, int y, int z) => _solid[Index(x, y, z)];

        // A node: a solid voxel with a free voxel in front, both inside the bounds.
        private bool IsFace(int x, int y, int z, int direction)
        {
            var ax = x + Step(direction, 0);
            var ay = y + Step(direction, 1);
            var az = z + Step(direction, 2);
            return IsSolid(x, y, z) && !IsSolid(ax, ay, az) && _insideX[x] && _insideZ[z] && _insideX[ax] && _insideZ[az];
        }

        private bool InChunk(int x, int y, int z) => x >= Margin && y >= Margin && z >= Margin && x < Margin + _size && y < Margin + _size && z < Margin + _size;

        /// <summary>
        /// The neighbor of a face across the edge on its tangent side <paramref name="k"/>: the free voxel beyond is solid
        /// (inner corner), else the solid voxel beyond exists (same plane, <paramref name="flat"/>), else the face wraps
        /// around its own voxel (outer edge). False where the bounds cut the surface off.
        /// </summary>
        private bool Neighbor(Face face, int k, out Face neighbor, out bool flat)
        {
            var axis = face.Direction >> 1;
            var tangent = Tangent(axis, k);
            var sx = face.X + Step(tangent, 0);
            var sy = face.Y + Step(tangent, 1);
            var sz = face.Z + Step(tangent, 2);
            var ax = sx + Step(face.Direction, 0);
            var ay = sy + Step(face.Direction, 1);
            var az = sz + Step(face.Direction, 2);
            flat = false;
            if (IsSolid(ax, ay, az))
                neighbor = new Face(ax, ay, az, tangent ^ 1);
            else if (IsSolid(sx, sy, sz))
            {
                neighbor = new Face(sx, sy, sz, face.Direction);
                flat = true;
            }
            else
                neighbor = face with { Direction = tangent };
            return IsFace(neighbor.X, neighbor.Y, neighbor.Z, neighbor.Direction);
        }

        /// <summary>
        /// The point where the line from the solid voxel's center to its free neighbor's leaves the mesh, with that
        /// triangle's normal; the midpoint and the axis direction when the sampling found no such crossing.
        /// </summary>
        private (Vector3 Position, Vector3 Normal) Snap(Face face)
        {
            var axis = face.Direction >> 1;
            var sign = (face.Direction & 1) == 0 ? 1 : -1;
            Span<int> coord = [face.X, face.Y, face.Z];
            Span<float> center = [(float)Center(0, face.X), (float)Center(1, face.Y), (float)Center(2, face.Z)];
            var from = center[axis];
            var to = (float)Center(axis, coord[axis] + sign);
            var column = _columns[axis][coord[(axis + 2) % 3] * _extent + coord[(axis + 1) % 3]];
            var found = false;
            var best = default(Crossing);
            var bestNormal = default(Vector3);
            if (column != null)
            {
                var slack = (float)_voxel * 1e-3f;
                foreach (var crossing in column)
                {
                    if (crossing.Sign != sign || crossing.Depth < MathF.Min(from, to) - slack || crossing.Depth > MathF.Max(from, to) + slack)
                        continue;
                    // Nearest to the free voxel; of several there, a fixed one, whatever order the triangles came in.
                    var normal = _triangleNormals[crossing.Triangle];
                    var distance = MathF.Abs(crossing.Depth - to);
                    var bestDistance = MathF.Abs(best.Depth - to);
                    if (found && (distance > bestDistance || (distance == bestDistance && !Before(normal, bestNormal))))
                        continue;
                    found = true;
                    best = crossing;
                    bestNormal = normal;
                }
            }
            Span<float> axisNormal = [0f, 0f, 0f];
            if (!found)
            {
                center[axis] = (from + to) * 0.5f;
                axisNormal[axis] = sign;
                return (new Vector3(center[0], center[1], center[2]), new Vector3(axisNormal[0], axisNormal[1], axisNormal[2]));
            }
            center[axis] = best.Depth;
            return (new Vector3(center[0], center[1], center[2]), bestNormal);
        }

        private static bool Before(Vector3 a, Vector3 b) => a.X != b.X ? a.X < b.X : a.Y != b.Y ? a.Y < b.Y : a.Z < b.Z;

        private SurfaceClass Classify(Vector3 normal)
        {
            if (normal.Y >= _build.GroundMinUp)
                return SurfaceClass.Ground;
            if (normal.Y <= _build.CeilingMaxUp)
                return SurfaceClass.Ceiling;
            return SurfaceClass.Wall;
        }

        private LinkKind Corner(Vector3 fromPosition, Vector3 fromNormal, Vector3 toPosition, Vector3 toNormal)
        {
            if (Vector3.Dot(fromNormal, toNormal) >= _build.FlatDot)
                return LinkKind.Surface;
            var step = toPosition - fromPosition;
            return Vector3.Dot(fromNormal, step) - Vector3.Dot(toNormal, step) > 0f ? LinkKind.Concave : LinkKind.Convex;
        }

        private static int Length(Vector3 from, Vector3 to) => Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(from, to) * 1000f));

        public NavChunk Finish()
        {
            var blocksPerEdge = _size >> 2;
            var blocks = blocksPerEdge * blocksPerEdge * blocksPerEdge;
            var solidBits = new ulong[blocks];
            var faceBits = new ulong[6][];
            var rank = new int[6][];
            var directionBase = new int[7];
            var faces = new List<Face>();
            var positions = new List<Vector3>();
            var normals = new List<Vector3>();
            var classes = new List<byte>();
            var clearance = new List<byte>();

            // Nodes in index order: direction, block, bit.
            for (var direction = 0; direction < 6; direction++)
            {
                faceBits[direction] = new ulong[blocks];
                rank[direction] = new int[blocks];
                for (var block = 0; block < blocks; block++)
                {
                    rank[direction][block] = faces.Count - directionBase[direction];
                    var bx = block % blocksPerEdge * 4 + Margin;
                    var by = block / blocksPerEdge % blocksPerEdge * 4 + Margin;
                    var bz = block / (blocksPerEdge * blocksPerEdge) * 4 + Margin;
                    for (var bit = 0; bit < 64; bit++)
                    {
                        var x = bx + (bit & 3);
                        var y = by + (bit >> 2 & 3);
                        var z = bz + (bit >> 4);
                        if (direction == 0 && IsSolid(x, y, z))
                            solidBits[block] |= 1UL << bit;
                        if (!IsFace(x, y, z, direction))
                            continue;
                        faceBits[direction][block] |= 1UL << bit;
                        var face = new Face(x, y, z, direction);
                        var (position, normal) = Snap(face);
                        faces.Add(face);
                        positions.Add(position);
                        normals.Add(normal);
                        classes.Add((byte)Classify(normal));
                    }
                }
                directionBase[direction + 1] = faces.Count;
            }
            var wide = Clearances();
            for (var node = 0; node < faces.Count; node++)
                clearance.Add((byte)wide.Measure(faces[node].X, faces[node].Y, faces[node].Z, positions[node], normals[node]));
            var count = faces.Count;
            if (count > NavNode.MaxIndex)
                throw new FormatException($"navigation: chunk {_cell} has {count} nodes, more than {NavNode.MaxIndex}; use larger cells or smaller chunks");

            int NodeOf(Face face)
            {
                var x = face.X - Margin;
                var y = face.Y - Margin;
                var z = face.Z - Margin;
                var (block, bit) = VoxelChunk.Locate(_size, x, y, z);
                return directionBase[face.Direction] + rank[face.Direction][block] + BitOperations.PopCount(faceBits[face.Direction][block] & ((1UL << bit) - 1));
            }

            // One neighbor per tangent direction; those in other chunks become candidate crossings.
            var neighbor = new int[count * 4];
            var flat = new bool[count * 4];
            var pairs = new List<Pair>();
            for (var node = 0; node < count; node++)
            {
                for (var k = 0; k < 4; k++)
                {
                    neighbor[node * 4 + k] = -1;
                    if (!Neighbor(faces[node], k, out var other, out var isFlat))
                        continue;
                    if (InChunk(other.X, other.Y, other.Z))
                    {
                        neighbor[node * 4 + k] = NodeOf(other);
                        flat[node * 4 + k] = isFlat;
                        continue;
                    }
                    pairs.Add(CrossingTo(node, faces[node], other, positions[node], normals[node], clearance[node], wide));
                }
            }

            var edgeStart = new int[count + 1];
            var edgeTarget = new List<int>(count * 6);
            var edgeKind = new List<byte>(count * 6);
            var edgeLength = new List<int>(count * 6);
            for (var node = 0; node < count; node++)
            {
                for (var k = 0; k < 4; k++)
                {
                    var other = neighbor[node * 4 + k];
                    if (other >= 0)
                        AddEdge(node, other, Kind(node, other));
                }
                // Diagonals across four coplanar faces, so paths on open surfaces are not staircases.
                for (var k1 = 0; k1 < 2; k1++)
                {
                    for (var k2 = 2; k2 < 4; k2++)
                    {
                        if (!flat[node * 4 + k1] || !flat[node * 4 + k2])
                            continue;
                        var a = neighbor[node * 4 + k1];
                        var b = neighbor[node * 4 + k2];
                        if (!flat[a * 4 + k2] || !flat[b * 4 + k1] || neighbor[a * 4 + k2] != neighbor[b * 4 + k1])
                            continue;
                        var diagonal = neighbor[a * 4 + k2];
                        if (Kind(node, a) == LinkKind.Surface && Kind(node, b) == LinkKind.Surface && Kind(a, diagonal) == LinkKind.Surface && Kind(b, diagonal) == LinkKind.Surface && Kind(node, diagonal) == LinkKind.Surface)
                            AddEdge(node, diagonal, LinkKind.Surface);
                    }
                }
                edgeStart[node + 1] = edgeTarget.Count;
            }

            var (portalNodes, portalLinkStart, portalLinks) = Portals(pairs);
            return new NavChunk(_cell, _build.Cell, new VoxelChunk(_size, solidBits, null), faceBits, [.. positions], [.. normals], [.. classes], [.. clearance], edgeStart, [.. edgeTarget], [.. edgeKind], [.. edgeLength], portalNodes, portalLinkStart, portalLinks);

            LinkKind Kind(int from, int to) => Corner(positions[from], normals[from], positions[to], normals[to]);

            void AddEdge(int from, int to, LinkKind kind)
            {
                edgeTarget.Add(to);
                edgeKind.Add((byte)kind);
                edgeLength.Add(Length(positions[from], positions[to]));
            }
        }

        // Every face of the grid, chunk and margin: what a body can touch.
        private NavClearance Clearances()
        {
            var wide = new NavClearance(_extent, _build.Cell);
            for (var z = 1; z < _extent - 1; z++)
            {
                for (var y = 1; y < _extent - 1; y++)
                {
                    for (var x = 1; x < _extent - 1; x++)
                    {
                        if (!IsSolid(x, y, z))
                            continue;
                        for (var direction = 0; direction < 6; direction++)
                        {
                            if (!IsFace(x, y, z, direction))
                                continue;
                            var (position, normal) = Snap(new Face(x, y, z, direction));
                            wide.Add(x, y, z, position, normal);
                        }
                    }
                }
            }
            return wide;
        }

        // The crossing from an own node to a face of another chunk. The neighbor computes the same crossing from its side:
        // same kind, same length, same key.
        private Pair CrossingTo(int node, Face own, Face other, Vector3 position, Vector3 normal, int clearance, NavClearance wide)
        {
            var ox = other.X < Margin ? -1 : other.X - Margin >= _size ? 1 : 0;
            var oy = other.Y < Margin ? -1 : other.Y - Margin >= _size ? 1 : 0;
            var oz = other.Z < Margin ? -1 : other.Z - Margin >= _size ? 1 : 0;
            var (otherPosition, otherNormal) = Snap(other);
            var twinVoxel = ((other.Z - Margin - oz * _size) * _size + other.Y - Margin - oy * _size) * _size + other.X - Margin - ox * _size;
            var ownFirst = new CellId(0, 0, 0).CompareTo(new CellId(ox, oy, oz)) < 0;
            var first = ownFirst ? own : other;
            var second = ownFirst ? other : own;
            // Kind and length are measured from the lower cell's node, so both sides get the same numbers.
            var kind = ownFirst ? Corner(position, normal, otherPosition, otherNormal) : Corner(otherPosition, otherNormal, position, normal);
            var length = ownFirst ? Length(position, otherPosition) : Length(otherPosition, position);
            var narrower = Math.Min(clearance, wide.Measure(other.X, other.Y, other.Z, otherPosition, otherNormal));
            return new Pair(node, (oz + 1) * 9 + (oy + 1) * 3 + ox + 1, twinVoxel, other.Direction, kind, length, narrower, first.Direction, second.Direction, first.X + _first[0], first.Y + _first[1], first.Z + _first[2]);
        }

        /// <summary>
        /// Of every run of crossings few pairs stay: crossings to the same neighbor with the same face directions whose
        /// lower-cell voxels lie in the same tile of <see cref="NavBuildParams.Portal"/> voxels and touch one another form a
        /// run. The widest one is a portal (of equally wide ones that nearest to the middle, in voxel order), and so is the
        /// widest of every part that is cut off by narrower crossings: whatever the size of a body, each stretch of the run
        /// it fits through has a portal it fits through. Both chunks see the same crossings, so both keep the same pairs.
        /// </summary>
        private (int[] Nodes, int[] LinkStart, NavPortalLink[] Links) Portals(List<Pair> pairs)
        {
            var tile = _build.Portal;
            pairs.Sort((p, q) =>
            {
                Span<int> a = [p.Offset, p.FirstDirection, p.SecondDirection, FloorDiv(p.FirstZ, tile), FloorDiv(p.FirstY, tile), FloorDiv(p.FirstX, tile), p.FirstZ, p.FirstY, p.FirstX, p.Own, p.TwinVoxel, p.TwinDirection];
                Span<int> b = [q.Offset, q.FirstDirection, q.SecondDirection, FloorDiv(q.FirstZ, tile), FloorDiv(q.FirstY, tile), FloorDiv(q.FirstX, tile), q.FirstZ, q.FirstY, q.FirstX, q.Own, q.TwinVoxel, q.TwinDirection];
                return a.SequenceCompareTo(b);
            });
            var kept = new List<Pair>();
            var run = new List<int>();
            var runOf = new int[pairs.Count];
            for (var start = 0; start < pairs.Count;)
            {
                var end = start + 1;
                while (end < pairs.Count && SameGroup(pairs[start], pairs[end], tile))
                    end++;
                // Runs inside the group: flood over crossings whose voxels are one step apart.
                for (var i = start; i < end; i++)
                    runOf[i] = -1;
                for (var seed = start; seed < end; seed++)
                {
                    if (runOf[seed] >= 0)
                        continue;
                    run.Clear();
                    run.Add(seed);
                    runOf[seed] = seed;
                    for (var next = 0; next < run.Count; next++)
                    {
                        var from = pairs[run[next]];
                        for (var i = start; i < end; i++)
                        {
                            if (runOf[i] >= 0 || !Touch(from, pairs[i]))
                                continue;
                            runOf[i] = seed;
                            run.Add(i);
                        }
                    }
                    run.Sort();
                    var middle = run[run.Count / 2];
                    run.Sort((p, q) => pairs[p].Clearance != pairs[q].Clearance ? pairs[q].Clearance.CompareTo(pairs[p].Clearance) : Math.Abs(p - middle) != Math.Abs(q - middle) ? Math.Abs(p - middle).CompareTo(Math.Abs(q - middle)) : p.CompareTo(q));
                    KeepWidest(pairs, run, kept);
                }
                start = end;
            }
            kept.Sort((p, q) => p.Own != q.Own ? p.Own.CompareTo(q.Own) : p.Offset != q.Offset ? p.Offset.CompareTo(q.Offset) : p.TwinVoxel != q.TwinVoxel ? p.TwinVoxel.CompareTo(q.TwinVoxel) : p.TwinDirection.CompareTo(q.TwinDirection));
            var nodes = new List<int>();
            var linkStart = new List<int>();
            var links = new NavPortalLink[kept.Count];
            for (var i = 0; i < kept.Count; i++)
            {
                var pair = kept[i];
                if (nodes.Count == 0 || nodes[^1] != pair.Own)
                {
                    nodes.Add(pair.Own);
                    linkStart.Add(i);
                }
                links[i] = new NavPortalLink((sbyte)(pair.Offset % 3 - 1), (sbyte)(pair.Offset / 3 % 3 - 1), (sbyte)(pair.Offset / 9 - 1), pair.TwinVoxel, (byte)pair.TwinDirection, pair.Kind, pair.Length);
            }
            linkStart.Add(kept.Count);
            return ([.. nodes], [.. linkStart], links);
        }

        // `run` is sorted from wide to narrow: a crossing that touches no wider one is the widest of its part.
        private static void KeepWidest(List<Pair> pairs, List<int> run, List<Pair> kept)
        {
            Span<bool> reached = stackalloc bool[run.Count];
            for (var i = 0; i < run.Count; i++)
            {
                if (reached[i])
                    continue;
                kept.Add(pairs[run[i]]);
                // Everything of the same width that hangs together with it belongs to the same part; what is narrower is
                // reached through it or through another wider one.
                Spread(pairs, run, reached, i);
            }
        }

        private static void Spread(List<Pair> pairs, List<int> run, Span<bool> reached, int from)
        {
            reached[from] = true;
            for (var i = 0; i < run.Count; i++)
            {
                if (!reached[i] && pairs[run[i]].Clearance <= pairs[run[from]].Clearance && Touch(pairs[run[from]], pairs[run[i]]))
                    Spread(pairs, run, reached, i);
            }
        }

        // The lower-cell voxels are one step apart.
        private static bool Touch(Pair p, Pair q) => Math.Abs(p.FirstX - q.FirstX) + Math.Abs(p.FirstY - q.FirstY) + Math.Abs(p.FirstZ - q.FirstZ) == 1;

        private static bool SameGroup(Pair p, Pair q, int tile) => p.Offset == q.Offset && p.FirstDirection == q.FirstDirection && p.SecondDirection == q.SecondDirection && FloorDiv(p.FirstX, tile) == FloorDiv(q.FirstX, tile) && FloorDiv(p.FirstY, tile) == FloorDiv(q.FirstY, tile) && FloorDiv(p.FirstZ, tile) == FloorDiv(q.FirstZ, tile);

        private static int FloorDiv(int value, int divisor) => (int)Math.Floor((double)value / divisor);
    }
}
