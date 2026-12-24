using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// What a creature believes about a target it may not see (Rain World's tracker ghost on the navigation graph, S8).
/// While the target is in sight, its node is simply known. Once it is lost, hypotheses ("ghosts") start at the node it
/// was last seen on and the nodes one link away (it slipped out of view, so it is next to where it was), and spread
/// along the links the target's own body plan could take, up to a fixed number; each
/// tick exactly one ghost is drawn and tested for line of sight, and a ghost the creature can see is removed, with its
/// node kept clear for a while, since the target is evidently not there. One ray per tick whatever the number of
/// ghosts. The oldest surviving ghost is the best guess. All of it is gameplay state; random choices come from the
/// world's generator, so the tracker must be updated in creature order on the simulation thread. Nodes of a chunk that
/// was unloaded are forgotten in the tick it leaves.
/// </summary>
[State]
public sealed partial class GhostTracker
{
    public const int MaxCleared = 16;

    [StateField("ghost", MaxCount = Behavior.MaxGhosts)] private List<NavNode> _ghosts = [];
    [StateField("cleared", MaxCount = MaxCleared)] private List<ClearedNode> _cleared = [];

    /// <summary>The target was in sight in the last update.</summary>
    [StateField("visible")]
    public bool Visible { get; private set; }

    /// <summary>Node the target was last seen on, none before it was ever seen.</summary>
    [StateField("last_seen")]
    public NavNode LastSeen { get; private set; } = NavNode.None;

    /// <summary>Ticks since the target was last in sight (0 while visible).</summary>
    [StateField("lost_ticks")]
    public int LostTicks { get; private set; }

    /// <summary>Hypothesis nodes, oldest first.</summary>
    public IReadOnlyList<NavNode> Ghosts => _ghosts;

    /// <summary>Nodes seen empty, with the tick until which no ghost may enter them.</summary>
    public IReadOnlyList<ClearedNode> Cleared => _cleared;

    /// <summary>Saturation point of <see cref="LostTicks"/>.</summary>
    public const int MaxLostTicks = 1_000_000_000;

    /// <summary>Where to go: the target's node while it is seen, else the oldest ghost, else none (no idea).</summary>
    public NavNode BestGuess
    {
        get
        {
            if (Visible)
                return LastSeen;
            return _ghosts.Count > 0 ? _ghosts[0] : NavNode.None;
        }
    }

    // Drops cleared entries that expired and every node whose chunk was unloaded. Compacts in place: RemoveAll with a
    // lambda that captures tick and graph allocated a closure and a delegate every tick.
    private void DropStale(NavGraph graph, long tick)
    {
        var kept = 0;
        for (var i = 0; i < _cleared.Count; i++)
        {
            if (_cleared[i].Until <= tick || !graph.Contains(_cleared[i].Node))
                continue;
            _cleared[kept++] = _cleared[i];
        }
        _cleared.RemoveRange(kept, _cleared.Count - kept);
        kept = 0;
        for (var i = 0; i < _ghosts.Count; i++)
        {
            if (!graph.Contains(_ghosts[i]))
                continue;
            _ghosts[kept++] = _ghosts[i];
        }
        _ghosts.RemoveRange(kept, _ghosts.Count - kept);
    }

