using System.Numerics;

namespace ZEngine.Simulation;

/// <summary>
/// One creature's cost-to-goal field over the navigation graph: Rain World's backward incremental path search (S8) on
/// two levels. The search runs from the goal against the links, a bounded amount of work per tick, ordered toward where
/// the creature stood when the goal was set (A* with a fixed anchor). In the chunks that matter to the creature (the
/// goal's, its own and the next one on its way: the fine chunks) it visits every node, and each node learns its next node
/// toward the goal; every other chunk it crosses from portal node to portal node over the chunk's portal cost table
/// (<see cref="NavProfile.Rows"/>). Both levels give the cost of the same links, so the field is exact wherever it is fine.
/// A new goal, or a creature that is about to leave its fine chunks, starts a new generation over the same arrays without
/// clearing them: entries of the previous generation stay usable until the new wave overwrites them, so the creature
/// keeps walking while the search catches up.
/// <para>
/// The arrays are derived data. The state export holds only (goal, anchor, ahead, pops) of the current and the previous
/// generation; since the pop order is a pure function of those, the chunks and the cost table, <see cref="Restore"/>
/// replays the pops and arrives at the same field. A change of the chunk set forgets the field (<see cref="Reset"/>).
/// </para>
/// </summary>
public sealed class PathField
{
    /// <summary>Most chunks a generation searches node by node.</summary>
    public const int MaxFine = 3;

    private sealed class Fine(int count)
    {
        public readonly long[] Cost = new long[count];
        public readonly int[] Stamp = new int[count];
        public readonly uint[] Next = new uint[count];
        public readonly uint[] Exit = new uint[count];
    }

    private readonly Fine?[] _fine = new Fine?[NavNode.MaxSlots];
    private readonly NavHeap _heap = new();
    private NavGraph _graph;
    private NavProfile _profile;
    private long[] _portalCost;
    private int[] _portalStamp;
    private uint[] _portalNext;
    private int[] _fineSlots = [];
    private int[] _previousFineSlots = [];
    private int _generation;
    private Vector3 _anchorPosition;

    public PathField(NavGraph graph, NavProfile profile)
    {
        _graph = graph;
        _profile = profile;
        _portalCost = new long[graph.PortalCount];
        _portalStamp = new int[graph.PortalCount];
        _portalNext = new uint[graph.PortalCount];
    }

    /// <summary>Goal node of the current generation, none before the first.</summary>
    public NavNode Goal { get; private set; } = NavNode.None;

    /// <summary>Node the creature stood on when the current generation began (the search heads there first).</summary>
    public NavNode Anchor { get; private set; } = NavNode.None;

    /// <summary>Slot of the chunk the creature was about to enter when the current generation began, -1 when it had no way yet.</summary>
    public int Ahead { get; private set; } = -1;

    /// <summary>Heap pops done in the current generation.</summary>
    public long Pops { get; private set; }

    public NavNode PreviousGoal { get; private set; } = NavNode.None;

    public NavNode PreviousAnchor { get; private set; } = NavNode.None;

    public int PreviousAhead { get; private set; } = -1;

    public long PreviousPops { get; private set; }

    /// <summary>Slots of the chunks the current generation searches node by node.</summary>
    public ReadOnlySpan<int> FineSlots => _fineSlots;

    /// <summary>True when the current generation has nothing left to expand.</summary>
    public bool Exhausted => _heap.Count == 0;

    /// <summary>The current generation searches the chunk in <paramref name="slot"/> node by node.</summary>
    public bool IsFine(int slot) => Array.IndexOf(_fineSlots, slot) >= 0;

    /// <summary>The current generation has reached <paramref name="node"/>.</summary>
    public bool Current(NavNode node) => _generation > 0 && Lookup(node, _generation, out _, out _, out _);

    /// <summary>The current or the previous generation has reached <paramref name="node"/>: <see cref="Next"/> and <see cref="Cost"/> are usable.</summary>
    public bool Covers(NavNode node) => Lookup(node, Math.Max(1, _generation - 1), out _, out _, out _);

