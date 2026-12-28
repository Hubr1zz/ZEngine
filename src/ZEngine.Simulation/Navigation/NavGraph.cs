using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// The navigation graph a simulation reads at the moment (S8): the <see cref="NavChunk"/>s that are attached, each in a
/// slot, and the portal crossings between those of them that are neighbors. Chunks come and go at ticks the state decides
/// (<see cref="NavSystem.Sync"/>); in between the graph does not change, so any number of threads may read it.
/// <see cref="Version"/> counts the changes: whatever was computed on an older version is recomputed.
/// </summary>
public sealed class NavGraph
{
    private readonly NavChunk?[] _chunks = new NavChunk?[NavNode.MaxSlots];
    private readonly NavNode[]?[] _twins = new NavNode[]?[NavNode.MaxSlots];
    private readonly int[] _portalBase = new int[NavNode.MaxSlots];
    private readonly Dictionary<CellId, int> _slots = [];
    private readonly List<int> _detached = [];
    private int _high;

    public NavGraph(float voxel, int chunkVoxels)
    {
        Voxel = voxel;
        ChunkVoxels = chunkVoxels;
    }

    /// <summary>Voxel edge length, meters.</summary>
    public float Voxel { get; }

    /// <summary>Voxels along a chunk edge.</summary>
    public int ChunkVoxels { get; }

    /// <summary>Changes of the chunk set so far. Not state: only whether it changed between two looks matters.</summary>
    public int Version { get; private set; }

    public int ChunkCount => _slots.Count;

    /// <summary>One more than the highest slot in use.</summary>
    public int SlotEnd => _high;

    /// <summary>Slots whose chunk left in the last change; they are not reused before the next one.</summary>
    public IReadOnlyList<int> Detached => _detached;

    /// <summary>Portal nodes of all attached chunks; <see cref="PortalBase"/> numbers them.</summary>
    public int PortalCount { get; private set; }

    public int NodeCount { get; private set; }

    /// <summary>The chunk in <paramref name="slot"/>, or null.</summary>
    public NavChunk? Chunk(int slot) => _chunks[slot];

    /// <summary>The slot of the chunk of <paramref name="cell"/>, or -1.</summary>
    public int SlotOf(CellId cell) => _slots.TryGetValue(cell, out var slot) ? slot : -1;

    /// <summary>Attached cells with their slots, in cell order.</summary>
    public IEnumerable<KeyValuePair<CellId, int>> Slots => _slots.OrderBy(pair => pair.Key);

    /// <summary>Number of the first portal node of the chunk in <paramref name="slot"/> among all portal nodes.</summary>
    public int PortalBase(int slot) => _portalBase[slot];

    /// <summary>Every node, in node order.</summary>
    public IEnumerable<NavNode> Nodes
    {
        get
        {
            for (var slot = 0; slot < _high; slot++)
            {
                for (var index = 0; index < (_chunks[slot]?.NodeCount ?? 0); index++)
                    yield return new NavNode(slot, index);
            }
        }
    }

    public bool Contains(NavNode node) => !node.IsNone && _chunks[node.Slot] is { } chunk && node.Index < chunk.NodeCount;

    public Vector3 Position(NavNode node) => _chunks[node.Slot]!.Position(node.Index);

    public Vector3 Normal(NavNode node) => _chunks[node.Slot]!.Normal(node.Index);

    public SurfaceClass Class(NavNode node) => _chunks[node.Slot]!.Class(node.Index);

    /// <summary>See <see cref="NavChunk.Clearance"/>.</summary>
    public int Clearance(NavNode node) => _chunks[node.Slot]!.Clearance(node.Index);

    public uint Tags(NavNode node) => _chunks[node.Slot]!.Tags(node.Index);

