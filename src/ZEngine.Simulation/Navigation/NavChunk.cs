using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// The voxels of one chunk, shared by the three navigation layers (S8): leaves of 4 x 4 x 4 voxels, one 64-bit word per
/// medium. Block order is (z, y, x), bit order inside a block likewise. Water has no source yet, so its words are absent.
/// </summary>
public sealed class VoxelChunk
{
    private readonly ulong[] _solid;
    private readonly ulong[]? _water;

    internal VoxelChunk(int size, ulong[] solid, ulong[]? water)
    {
        Size = size;
        _solid = solid;
        _water = water;
    }

    /// <summary>Voxels along an edge; a multiple of 4.</summary>
    public int Size { get; }

    public ReadOnlySpan<ulong> Solid => _solid;

    public NavMedium Medium(int x, int y, int z)
    {
        var (block, bit) = Locate(Size, x, y, z);
        if ((_solid[block] >> bit & 1) != 0)
            return NavMedium.Solid;
        return _water != null && (_water[block] >> bit & 1) != 0 ? NavMedium.Water : NavMedium.Air;
    }

    /// <summary>Block and bit of a voxel in a chunk of <paramref name="size"/> voxels.</summary>
    public static (int Block, int Bit) Locate(int size, int x, int y, int z)
    {
        var blocks = size >> 2;
        return (((z >> 2) * blocks + (y >> 2)) * blocks + (x >> 2), ((z & 3) * 4 + (y & 3)) * 4 + (x & 3));
    }
}

/// <summary>A crossing of a portal node into a neighbor chunk: the neighbor (offset in cells), the face over there (voxel and direction), kind and length.</summary>
public readonly record struct NavPortalLink(sbyte OffsetX, sbyte OffsetY, sbyte OffsetZ, int Voxel, byte Direction, LinkKind Kind, int Length);

/// <summary>
/// The surface layer of one chunk of the navigation graph (S8): one node per solid voxel face next to a free voxel, placed
/// on the real surface with its real normal. Nodes are not stored by voxel: a face's index is its rank among the set bits
/// of the six face bit sets (direction, then block, then bit), so per-node data are flat arrays. Links inside the chunk
/// join neighbors along a surface, around inner corners and over outer edges, plus diagonals on flat faces. Links into
/// other chunks exist only at portal nodes: of every run of crossings on a chunk boundary one pair is kept, the same pair
/// on both sides, and it names the node over there by voxel and direction so that the neighbor need not be loaded.
/// Every node also has a tag mask and the chunk a gate table; both are empty until phase 2 fills them.
/// Derived data, immutable, a pure function of the geometry around the chunk and the build parameters.
/// </summary>
public sealed class NavChunk
{
    private const uint Magic = 0x434E455A; // "ZENC"
    private const int FormatVersion = 2;
    private const byte ClassMask = 3;
    private const byte PortalFlag = 4;

    private readonly ulong[][] _faces;
    private readonly int[][] _rank;
    private readonly int[] _directionBase;
    private readonly Vector3[] _positions;
    private readonly Vector3[] _normals;
    private readonly byte[] _flags;
    private readonly byte[] _clearance;
    private readonly uint[] _tags;
    private readonly int[] _edgeStart;
    private readonly int[] _edgeTarget;
    private readonly byte[] _edgeKind;
    private readonly int[] _edgeLength;
    private readonly int[] _portalNodes;
    private readonly int[] _portalLinkStart;
    private readonly NavPortalLink[] _portalLinks;
    private readonly int[] _gateNodes;
    private readonly int[] _gateIds;

    internal NavChunk(CellId cell, float voxel, VoxelChunk voxels, ulong[][] faces, Vector3[] positions, Vector3[] normals, byte[] classes, byte[] clearance, int[] edgeStart, int[] edgeTarget, byte[] edgeKind, int[] edgeLength, int[] portalNodes, int[] portalLinkStart, NavPortalLink[] portalLinks)
    {
        Cell = cell;
        Voxel = voxel;
        Voxels = voxels;
        _faces = faces;
        _positions = positions;
        _normals = normals;
        _flags = classes;
        _clearance = clearance;
        _tags = new uint[positions.Length];
        _edgeStart = edgeStart;
        _edgeTarget = edgeTarget;
        _edgeKind = edgeKind;
        _edgeLength = edgeLength;
        _portalNodes = portalNodes;
        _portalLinkStart = portalLinkStart;
        _portalLinks = portalLinks;
        _gateNodes = [];
        _gateIds = [];
        foreach (var node in portalNodes)
            _flags[node] |= PortalFlag;

        _rank = new int[6][];
        _directionBase = new int[7];
        for (var direction = 0; direction < 6; direction++)
        {
            var bits = faces[direction];
            var rank = _rank[direction] = new int[bits.Length];
            var count = 0;
            for (var block = 0; block < bits.Length; block++)
            {
                rank[block] = count;
                count += BitOperations.PopCount(bits[block]);
            }
            _directionBase[direction + 1] = _directionBase[direction] + count;
        }
        if (_directionBase[6] != positions.Length)
            throw new InvalidDataException("navigation chunk: the face bits and the node arrays disagree");
        ContentHash = Fnv1a64.Hash(ToBytes());
    }