    /// <summary>Like <see cref="Covers"/>, and <see cref="Next"/> is a neighbor: the node was reached node by node, not over a portal table.</summary>
    public bool Walkable(NavNode node) => Lookup(node, Math.Max(1, _generation - 1), out _, out _, out var fine) && fine;

    /// <summary>Next node toward the goal (of the generation that last reached <paramref name="node"/>); none at a goal or where nothing reached.</summary>
    public NavNode Next(NavNode node) => Lookup(node, Math.Max(1, _generation - 1), out _, out var next, out _) ? next : NavNode.None;

    /// <summary>Cost to the goal from <paramref name="node"/>. Only meaningful when <see cref="Covers"/>.</summary>
    public long Cost(NavNode node) => Lookup(node, Math.Max(1, _generation - 1), out var cost, out _, out _) ? cost : long.MaxValue;

    /// <summary>
    /// Where the way from <paramref name="node"/> leaves the node's chunk: the first node in another chunk, none when the
    /// way ends inside or the current generation has not reached the node node by node.
    /// </summary>
    public NavNode Exit(NavNode node)
    {
        if (node.IsNone || _generation == 0 || !IsFine(node.Slot) || _fine[node.Slot] is not { } fine || node.Index >= fine.Stamp.Length || fine.Stamp[node.Index] != _generation)
            return NavNode.None;
        return new NavNode(fine.Exit[node.Index]);
    }

    /// <summary>Forgets everything: the chunk set or the cost table changed.</summary>
    public void Reset(NavGraph graph, NavProfile profile)
    {
        _graph = graph;
        _profile = profile;
        Array.Clear(_fine);
        _heap.Clear();
        _portalCost = new long[graph.PortalCount];
        _portalStamp = new int[graph.PortalCount];
        _portalNext = new uint[graph.PortalCount];
        _fineSlots = [];
        _previousFineSlots = [];
        _generation = 0;
        Goal = NavNode.None;
        Anchor = NavNode.None;
        Ahead = -1;
        Pops = 0;
        PreviousGoal = NavNode.None;
        PreviousAnchor = NavNode.None;
        PreviousAhead = -1;
        PreviousPops = 0;
    }

    /// <summary>
    /// Starts a new generation toward <paramref name="goal"/> for a creature on <paramref name="anchor"/>; the old one
    /// stops expanding but stays readable. Fine are the chunks of the goal, of the anchor and in slot
    /// <paramref name="ahead"/> (-1: none).
    /// </summary>
    public void Begin(NavNode goal, NavNode anchor, int ahead)
    {
        var fineSlots = new List<int>(MaxFine) { goal.Slot };
        if (!fineSlots.Contains(anchor.Slot))
            fineSlots.Add(anchor.Slot);
        if (ahead >= 0 && !fineSlots.Contains(ahead))
            fineSlots.Add(ahead);
        // Arrays of chunks that neither this generation nor the one before it searches are given back.
        foreach (var slot in _previousFineSlots)
        {
            if (Array.IndexOf(_fineSlots, slot) < 0 && !fineSlots.Contains(slot))
                _fine[slot] = null;
        }
        _previousFineSlots = _fineSlots;
        _fineSlots = [.. fineSlots];
        foreach (var slot in _fineSlots)
            _fine[slot] ??= new Fine(_graph.Chunk(slot)!.NodeCount);
        PreviousGoal = Goal;
        PreviousAnchor = Anchor;
        PreviousAhead = Ahead;
        PreviousPops = Pops;
        _generation++;
        _heap.Clear();
        Goal = goal;
        Anchor = anchor;
        Ahead = ahead;
        Pops = 0;
        _anchorPosition = _graph.Position(anchor);
        var start = _fine[goal.Slot]!;
        start.Cost[goal.Index] = 0;
        start.Stamp[goal.Index] = _generation;
        start.Next[goal.Index] = NavNode.None.Value;
        start.Exit[goal.Index] = NavNode.None.Value;
        _heap.Push(Heuristic(goal), goal.Value);
    }

