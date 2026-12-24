namespace ZEngine.Simulation;

/// <summary>
/// Which nodes a creature can get to and back from (S8), over the chunks a <see cref="NavGraph"/> holds: the nodes its
/// cost table lets it stand on, grouped into sets joined by links it may take. Every link has its mirror image and a
/// step is refused only for where it leads, so inside a set every node reaches every other and comes back. (One-way
/// links, the drops of phase 2, will need the two floods of the first version again.) Derived data, a pure function of
/// the chunks and the costs.
/// </summary>
public sealed class NavReachability
{
    private readonly NavGraph _graph;
    private readonly NavCostTable _costs;
    private readonly int[]?[] _labels;
    private readonly List<int> _sizes = [0];

    private NavReachability(NavGraph graph, NavCostTable costs, int[]?[] labels)
    {
        _graph = graph;
        _costs = costs;
        _labels = labels;
    }

    /// <summary>Number of connected sets.</summary>
    public int SetCount => _sizes.Count - 1;

    /// <summary>The set of <paramref name="node"/>, counted from 1 in node order; 0 for a node the creature may not stand on.</summary>
    public int SetOf(NavNode node) => node.IsNone || _labels[node.Slot] is not { } labels || node.Index >= labels.Length ? 0 : labels[node.Index];

    /// <summary>Nodes in set <paramref name="set"/>.</summary>
    public int SetSize(int set) => _sizes[set];

    /// <summary>True when a creature on <paramref name="from"/> can get to <paramref name="to"/>.</summary>
    public bool CanReach(NavNode from, NavNode to)
    {
        if (from == to)
            return _graph.Contains(from);
        var target = SetOf(to);
        if (target == 0 || !_graph.Contains(from))
            return false;
        if (SetOf(from) != 0)
            return SetOf(from) == target;
        // It stands where it may not; one legal step takes it into a set.
        var count = _graph.EdgeCount(from);
        for (var k = 0; k < count; k++)
        {
            var edge = _graph.Edge(from, k);
            if (_costs.EdgeCost(_graph, from, edge) >= 0 && SetOf(edge.Target) == target)
                return true;
        }
        return false;
    }

    /// <summary>True when a creature that lives at <paramref name="home"/> can get to <paramref name="node"/> and back.</summary>
    public bool RoundTrip(NavNode home, NavNode node) => CanReach(home, node) && CanReach(node, home);

    public static NavReachability Compute(NavGraph graph, NavCostTable costs)
    {
        var labels = new int[]?[graph.SlotEnd];
        for (var slot = 0; slot < labels.Length; slot++)
        {
            if (graph.Chunk(slot) is { } chunk)
                labels[slot] = new int[chunk.NodeCount];
        }
        var result = new NavReachability(graph, costs, labels);
        var queue = new Queue<NavNode>();
        for (var slot = 0; slot < labels.Length; slot++)
        {
            if (graph.Chunk(slot) is not { } chunk)
                continue;
            for (var index = 0; index < chunk.NodeCount; index++)
            {
                if (labels[slot]![index] != 0 || !costs.Legal(chunk, index))
                    continue;
                var set = result._sizes.Count;
                var size = 1;
                labels[slot]![index] = set;
                queue.Enqueue(new NavNode(slot, index));
                while (queue.TryDequeue(out var node))
                {
                    var count = graph.EdgeCount(node);
                    for (var k = 0; k < count; k++)
                    {
                        var edge = graph.Edge(node, k);
                        if (costs.EdgeCost(graph, node, edge) < 0 || labels[edge.Target.Slot]![edge.Target.Index] != 0)
                            continue;
                        labels[edge.Target.Slot]![edge.Target.Index] = set;
                        size++;
                        queue.Enqueue(edge.Target);
                    }
                }
                result._sizes.Add(size);
            }
        }
        return result;
    }
}