    /// <summary>
    /// One tick of belief. <paramref name="eye"/> is the observer's eye; <paramref name="target"/> the target's position,
    /// standing on <paramref name="targetNode"/>; <paramref name="behavior"/> the observer's behavior (sight and ghost
    /// parameters); <paramref name="targetCosts"/> what the target can walk on.
    /// </summary>
    public void Update(NavGraph graph, Behavior behavior, NavCostTable targetCosts, ISurfaceQuery surface, Vector3 eye, Vector3 target, NavNode targetNode, World world)
    {
        var tick = world.Tick;
        DropStale(graph, tick);
        if (!graph.Contains(LastSeen))
            LastSeen = NavNode.None;
        Visible = !targetNode.IsNone && Sees(surface, eye, target, behavior.SightRange);
        if (Visible)
        {
            LastSeen = targetNode;
            LostTicks = 0;
            _ghosts.Clear();
            return;
        }
        if (LastSeen.IsNone || behavior.GhostCount == 0)
            return;
        if (LostTicks == 0)
        {
            _ghosts.Add(LastSeen);
            var count = graph.EdgeCount(LastSeen);
            for (var k = 0; k < count && _ghosts.Count < behavior.GhostCount; k++)
            {
                var edge = graph.Edge(LastSeen, k);
                if (targetCosts.EdgeCost(graph, LastSeen, edge) >= 0 && !_ghosts.Contains(edge.Target) && !IsCleared(edge.Target))
                    _ghosts.Add(edge.Target);
            }
        }
        LostTicks = Math.Min(LostTicks + 1, MaxLostTicks);

        // Spread: every ghost tries one random link the target could take. While there is room the ghost splits (the
        // cloud of possible places grows); at capacity it moves instead.
        if (LostTicks % behavior.GhostSpreadTicks == 0)
        {
            var existing = _ghosts.Count;
            for (var i = 0; i < existing; i++)
            {
                var from = _ghosts[i];
                var count = graph.EdgeCount(from);
                if (count == 0)
                    continue;
                var edge = graph.Edge(from, (int)(world.NextUInt64() % (ulong)count));
                var to = edge.Target;
                if (targetCosts.EdgeCost(graph, from, edge) < 0 || _ghosts.Contains(to) || IsCleared(to))
                    continue;
                if (_ghosts.Count < behavior.GhostCount)
                    _ghosts.Add(to);
                else
                    _ghosts[i] = to;
            }
        }

        // Amortized sight test: one ghost per tick.
        if (_ghosts.Count == 0)
            return;
        var pick = (int)(world.NextUInt64() % (ulong)_ghosts.Count);
        var node = _ghosts[pick];
        if (!Sees(surface, eye, graph.Position(node) + graph.Normal(node) * behavior.EyeHeight, behavior.SightRange))
            return;
        _ghosts.RemoveAt(pick);
        if (behavior.GhostClearTicks == 0)
            return;
        if (_cleared.Count == MaxCleared)
            _cleared.RemoveAt(0);
        _cleared.Add(new ClearedNode { Node = node, Until = tick + behavior.GhostClearTicks });
    }

    /// <summary>Within range and nothing in between.</summary>
    public static bool Sees(ISurfaceQuery surface, Vector3 eye, Vector3 point, float range)
    {
        var delta = point - eye;
        return delta.LengthSquared() <= range * range && !surface.Raycast(eye, delta, out _);
    }

    private bool IsCleared(NavNode node)
    {
        foreach (var entry in _cleared)
        {
            if (entry.Node == node)
                return true;
        }
        return false;
    }

    // Only the last seen node may be none: a ghost or a cleared entry is always a place.
    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (LostTicks is < 0 or > MaxLostTicks)
            throw new FormatException($"state: {reader.Prefix}{prefix}lost_ticks must be 0..{MaxLostTicks}");
        for (var i = 0; i < _ghosts.Count; i++)
        {
            if (_ghosts[i].IsNone)
                throw new FormatException($"state: {reader.Prefix}{prefix}ghost.{i} is not a navigation node (slot.node)");
        }
        for (var i = 0; i < _cleared.Count; i++)
        {
            if (_cleared[i].Node.IsNone)
                throw new FormatException($"state: {reader.Prefix}{prefix}cleared.{i}.node is not a navigation node (slot.node)");
        }
    }
}

/// <summary>A node a <see cref="GhostTracker"/> saw empty, and the tick until which no ghost may enter it.</summary>
[State]
public partial struct ClearedNode
{
    [StateField("node")] public NavNode Node;
    [StateField("until")] public long Until;
}