    public CellId Cell { get; }

    /// <summary>Voxel edge length, meters.</summary>
    public float Voxel { get; }

    public VoxelChunk Voxels { get; }

    public int NodeCount => _positions.Length;

    public int EdgeCount => _edgeTarget.Length;

    /// <summary>FNV-1a 64 of <see cref="ToBytes"/>: identifies the chunk in state exports.</summary>
    public ulong ContentHash { get; }

    public Vector3 Position(int node) => _positions[node];

    public Vector3 Normal(int node) => _normals[node];

    public SurfaceClass Class(int node) => (SurfaceClass)(_flags[node] & ClassMask);

    /// <summary>Radius of the largest body that fits on the node, in steps of 1 / <see cref="NavChunkBuilder.ClearancePerVoxel"/> voxel, at most <see cref="NavChunkBuilder.MaxClearance"/>.</summary>
    public int Clearance(int node) => _clearance[node];

    /// <summary>Label mask of the node (the labels are declared by the game; none exist yet).</summary>
    public uint Tags(int node) => _tags[node];

    public bool IsPortal(int node) => (_flags[node] & PortalFlag) != 0;

    /// <summary>Links of <paramref name="node"/> inside the chunk are the edge indices [first, end).</summary>
    public (int First, int End) Edges(int node) => (_edgeStart[node], _edgeStart[node + 1]);

    public int EdgeTarget(int edge) => _edgeTarget[edge];

    public LinkKind EdgeKind(int edge) => (LinkKind)_edgeKind[edge];

    /// <summary>Straight distance between the two nodes in millimeters, rounded up.</summary>
    public int EdgeLength(int edge) => _edgeLength[edge];

    /// <summary>Nodes with a crossing into another chunk, in node order.</summary>
    public ReadOnlySpan<int> PortalNodes => _portalNodes;

    /// <summary>Position of <paramref name="node"/> in <see cref="PortalNodes"/>, or -1.</summary>
    public int PortalIndex(int node) => IsPortal(node) ? Array.BinarySearch(_portalNodes, node) : -1;

    /// <summary>Crossings of portal <paramref name="portal"/> are the link indices [first, end).</summary>
    public (int First, int End) PortalLinks(int portal) => (_portalLinkStart[portal], _portalLinkStart[portal + 1]);

    public int PortalLinkCount => _portalLinks.Length;

    public NavPortalLink PortalLink(int link) => _portalLinks[link];

    /// <summary>Nodes behind a gate (D31) with the gate's number, in node order. Empty until phase 2.</summary>
    public ReadOnlySpan<int> GateNodes => _gateNodes;

    public ReadOnlySpan<int> GateIds => _gateIds;

    /// <summary>The node on face <paramref name="direction"/> (+X, -X, +Y, -Y, +Z, -Z) of a voxel, or -1 when that face is not exposed.</summary>
    public int NodeAt(int x, int y, int z, int direction)
    {
        var (block, bit) = VoxelChunk.Locate(Voxels.Size, x, y, z);
        var bits = _faces[direction][block];
        if ((bits >> bit & 1) == 0)
            return -1;
        return _directionBase[direction] + _rank[direction][block] + BitOperations.PopCount(bits & ((1UL << bit) - 1));
    }

    /// <summary>Like <see cref="NodeAt(int, int, int, int)"/> for a voxel index (z, y, x order).</summary>
    public int NodeAt(int voxel, int direction)
    {
        var size = Voxels.Size;
        return NodeAt(voxel % size, voxel / size % size, voxel / (size * size), direction);
    }