    /// <summary>Links out of <paramref name="node"/>: those inside its chunk, then its portal crossings. Every link has its mirror image, so these are the links into the node as well.</summary>
    public int EdgeCount(NavNode node)
    {
        var chunk = _chunks[node.Slot]!;
        var (first, end) = chunk.Edges(node.Index);
        var portal = chunk.PortalIndex(node.Index);
        if (portal < 0)
            return end - first;
        var (firstLink, endLink) = chunk.PortalLinks(portal);
        return end - first + endLink - firstLink;
    }

    /// <summary>Link <paramref name="index"/> (below <see cref="EdgeCount"/>) of <paramref name="node"/>; its target is none when it crosses into a chunk that is not attached.</summary>
    public NavEdge Edge(NavNode node, int index)
    {
        var chunk = _chunks[node.Slot]!;
        var (first, end) = chunk.Edges(node.Index);
        if (index < end - first)
            return new NavEdge(new NavNode(node.Slot, chunk.EdgeTarget(first + index)), chunk.EdgeKind(first + index), chunk.EdgeLength(first + index));
        var link = chunk.PortalLinks(chunk.PortalIndex(node.Index)).First + index - (end - first);
        var crossing = chunk.PortalLink(link);
        return new NavEdge(_twins[node.Slot]![link], crossing.Kind, crossing.Length);
    }

    /// <summary>Where portal crossing <paramref name="link"/> of the chunk in <paramref name="slot"/> leads, none while the neighbor is not attached.</summary>
    public NavNode Twin(int slot, int link) => _twins[slot]![link];

    /// <summary>
    /// Node closest to <paramref name="position"/>, preferring nodes whose normal agrees with <paramref name="up"/> (pass
    /// zero for no preference); looks at the free voxels within two voxels, none when there is no node (far from any
    /// surface, or the chunk is not attached). Ties go to the lower node.
    /// </summary>
    public NavNode Nearest(Vector3 position, Vector3 up) => Nearest(position, up, null);

    /// <summary>The same among the nodes the body of <paramref name="body"/> is not too wide for; when there is none that near, among all.</summary>
    public NavNode NearestFor(NavCostTable body, Vector3 position, Vector3 up)
    {
        var node = Nearest(position, up, body);
        return node.IsNone ? Nearest(position, up, null) : node;
    }

    private NavNode Nearest(Vector3 position, Vector3 up, NavCostTable? body)
    {
        var cx = (int)MathF.Floor(position.X / Voxel);
        var cy = (int)MathF.Floor(position.Y / Voxel);
        var cz = (int)MathF.Floor(position.Z / Voxel);
        var best = NavNode.None;
        var bestScore = float.MaxValue;
        var normalWeight = Voxel * Voxel;
        for (var reach = 1; reach <= 2 && best.IsNone; reach++)
        {
            for (var z = cz - reach; z <= cz + reach; z++)
            {
                for (var y = cy - reach; y <= cy + reach; y++)
                {
                    for (var x = cx - reach; x <= cx + reach; x++)
                    {
                        // The nodes that face into free voxel (x, y, z): the six solid voxels around it.
                        for (var direction = 0; direction < 6; direction++)
                        {
                            var axis = direction >> 1;
                            var sign = (direction & 1) == 0 ? 1 : -1;
                            var node = NodeAt(x - (axis == 0 ? sign : 0), y - (axis == 1 ? sign : 0), z - (axis == 2 ? sign : 0), direction);
                            if (node.IsNone || (body != null && !body.Fits(Clearance(node))))
                                continue;
                            var score = Vector3.DistanceSquared(position, Position(node)) + (1f - Vector3.Dot(Normal(node), up)) * normalWeight;
                            if (score < bestScore || (score == bestScore && node.Value < best.Value))
                            {
                                bestScore = score;
                                best = node;
                            }
                        }
                    }
                }
            }
        }
        return best;
    }