    /// <summary>
    /// Searches for up to <paramref name="budget"/> units of work: a pop in a fine chunk is one, a pop of a portal node
    /// elsewhere one more for every eight portals of its chunk. Returns the work done (less when the search ran dry).
    /// </summary>
    public long Expand(long budget) => Run(budget, long.MaxValue);

    private long Run(long maxWork, long maxPops)
    {
        var graph = _graph;
        var costs = _profile.Costs;
        var generation = _generation;
        long work = 0;
        long pops = 0;
        while (work < maxWork && pops < maxPops && _heap.Count > 0)
        {
            _heap.Pop(out var key, out var value);
            pops++;
            var node = new NavNode(value);
            var slot = node.Slot;
            var index = node.Index;
            var chunk = graph.Chunk(slot)!;
            var surface = chunk.Class(index);
            var clearance = chunk.Clearance(index);
            long cost;
            // A node improved after it was queued leaves stale entries behind; they are skipped but still count, so the
            // per-tick bound holds.
            if (IsFine(slot))
            {
                work++;
                var fine = _fine[slot]!;
                cost = fine.Cost[index];
                if (fine.Stamp[index] != generation || key != cost + Heuristic(node) || !costs.Legal(surface, clearance))
                    continue;
                var exit = fine.Exit[index];
                var (first, end) = chunk.Edges(index);
                for (var edge = first; edge < end; edge++)
                {
                    var source = chunk.EdgeTarget(edge);
                    var step = costs.StepCost(chunk.Class(source), surface, clearance, chunk.EdgeKind(edge), chunk.EdgeLength(edge));
                    if (step < 0)
                        continue;
                    var through = cost + step;
                    if (fine.Stamp[source] == generation && through >= fine.Cost[source])
                        continue;
                    fine.Cost[source] = through;
                    fine.Stamp[source] = generation;
                    fine.Next[source] = value;
                    fine.Exit[source] = exit;
                    var from = new NavNode(slot, source);
                    _heap.Push(through + Heuristic(from), from.Value);
                }
                if (!chunk.IsPortal(index))
                    continue;
            }
            else
            {
                var portals = chunk.PortalNodes;
                var count = portals.Length;
                work += 1 + count / 8;
                var portal = chunk.PortalIndex(index);
                var offset = graph.PortalBase(slot);
                cost = _portalCost[offset + portal];
                if (_portalStamp[offset + portal] != generation || key != cost + Heuristic(node) || !costs.Legal(surface, clearance))
                    continue;
                var rows = _profile.Rows(slot);
                for (var source = 0; source < count; source++)
                {
                    var step = rows[portal * count + source];
                    if (step < 0 || source == portal)
                        continue;
                    var through = cost + step;
                    if (_portalStamp[offset + source] == generation && through >= _portalCost[offset + source])
                        continue;
                    _portalCost[offset + source] = through;
                    _portalStamp[offset + source] = generation;
                    _portalNext[offset + source] = value;
                    var from = new NavNode(slot, portals[source]);
                    _heap.Push(through + Heuristic(from), from.Value);
                }
            }
            // Over the chunk boundary: the portal's crossings.
            var (firstLink, endLink) = chunk.PortalLinks(chunk.PortalIndex(index));
            for (var link = firstLink; link < endLink; link++)
            {
                var twin = graph.Twin(slot, link);
                if (twin.IsNone)
                    continue;
                var crossing = chunk.PortalLink(link);
                var step = costs.StepCost(graph.Class(twin), surface, clearance, crossing.Kind, crossing.Length);
                if (step >= 0)
                    Relax(twin, cost + step, value);
            }
        }
        Pops += pops;
        return work;
    }

