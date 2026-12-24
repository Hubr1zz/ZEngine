using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>A set of world-space collision triangles, counter-clockwise seen from outside. The arrays are shared, never changed.</summary>
public readonly record struct NavTriangles(Vector3[] Vertices, int[] Indices)
{
    public static NavTriangles Empty { get; } = new([], []);
}

/// <summary>
/// The collision geometry navigation chunks are built from (S8). Everything here is a pure function of the level and may
/// be called from any thread: a chunk built now and one built for a replay are the same.
/// </summary>
public interface INavGeometry
{
    /// <summary>Edge length of a chunk, meters.</summary>
    float ChunkSize { get; }

    /// <summary>True when the chunk can have nodes.</summary>
    bool Contains(CellId cell);

    /// <summary>
    /// Adds the triangles the build of <paramref name="cell"/> reads: everything within <see cref="Range"/> of the chunk and
    /// its margin. The same triangle may come more than once.
    /// </summary>
    void Collect(CellId cell, List<NavTriangles> into);

    /// <summary>How far (m) from a voxel a surface may be and still decide whether the voxel is solid; infinity when <see cref="Collect"/> gives the whole level.</summary>
    float Range { get; }

    /// <summary>When set, nodes exist only where the voxel and the free voxel in front of it lie inside this box in X and Z (an open sheet has no rim to climb).</summary>
    (Vector3 Min, Vector3 Max)? Bounds { get; }
}

/// <summary>The mesh of a <see cref="Terrain"/> as navigation geometry: every chunk reads the whole mesh.</summary>
public sealed class TerrainNavGeometry : INavGeometry
{
    private readonly NavTriangles _mesh;
    private readonly Vector3 _min;
    private readonly Vector3 _max;

    public TerrainNavGeometry(Vector3[] vertices, int[] indices, NavBuildParams build)
    {
        if (indices.Length < 3 || indices.Length % 3 != 0)
            throw new ArgumentException("the mesh needs whole triangles", nameof(indices));
        _mesh = new NavTriangles(vertices, indices);
        ChunkSize = build.Chunk;
        var min = vertices[indices[0]];
        var max = min;
        foreach (var index in indices)
        {
            min = Vector3.Min(min, vertices[index]);
            max = Vector3.Max(max, vertices[index]);
        }
        // X and Z: voxel centers inside the mesh bounds only. Y: a layer under the lowest surface and two over the highest.
        var cell = build.Cell;
        _min = new Vector3(MathF.Floor(min.X / cell) * cell, MathF.Floor(min.Y / cell) * cell - cell, MathF.Floor(min.Z / cell) * cell);
        _max = new Vector3(_min.X + MathF.Max(1f, MathF.Ceiling((max.X - _min.X) / cell)) * cell, _min.Y + (MathF.Max(1f, MathF.Ceiling((max.Y - _min.Y) / cell)) + 2f) * cell, _min.Z + MathF.Max(1f, MathF.Ceiling((max.Z - _min.Z) / cell)) * cell);
    }

    public float ChunkSize { get; }

    public float Range => float.PositiveInfinity;

    public (Vector3 Min, Vector3 Max)? Bounds => (_min, _max);

    /// <summary>The chunks that touch the mesh, in cell order.</summary>
    public IEnumerable<CellId> Cells
    {
        get
        {
            // The upper bounds are exclusive: a box that ends on a chunk boundary does not reach into the next chunk.
            var last = _max - new Vector3(ChunkSize * 1e-4f);
            return CellId.Overlapping(_min, Vector3.Max(_min, last), ChunkSize).Order();
        }
    }

    public bool Contains(CellId cell)
    {
        var low = cell.Min(ChunkSize);
        var high = cell.Max(ChunkSize);
        return low.X < _max.X && low.Y < _max.Y && low.Z < _max.Z && high.X > _min.X && high.Y > _min.Y && high.Z > _min.Z;
    }

    public void Collect(CellId cell, List<NavTriangles> into) => into.Add(_mesh);

    /// <summary>Identifies the chunks built from this mesh with <paramref name="build"/>: mesh, parameters and builder version.</summary>
    public ulong Key(NavBuildParams build)
    {
        using var stream = new MemoryStream();
        stream.Write(MemoryMarshal.AsBytes(_mesh.Vertices.AsSpan()));
        stream.Write(MemoryMarshal.AsBytes(_mesh.Indices.AsSpan()));
        stream.Write(Encoding.UTF8.GetBytes(build.ToText()));
        stream.WriteByte(NavChunkBuilder.Version);
        return Fnv1a64.Hash(stream.ToArray());
    }
}

/// <summary>
/// The solids of a streamed world as navigation geometry: a chunk reads the triangles of its cell and the 26 around it
/// (<see cref="ICellSource.Triangles"/>), so its voxels do not depend on which cells are loaded.
/// </summary>
public sealed class StreamNavGeometry(ICellSource source, int margin, float voxel) : INavGeometry
{
    public float ChunkSize => source.Settings.Cell;

    /// <summary>A voxel of the margin still finds everything this near in the 27 cells.</summary>
    public float Range => ChunkSize - margin * voxel;

    public (Vector3 Min, Vector3 Max)? Bounds => null;

    public bool Contains(CellId cell) => source.Contains(cell);

    public void Collect(CellId cell, List<NavTriangles> into)
    {
        for (var x = -1; x <= 1; x++)
        {
            for (var y = -1; y <= 1; y++)
            {
                for (var z = -1; z <= 1; z++)
                {
                    var near = new CellId(cell.X + x, cell.Y + y, cell.Z + z);
                    if (!source.Contains(near))
                        continue;
                    var triangles = source.Triangles(near);
                    if (triangles.Indices.Length > 0)
                        into.Add(triangles);
                }
            }
        }
    }
}