    /// <summary>The node on face <paramref name="direction"/> of the voxel with these world voxel coordinates, or none.</summary>
    public NavNode NodeAt(int x, int y, int z, int direction)
    {
        var size = ChunkVoxels;
        var cell = new CellId(FloorDiv(x, size), FloorDiv(y, size), FloorDiv(z, size));
        if (!_slots.TryGetValue(cell, out var slot))
            return NavNode.None;
        var index = _chunks[slot]!.NodeAt(x - cell.X * size, y - cell.Y * size, z - cell.Z * size, direction);
        return index < 0 ? NavNode.None : new NavNode(slot, index);
    }

    private static int FloorDiv(int value, int divisor) => value >= 0 ? value / divisor : -((-value + divisor - 1) / divisor);

    /// <summary>
    /// Replaces the chunk set: chunks of <paramref name="leaving"/> go, then <paramref name="arriving"/> take the lowest
    /// free slots in the order given (slots freed in this very call stay empty until the next). Returns false and changes
    /// nothing when both are empty.
    /// </summary>
    internal bool Change(IReadOnlyList<CellId> leaving, IReadOnlyList<NavChunk> arriving)
    {
        if (leaving.Count == 0 && arriving.Count == 0)
        {
            _detached.Clear();
            return false;
        }
        _detached.Clear();
        foreach (var cell in leaving)
        {
            var slot = _slots[cell];
            _slots.Remove(cell);
            _chunks[slot] = null;
            _twins[slot] = null;
            _detached.Add(slot);
        }
        var next = 0;
        foreach (var chunk in arriving)
        {
            while (_chunks[next] != null || _detached.Contains(next))
            {
                next++;
                if (next == NavNode.MaxSlots)
                    throw new InvalidOperationException($"navigation: more than {NavNode.MaxSlots} chunks at once");
            }
            Put(next, chunk);
        }
        Relink();
        return true;
    }

    /// <summary>Puts a chunk into the slot a state names.</summary>
    internal void Restore(int slot, NavChunk chunk)
    {
        if (_chunks[slot] != null || _slots.ContainsKey(chunk.Cell))
            throw new FormatException($"state: navigation slot {slot} or cell {chunk.Cell} is listed twice");
        Put(slot, chunk);
    }

    private void Put(int slot, NavChunk chunk)
    {
        if (chunk.Voxels.Size != ChunkVoxels)
            throw new InvalidOperationException("navigation: a chunk of another size");
        _chunks[slot] = chunk;
        _slots.Add(chunk.Cell, slot);
    }

    /// <summary>Resolves every portal crossing against the chunks now attached and renumbers the portal nodes.</summary>
    internal void Relink()
    {
        _high = 0;
        for (var slot = 0; slot < NavNode.MaxSlots; slot++)
        {
            if (_chunks[slot] != null)
                _high = slot + 1;
        }
        var portals = 0;
        var nodes = 0;
        for (var slot = 0; slot < _high; slot++)
        {
            if (_chunks[slot] is not { } chunk)
                continue;
            _portalBase[slot] = portals;
            portals += chunk.PortalNodes.Length;
            nodes += chunk.NodeCount;
            var twins = _twins[slot] = new NavNode[chunk.PortalLinkCount];
            for (var link = 0; link < twins.Length; link++)
            {
                var crossing = chunk.PortalLink(link);
                twins[link] = NavNode.None;
                if (!_slots.TryGetValue(new CellId(chunk.Cell.X + crossing.OffsetX, chunk.Cell.Y + crossing.OffsetY, chunk.Cell.Z + crossing.OffsetZ), out var other))
                    continue;
                var index = _chunks[other]!.NodeAt(crossing.Voxel, crossing.Direction);
                // Both chunks derive the crossing from the same voxels; a chunk built from other geometry may lack it.
                if (index >= 0 && _chunks[other]!.IsPortal(index))
                    twins[link] = new NavNode(other, index);
            }
        }
        PortalCount = portals;
        NodeCount = nodes;
        Version++;
    }
}