    // A node of another chunk reached over a crossing from node `next`.
    private void Relax(NavNode node, long through, uint next)
    {
        var generation = _generation;
        if (IsFine(node.Slot))
        {
            var fine = _fine[node.Slot]!;
            if (fine.Stamp[node.Index] == generation && through >= fine.Cost[node.Index])
                return;
            fine.Cost[node.Index] = through;
            fine.Stamp[node.Index] = generation;
            fine.Next[node.Index] = next;
            fine.Exit[node.Index] = next;
        }
        else
        {
            var at = _graph.PortalBase(node.Slot) + _graph.Chunk(node.Slot)!.PortalIndex(node.Index);
            if (_portalStamp[at] == generation && through >= _portalCost[at])
                return;
            _portalCost[at] = through;
            _portalStamp[at] = generation;
            _portalNext[at] = next;
        }
        _heap.Push(through + Heuristic(node), node.Value);
    }

    // The newest entry of the node that is at least generation `least` old: node by node if there is one, else over portals.
    private bool Lookup(NavNode node, int least, out long cost, out NavNode next, out bool isFine)
    {
        cost = 0;
        next = NavNode.None;
        isFine = false;
        if (node.IsNone || _graph.Chunk(node.Slot) is not { } chunk || node.Index >= chunk.NodeCount)
            return false;
        var stamp = 0;
        if (_fine[node.Slot] is { } fine && fine.Stamp[node.Index] >= least)
        {
            stamp = fine.Stamp[node.Index];
            cost = fine.Cost[node.Index];
            next = new NavNode(fine.Next[node.Index]);
            isFine = true;
        }
        if (!chunk.IsPortal(node.Index))
            return stamp > 0;
        var at = _graph.PortalBase(node.Slot) + chunk.PortalIndex(node.Index);
        if (_portalStamp[at] < least || _portalStamp[at] <= stamp)
            return stamp > 0;
        cost = _portalCost[at];
        next = new NavNode(_portalNext[at]);
        isFine = false;
        return true;
    }

    /// <summary>
    /// Rebuilds the field a live one had with these generation records (state import). Throws
    /// <see cref="FormatException"/> when the records cannot have come from a real run.
    /// </summary>
    public static PathField Restore(NavGraph graph, NavProfile profile, NavNode previousGoal, NavNode previousAnchor, int previousAhead, long previousPops, NavNode goal, NavNode anchor, int ahead, long pops)
    {
        var field = new PathField(graph, profile);
        if ((goal.IsNone && (!anchor.IsNone || ahead != -1 || pops != 0)) || (previousGoal.IsNone && (!previousAnchor.IsNone || previousAhead != -1 || previousPops != 0)))
            throw new FormatException("state: a path field generation without a goal must have no anchor, no chunk ahead and no pops");
        if (!previousGoal.IsNone)
            field.Replay(previousGoal, previousAnchor, previousAhead, previousPops);
        if (!goal.IsNone)
            field.Replay(goal, anchor, ahead, pops);
        else if (!previousGoal.IsNone)
            throw new FormatException("state: a path field cannot have a previous generation without a current one");
        return field;
    }

    private void Replay(NavNode goal, NavNode anchor, int ahead, long pops)
    {
        if (!_graph.Contains(goal) || !_graph.Contains(anchor) || pops < 0 || ahead < -1 || ahead >= NavNode.MaxSlots || (ahead >= 0 && _graph.Chunk(ahead) == null))
            throw new FormatException("state: path field goal, anchor, chunk ahead or pops out of range");
        Begin(goal, anchor, ahead);
        while (Pops < pops)
        {
            if (_heap.Count == 0)
                throw new FormatException("state: path field pops exceed what the search can do");
            Run(long.MaxValue, pops - Pops);
        }
    }

    private long Heuristic(NavNode node) => _profile.Costs.Floor((long)(Vector3.Distance(_graph.Position(node), _anchorPosition) * 1000f));
}
