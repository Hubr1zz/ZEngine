namespace ZEngine.Simulation;

/// <summary>Binary heap of (key, node) ordered by key, then node: a total order, so the pop sequence does not depend on how ties are stored.</summary>
internal sealed class NavHeap
{
    private long[] _keys = new long[256];
    private uint[] _nodes = new uint[256];

    public int Count { get; private set; }

    public void Clear() => Count = 0;

    public void Push(long key, uint node)
    {
        if (Count == _keys.Length)
        {
            Array.Resize(ref _keys, Count * 2);
            Array.Resize(ref _nodes, Count * 2);
        }
        var index = Count++;
        while (index > 0)
        {
            var parent = (index - 1) >> 1;
            if (!Before(key, node, _keys[parent], _nodes[parent]))
                break;
            _keys[index] = _keys[parent];
            _nodes[index] = _nodes[parent];
            index = parent;
        }
        _keys[index] = key;
        _nodes[index] = node;
    }

    public void Pop(out long topKey, out uint topNode)
    {
        topKey = _keys[0];
        topNode = _nodes[0];
        Count--;
        if (Count == 0)
            return;
        var key = _keys[Count];
        var node = _nodes[Count];
        var index = 0;
        while (true)
        {
            var child = index * 2 + 1;
            if (child >= Count)
                break;
            if (child + 1 < Count && Before(_keys[child + 1], _nodes[child + 1], _keys[child], _nodes[child]))
                child++;
            if (!Before(_keys[child], _nodes[child], key, node))
                break;
            _keys[index] = _keys[child];
            _nodes[index] = _nodes[child];
            index = child;
        }
        _keys[index] = key;
        _nodes[index] = node;
    }

    private static bool Before(long keyA, uint nodeA, long keyB, uint nodeB) => keyA < keyB || (keyA == keyB && nodeA < nodeB);
}

/// <summary>
/// What navigation derives for one body plan (S8): its <see cref="NavCostTable"/>, and per attached chunk the costs
/// between the chunk's portal nodes (the upper level of the two-level search: a search crosses a chunk it has no
/// business in from portal to portal, without touching the nodes inside), and which nodes are connected at all.
/// All of it is a pure function of the chunks and the plan, computed when first asked for, by whichever thread asks.
/// </summary>
public sealed class NavProfile
{
    private readonly Lazy<long[]>?[] _rows = new Lazy<long[]>?[NavNode.MaxSlots];
    private readonly NavChunk?[] _chunks = new NavChunk?[NavNode.MaxSlots];
    private NavReachability? _reachability;
    private int _reachabilityVersion = -1;

    internal NavProfile(NavCostTable costs)
    {
        Costs = costs;
    }

    public NavCostTable Costs { get; }

    /// <summary>A profile of its own over the chunks <paramref name="graph"/> holds now (tools and tests; a world keeps its profiles in its <see cref="NavSystem"/>).</summary>
    public static NavProfile Create(NavGraph graph, NavCostTable costs)
    {
        var profile = new NavProfile(costs);
        for (var slot = 0; slot < graph.SlotEnd; slot++)
            profile.Set(slot, graph.Chunk(slot), false);
        return profile;
    }

    /// <summary>Portal cost tables computed so far (not state; for the debug view).</summary>
    public int BakedCount => _rows.Count(rows => rows is { IsValueCreated: true });

    /// <summary>
    /// Costs between the portal nodes of the chunk in <paramref name="slot"/>, inside that chunk: entry
    /// <c>to * count + from</c> is the cheapest way from portal <c>from</c> to portal <c>to</c>, -1 when there is none.
    /// </summary>
    public long[] Rows(int slot) => _rows[slot]!.Value;

    /// <summary>Connected sets of the nodes this plan may stand on, for the chunks <paramref name="graph"/> holds now. Call from the simulation thread.</summary>
    public NavReachability Reachability(NavGraph graph)
    {
        if (_reachability == null || _reachabilityVersion != graph.Version)
        {
            _reachability = NavReachability.Compute(graph, Costs);
            _reachabilityVersion = graph.Version;
        }
        return _reachability;
    }

    /// <summary>Tells which chunk slot <paramref name="slot"/> holds now (null: none); with <paramref name="warm"/> a new chunk's table is computed in the background right away.</summary>
    internal void Set(int slot, NavChunk? chunk, bool warm)
    {
        if (ReferenceEquals(_chunks[slot], chunk))
            return;
        _chunks[slot] = chunk;
        _rows[slot] = null;
        if (chunk == null)
            return;
        var costs = Costs;
        _rows[slot] = new Lazy<long[]>(() => Bake(chunk, costs), LazyThreadSafetyMode.ExecutionAndPublication);
        if (warm)
            Warm(slot);
    }

    /// <summary>Computes the tables of all attached chunks in the background: the first creature with this plan that searches has come.</summary>
    internal void Warm()
    {
        for (var slot = 0; slot < _rows.Length; slot++)
            Warm(slot);
    }

    private void Warm(int slot)
    {
        if (_rows[slot] is not { IsValueCreated: false } rows || _chunks[slot]!.PortalNodes.Length == 0)
            return;
        // Warmed in the background and used whenever it is ready, so not a job for WorkerPool.Run, which blocks its caller. It runs
        // on the system thread pool, outside the CPU budget; whether that stays is open (docs/性能与资源设计.md, section 8).
#pragma warning disable RS0030
        Task.Run(() => rows.Value);
#pragma warning restore RS0030
    }

    /// <summary>The portal cost table of one chunk: a search inside the chunk backward from every portal node.</summary>
    public static long[] Bake(NavChunk chunk, NavCostTable costs)
    {
        var portals = chunk.PortalNodes;
        var count = portals.Length;
        var rows = new long[count * count];
        Array.Fill(rows, -1L);
        var cost = new long[chunk.NodeCount];
        var stamp = new int[chunk.NodeCount];
        var heap = new NavHeap();
        for (var to = 0; to < count; to++)
        {
            var generation = to + 1;
            cost[portals[to]] = 0;
            stamp[portals[to]] = generation;
            heap.Push(0, (uint)portals[to]);
            while (heap.Count > 0)
            {
                heap.Pop(out var key, out var value);
                var node = (int)value;
                if (key != cost[node])
                    continue;
                var surface = chunk.Class(node);
                var clearance = chunk.Clearance(node);
                if (!costs.Legal(surface, clearance))
                    continue;
                var (first, end) = chunk.Edges(node);
                for (var edge = first; edge < end; edge++)
                {
                    var source = chunk.EdgeTarget(edge);
                    var step = costs.StepCost(chunk.Class(source), surface, clearance, chunk.EdgeKind(edge), chunk.EdgeLength(edge));
                    if (step < 0)
                        continue;
                    var through = key + step;
                    if (stamp[source] == generation && through >= cost[source])
                        continue;
                    cost[source] = through;
                    stamp[source] = generation;
                    heap.Push(through, (uint)source);
                }
            }
            for (var from = 0; from < count; from++)
            {
                if (stamp[portals[from]] == generation)
                    rows[to * count + from] = cost[portals[from]];
            }
        }
        return rows;
    }
}