    /// <summary>Canonical binary form (little endian): the same chunk always gives the same bytes.</summary>
    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(Cell.X);
            writer.Write(Cell.Y);
            writer.Write(Cell.Z);
            writer.Write(Voxel);
            writer.Write(Voxels.Size);
            writer.Write(NodeCount);
            writer.Write(EdgeCount);
            writer.Write(_portalNodes.Length);
            writer.Write(_portalLinks.Length);
            writer.Write(MemoryMarshal.AsBytes(Voxels.Solid));
            foreach (var bits in _faces)
                writer.Write(MemoryMarshal.AsBytes(bits.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(_positions.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(_normals.AsSpan()));
            foreach (var flags in _flags)
                writer.Write((byte)(flags & ClassMask));
            writer.Write(_clearance);
            writer.Write(MemoryMarshal.AsBytes(_edgeStart.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(_edgeTarget.AsSpan()));
            writer.Write(_edgeKind);
            writer.Write(MemoryMarshal.AsBytes(_edgeLength.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(_portalNodes.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(_portalLinkStart.AsSpan()));
            foreach (var link in _portalLinks)
            {
                writer.Write(link.OffsetX);
                writer.Write(link.OffsetY);
                writer.Write(link.OffsetZ);
                writer.Write(link.Voxel);
                writer.Write(link.Direction);
                writer.Write((byte)link.Kind);
                writer.Write(link.Length);
            }
        }
        return stream.ToArray();
    }

    /// <summary>Reads <see cref="ToBytes"/> output; throws <see cref="InvalidDataException"/> on anything inconsistent (a truncated or foreign cache file).</summary>
    public static NavChunk FromBytes(byte[] bytes)
    {
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
                throw new InvalidDataException("not a navigation chunk of this format");
            var cell = new CellId(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
            var voxel = reader.ReadSingle();
            var size = reader.ReadInt32();
            var nodes = reader.ReadInt32();
            var edges = reader.ReadInt32();
            var portals = reader.ReadInt32();
            var links = reader.ReadInt32();
            if (size is < 8 or > 128 || size % 4 != 0 || nodes < 0 || nodes > NavNode.MaxIndex || edges < 0 || portals < 0 || portals > nodes || links < portals || (long)nodes * 26 + (long)edges * 9 + (long)links * 13 > bytes.Length)
                throw new InvalidDataException("navigation chunk header is out of range");
            var blocks = size * size * size / 64;
            var solid = ReadArray<ulong>(reader, blocks);
            var faces = new ulong[6][];
            for (var direction = 0; direction < 6; direction++)
                faces[direction] = ReadArray<ulong>(reader, blocks);
            var positions = ReadArray<Vector3>(reader, nodes);
            var normals = ReadArray<Vector3>(reader, nodes);
            var classes = reader.ReadBytes(nodes);
            var clearance = reader.ReadBytes(nodes);
            var edgeStart = ReadArray<int>(reader, nodes + 1);
            var edgeTarget = ReadArray<int>(reader, edges);
            var edgeKind = reader.ReadBytes(edges);
            var edgeLength = ReadArray<int>(reader, edges);
            var portalNodes = ReadArray<int>(reader, portals);
            var portalLinkStart = ReadArray<int>(reader, portals + 1);
            var portalLinks = new NavPortalLink[links];
            for (var i = 0; i < links; i++)
                portalLinks[i] = new NavPortalLink(reader.ReadSByte(), reader.ReadSByte(), reader.ReadSByte(), reader.ReadInt32(), reader.ReadByte(), (LinkKind)reader.ReadByte(), reader.ReadInt32());
            if (classes.Length != nodes || clearance.Length != nodes || edgeKind.Length != edges || reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("navigation chunk is truncated or has trailing data");
            if (edgeStart[0] != 0 || edgeStart[nodes] != edges || portalLinkStart[0] != 0 || portalLinkStart[portals] != links)
                throw new InvalidDataException("navigation chunk tables are inconsistent");
            for (var node = 0; node < nodes; node++)
            {
                if (edgeStart[node + 1] < edgeStart[node] || classes[node] > (byte)SurfaceClass.Ceiling || clearance[node] > NavChunkBuilder.MaxClearance)
                    throw new InvalidDataException("navigation chunk node table is inconsistent");
            }
            for (var edge = 0; edge < edges; edge++)
            {
                if (edgeTarget[edge] < 0 || edgeTarget[edge] >= nodes || edgeKind[edge] > (byte)LinkKind.Convex || edgeLength[edge] < 1)
                    throw new InvalidDataException("navigation chunk edge table is inconsistent");
            }
            for (var portal = 0; portal < portals; portal++)
            {
                if (portalNodes[portal] < 0 || portalNodes[portal] >= nodes || (portal > 0 && portalNodes[portal] <= portalNodes[portal - 1]) || portalLinkStart[portal + 1] <= portalLinkStart[portal])
                    throw new InvalidDataException("navigation chunk portal table is inconsistent");
            }
            foreach (var link in portalLinks)
            {
                if (link.OffsetX is < -1 or > 1 || link.OffsetY is < -1 or > 1 || link.OffsetZ is < -1 or > 1 || (link.OffsetX == 0 && link.OffsetY == 0 && link.OffsetZ == 0) || link.Voxel < 0 || link.Voxel >= size * size * size || link.Direction > 5 || link.Kind > LinkKind.Convex || link.Length < 1)
                    throw new InvalidDataException("navigation chunk portal links are inconsistent");
            }
            return new NavChunk(cell, voxel, new VoxelChunk(size, solid, null), faces, positions, normals, classes, clearance, edgeStart, edgeTarget, edgeKind, edgeLength, portalNodes, portalLinkStart, portalLinks);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("navigation chunk is truncated");
        }
    }

    private static T[] ReadArray<T>(BinaryReader reader, int count) where T : unmanaged
    {
        var result = new T[count];
        var bytes = MemoryMarshal.AsBytes(result.AsSpan());
        if (reader.Read(bytes) != bytes.Length)
            throw new EndOfStreamException();
        return result;
    }
}
