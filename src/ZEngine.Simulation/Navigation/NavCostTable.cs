namespace ZEngine.Simulation;

/// <summary>Whether a creature may use a kind of surface or link: freely, only when there is no other way, or never.</summary>
public enum NavUse
{
    Allowed,
    Unwanted,
    Forbidden,
}

/// <summary>
/// A body plan's navigation costs compiled to integers for one voxel size (S8). The cost of a link is Rain World's
/// lexicographic pair in one number: every unwanted step adds <see cref="UnwantedPenalty"/>, far above any sum of
/// resistances, and resistance is millimeters of travel scaled by the surface multipliers plus the link's fixed
/// extra. Forbidden surfaces and links, nodes the body is too wide for and drops that are too high have no cost at
/// all (illegal). Integer arithmetic keeps path costs exact and independent of summation order.
/// </summary>
public sealed class NavCostTable
{
    /// <summary>Added per unwanted link; resistance sums stay far below it (4295 km of travel).</summary>
    public const long UnwantedPenalty = 1L << 32;

    private const int Shift = 10;

    private readonly int[] _surface = new int[3];
    private readonly NavUse[] _surfaceUse = new NavUse[3];
    private readonly long[] _link = new long[4];
    private readonly NavUse[] _linkUse = new NavUse[4];
    private readonly int _clearance;
    private readonly int _maxDrop;

    public NavCostTable(CreaturePlan plan, float cell)
    {
        var floor = int.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            _surface[i] = Math.Max(1, (int)MathF.Round(plan.NavSurfaceCost[i] * (1 << Shift)));
            _surfaceUse[i] = plan.NavSurfaceUse[i];
            if (_surfaceUse[i] != NavUse.Forbidden)
                floor = Math.Min(floor, _surface[i]);
        }
        for (var i = 1; i < 4; i++)
        {
            _link[i] = (long)MathF.Round(plan.NavLinkCost[i - 1] * 1000f);
            _linkUse[i] = plan.NavLinkUse[i - 1];
        }
        _clearance = ClearanceOf(plan.NavRadius, cell);
        _maxDrop = (int)MathF.Min(plan.NavMaxDrop * 1000f, 1e9f);
        MinSurface = floor == int.MaxValue ? 0 : floor;
    }

    /// <summary>Clearance steps a body of <paramref name="radius"/> meters needs on a grid with voxels of <paramref name="cell"/> meters.</summary>
    public static int ClearanceOf(float radius, float cell) => Math.Clamp((int)MathF.Ceiling(radius / cell * NavChunkBuilder.ClearancePerVoxel - 1e-3f), 0, NavChunkBuilder.MaxClearance + 1);

    /// <summary>Smallest legal surface multiplier (fixed point): the path search's heuristic never overestimates with it.</summary>
    internal int MinSurface { get; }

    /// <summary>Lower bound, in cost units, of traveling <paramref name="millimeters"/> in a straight line.</summary>
    internal long Floor(long millimeters) => millimeters * MinSurface >> Shift;

    /// <summary>True when the creature may stand on a node of this class and clearance (<see cref="NavChunk.Clearance"/>).</summary>
    public bool Legal(SurfaceClass surface, int clearance) => _surfaceUse[(int)surface] != NavUse.Forbidden && clearance >= _clearance;

    /// <summary>True when the body is not too wide for a node of this clearance, whatever it thinks of the surface.</summary>
    public bool Fits(int clearance) => clearance >= _clearance;

    public bool Legal(NavChunk chunk, int node) => Legal(chunk.Class(node), chunk.Clearance(node));

    public bool Legal(NavGraph graph, NavNode node) => Legal(graph.Class(node), graph.Clearance(node));

    /// <summary>
    /// Cost of one step over a link of <paramref name="kind"/> and <paramref name="length"/> (mm) from a node of class
    /// <paramref name="from"/> onto a node of class <paramref name="to"/> with <paramref name="toClearance"/>, or -1 when
    /// the creature cannot take it. Whether a step is possible depends on the link and on where it leads, never on where
    /// it starts; every link has its mirror image, so the search may ask for a step it walks backward.
    /// </summary>
    public long StepCost(SurfaceClass from, SurfaceClass to, int toClearance, LinkKind kind, int length)
    {
        if (_surfaceUse[(int)to] == NavUse.Forbidden || _linkUse[(int)kind] == NavUse.Forbidden || toClearance < _clearance)
            return -1;
        if (kind == LinkKind.Drop && length > _maxDrop)
            return -1;
        var cost = Math.Max(1L, ((long)length * (_surface[(int)from] + _surface[(int)to]) >> (Shift + 1)) + _link[(int)kind]);
        if (_surfaceUse[(int)to] == NavUse.Unwanted || _linkUse[(int)kind] == NavUse.Unwanted)
            cost += UnwantedPenalty;
        return cost;
    }

    /// <summary>Cost of taking link <paramref name="edge"/> of <paramref name="from"/> inside <paramref name="chunk"/>, or -1.</summary>
    public long EdgeCost(NavChunk chunk, int from, int edge)
    {
        var to = chunk.EdgeTarget(edge);
        return StepCost(chunk.Class(from), chunk.Class(to), chunk.Clearance(to), chunk.EdgeKind(edge), chunk.EdgeLength(edge));
    }

    /// <summary>Cost of taking <paramref name="edge"/> out of <paramref name="from"/>, or -1 (also when it leads into a chunk that is not loaded).</summary>
    public long EdgeCost(NavGraph graph, NavNode from, NavEdge edge)
    {
        if (edge.Target.IsNone)
            return -1;
        return StepCost(graph.Class(from), graph.Class(edge.Target), graph.Clearance(edge.Target), edge.Kind, edge.Length);
    }
}
