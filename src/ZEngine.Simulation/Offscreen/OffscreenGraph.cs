using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>Where a node of an <see cref="OffscreenGraph"/> comes from.</summary>
public enum OffscreenNodeKind
{
    /// <summary>A passage between two regions of a <c>.world</c> file.</summary>
    Passage,
    /// <summary>An entity with an <see cref="OffscreenNodeComponent"/>.</summary>
    Placed,
}

/// <summary>A place creatures in abstract form travel between.</summary>
/// <param name="Id"><c>passage.&lt;name&gt;</c> or the id of the entity.</param>
/// <param name="Tag">What the game takes it for; <see cref="OffscreenGraph.PassageTag"/> for a passage.</param>
public readonly record struct OffscreenNode(string Id, OffscreenNodeKind Kind, string Tag, Vector3 Position);

/// <summary>A way out of a node.</summary>
/// <param name="Length">Millimeters.</param>
public readonly record struct OffscreenEdge(int To, int Length);

/// <summary>
/// The graph creatures in abstract form move on (docs/引擎MVP架构.md 第 3 节): nodes are the passages of a world and the
/// places put into the scene, edges join the nodes of one region, each as long as the straight line between them. It never
/// changes after the world was made and is part of the state, so a state needs no scene to continue.
/// </summary>
public sealed class OffscreenGraph
{
    public const int MaxNodes = 1024;
    public const string PassageTag = "passage";

    private const string Prefix = "offscreen.";

    private readonly OffscreenEdge[][] _edges;
    private readonly Dictionary<int, int> _lengths = [];
    private readonly (long[] Distance, int[] Next)?[] _toward;

    /// <param name="edges">Pairs of node indices; each joins both ways.</param>
    public OffscreenGraph(ImmutableArray<OffscreenNode> nodes, IEnumerable<(int A, int B)> edges)
    {
        if (nodes.Length > MaxNodes)
            throw new FormatException($"offscreen graph: at most {MaxNodes} nodes, got {nodes.Length}");
        Nodes = nodes;
        var lists = new List<OffscreenEdge>[nodes.Length];
        for (var i = 0; i < lists.Length; i++)
            lists[i] = [];
        var pairs = new SortedSet<(int A, int B)>();
        foreach (var (a, b) in edges)
        {
            if (a < 0 || b < 0 || a >= nodes.Length || b >= nodes.Length || a == b)
                throw new FormatException($"offscreen graph: edge {a} {b} must join two different nodes below {nodes.Length}");
            if (!pairs.Add((Math.Min(a, b), Math.Max(a, b))))
                throw new FormatException($"offscreen graph: edge {a} {b} is there twice");
        }
        foreach (var (a, b) in pairs)
        {
            var length = Math.Max(1, (int)MathF.Round(Vector3.Distance(nodes[a].Position, nodes[b].Position) * 1000f));
            lists[a].Add(new OffscreenEdge(b, length));
            lists[b].Add(new OffscreenEdge(a, length));
            _lengths[a * MaxNodes + b] = _lengths[b * MaxNodes + a] = length;
        }
        Pairs = [.. pairs];
        _edges = [.. lists.Select(list => list.ToArray())];
        _toward = new (long[], int[])?[nodes.Length];
    }

    public ImmutableArray<OffscreenNode> Nodes { get; }

    /// <summary>Every edge once, the lower node first, in order.</summary>
    public ImmutableArray<(int A, int B)> Pairs { get; }

    /// <summary>The ways out of a node, in the order of the nodes they lead to.</summary>
    public ReadOnlySpan<OffscreenEdge> Edges(int node) => _edges[node];

    /// <summary>Length of the edge between two nodes in millimeters, or -1 when there is none.</summary>
    public int Length(int from, int to) => _lengths.GetValueOrDefault(from * MaxNodes + to, -1);

    /// <summary>Shortest way along the edges in millimeters, or -1 when there is none.</summary>
    public long Distance(int from, int to) => Toward(to).Distance[from];

    /// <summary>The node to go to next on the shortest way to <paramref name="to"/>: -1 when already there or when there is no way.</summary>
    public int NextHop(int from, int to) => Toward(to).Next[from];

    /// <summary>The node closest to a point in a straight line (the first of equals), or -1 in a graph without nodes.</summary>
    public int Nearest(Vector3 point)
    {
        var best = -1;
        var bestDistance = float.MaxValue;
        for (var i = 0; i < Nodes.Length; i++)
        {
            var distance = Vector3.DistanceSquared(Nodes[i].Position, point);
            if (distance >= bestDistance)
                continue;
            best = i;
            bestDistance = distance;
        }
        return best;
    }

    /// <summary>Where something is that left <paramref name="from"/> for the neighbor <paramref name="to"/> and came <paramref name="traveled"/> millimeters.</summary>
    public Vector3 Place(int from, int to, long traveled)
    {
        var length = Length(from, to);
        if (length < 0)
            throw new ArgumentException($"offscreen graph: no edge from {from} to {to}");
        return Vector3.Lerp(Nodes[from].Position, Nodes[to].Position, Math.Clamp(traveled / (float)length, 0f, 1f));
    }

    // Distances of every node to one target; found when first asked for. The graph never changes, so this is no state.
    private (long[] Distance, int[] Next) Toward(int target)
    {
        if (_toward[target] is { } known)
            return known;
        var count = Nodes.Length;
        var distance = new long[count];
        var next = new int[count];
        var done = new bool[count];
        Array.Fill(distance, -1L);
        Array.Fill(next, -1);
        distance[target] = 0;
        while (true)
        {
            // The nearest open node, the lowest of equals: the order does not depend on how the graph was put together.
            var node = -1;
            for (var i = 0; i < count; i++)
            {
                if (!done[i] && distance[i] >= 0 && (node < 0 || distance[i] < distance[node]))
                    node = i;
            }
            if (node < 0)
                break;
            done[node] = true;
            foreach (var edge in _edges[node])
            {
                var candidate = distance[node] + edge.Length;
                if (done[edge.To] || (distance[edge.To] >= 0 && (candidate > distance[edge.To] || (candidate == distance[edge.To] && node > next[edge.To]))))
                    continue;
                distance[edge.To] = candidate;
                next[edge.To] = node;
            }
        }
        var result = (distance, next);
        _toward[target] = result;
        return result;
    }

    internal void Write(ParamWriter writer)
    {
        writer.Set(Prefix + "node_count", Nodes.Length);
        for (var i = 0; i < Nodes.Length; i++)
        {
            var prefix = $"{Prefix}node.{i}.";
            writer.Set(prefix + "id", Nodes[i].Id);
            writer.Set(prefix + "kind", Nodes[i].Kind == OffscreenNodeKind.Passage ? "passage" : "placed");
            writer.Set(prefix + "tag", Nodes[i].Tag);
            TerrainDesc.WriteVector(writer, prefix + "position", Nodes[i].Position);
        }
        writer.Set(Prefix + "edge_count", Pairs.Length);
        for (var k = 0; k < Pairs.Length; k++)
            writer.Set($"{Prefix}edge.{k}", string.Create(CultureInfo.InvariantCulture, $"{Pairs[k].A} {Pairs[k].B}"));
    }

    internal static OffscreenGraph Read(ParamReader reader)
    {
        var count = reader.GetInt32(Prefix + "node_count");
        if (count is < 0 or > MaxNodes)
            throw new FormatException($"state: {Prefix}node_count must be 0..{MaxNodes}");
        var nodes = ImmutableArray.CreateBuilder<OffscreenNode>(count);
        for (var i = 0; i < count; i++)
        {
            var prefix = $"{Prefix}node.{i}.";
            var kind = reader.GetString(prefix + "kind") switch
            {
                "passage" => OffscreenNodeKind.Passage,
                "placed" => OffscreenNodeKind.Placed,
                var other => throw new FormatException($"state: {prefix}kind must be passage or placed, got '{other}'"),
            };
            var tag = reader.GetString(prefix + "tag");
            if (!SceneNames.IsSegment(tag))
                throw new FormatException($"state: {prefix}tag must be [a-z][a-z0-9_]*");
            nodes.Add(new OffscreenNode(reader.GetString(prefix + "id"), kind, tag, TerrainDesc.ReadVector(reader, prefix + "position")));
        }
        var edgeCount = reader.GetInt32(Prefix + "edge_count");
        if (edgeCount < 0 || edgeCount > count * (count - 1) / 2)
            throw new FormatException($"state: {Prefix}edge_count is out of range");
        var edges = new List<(int, int)>(edgeCount);
        for (var k = 0; k < edgeCount; k++)
        {
            var key = $"{Prefix}edge.{k}";
            var parts = reader.GetString(key).Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b) || a >= b)
                throw new FormatException($"state: {key} must be two node numbers, the lower first");
            if (edges.Count > 0 && edges[^1].CompareTo((a, b)) >= 0)
                throw new FormatException($"state: {key} is out of order");
            edges.Add((a, b));
        }
        return new OffscreenGraph(nodes.MoveToImmutable(), edges);
    }
}

/// <summary>
/// The abstract form's part of a creature setup: the graph and when a creature changes form. Radii are meters from the
/// focus (<see cref="IGame.Focus"/>): nearer than <see cref="MaterializeRadius"/> an abstract creature gets its body,
/// farther than <see cref="AbstractRadius"/> it gives it up. Creatures in abstract form move once every
/// <see cref="Interval"/> ticks, each on its own tick; two of them nearer than <see cref="MeetDistance"/> meters on the
/// same edge or node meet.
/// </summary>
public sealed record OffscreenSetup(OffscreenGraph Graph, float MaterializeRadius = 6f, float AbstractRadius = 8f, int Interval = 10, float MeetDistance = 1f)
{
    private const string Prefix = "offscreen.";

    /// <summary>Throws when a value is out of range; <paramref name="label"/> starts the message.</summary>
    public void Validate(string label)
    {
        if (Graph.Nodes.Length == 0)
            throw new FormatException($"{label}: the graph needs at least one node, a creature without a body has to be somewhere");
        if (!(MaterializeRadius >= 0f && AbstractRadius >= MaterializeRadius && AbstractRadius <= 1e6f))
            throw new FormatException($"{label}: materialize_radius must be 0 or more and abstract_radius not below it");
        if (Interval is < 1 or > 6000)
            throw new FormatException($"{label}: interval must be 1..6000 ticks");
        if (!(MeetDistance >= 0f && MeetDistance <= 1e6f))
            throw new FormatException($"{label}: meet_distance must be 0 or more");
    }

    /// <summary>
    /// The scene's graph and numbers, or null for a scene without an <see cref="OffscreenComponent"/> (it turns the
    /// abstract form on and holds the numbers) or without nodes: the passages of <paramref name="world"/> and the entities
    /// with an <see cref="OffscreenNodeComponent"/>, joined within each region (all of them in a scene without regions).
    /// </summary>
    public static OffscreenSetup? FromScene(ComposedScene scene, WorldFile? world)
    {
        if (scene.Single<OffscreenComponent>() is not { } found)
            return null;
        var nodes = ImmutableArray.CreateBuilder<OffscreenNode>();
        // The regions each node belongs to, by region id; a passage belongs to both sides.
        var regions = new List<string[]>();
        var map = scene.Each<RegionComponent>().Any() ? RegionMap.FromScene(scene) : null;
        foreach (var passage in world?.Passages ?? [])
        {
            nodes.Add(new OffscreenNode($"passage.{passage.Name}", OffscreenNodeKind.Passage, OffscreenGraph.PassageTag, passage.Position));
            regions.Add([passage.From, passage.To]);
        }
        foreach (var (entity, node) in scene.Each<OffscreenNodeComponent>().OrderBy(item => item.Entity.Id, StringComparer.Ordinal))
        {
            if (!SceneNames.IsSegment(node.Tag))
                throw new FormatException($"{entity.Id}: offscreen_node.tag must be [a-z][a-z0-9_]*");
            nodes.Add(new OffscreenNode(entity.Id, OffscreenNodeKind.Placed, node.Tag, entity.Position));
            regions.Add([map?.OwnerOf(entity.Position).Id ?? ""]);
        }
        if (nodes.Count == 0)
            return null;
        var edges = new List<(int, int)>();
        for (var a = 0; a < nodes.Count; a++)
        {
            for (var b = a + 1; b < nodes.Count; b++)
            {
                if (regions[a].Any(region => regions[b].Contains(region)))
                    edges.Add((a, b));
            }
        }
        var setup = new OffscreenSetup(new OffscreenGraph(nodes.ToImmutable(), edges)) { MaterializeRadius = found.Component.MaterializeRadius, AbstractRadius = found.Component.AbstractRadius, Interval = found.Component.Interval, MeetDistance = found.Component.MeetDistance };
        setup.Validate($"{found.Entity.Id}.offscreen");
        return setup;
    }

    internal void Write(ParamWriter writer)
    {
        writer.Set(Prefix + "materialize_radius", MaterializeRadius);
        writer.Set(Prefix + "abstract_radius", AbstractRadius);
        writer.Set(Prefix + "interval", Interval);
        writer.Set(Prefix + "meet_distance", MeetDistance);
        Graph.Write(writer);
    }

    internal static OffscreenSetup Read(ParamReader reader)
    {
        var setup = new OffscreenSetup(OffscreenGraph.Read(reader), TerrainDesc.ReadFinite(reader, Prefix + "materialize_radius"), TerrainDesc.ReadFinite(reader, Prefix + "abstract_radius"), reader.GetInt32(Prefix + "interval"), TerrainDesc.ReadFinite(reader, Prefix + "meet_distance"));
        setup.Validate("state: offscreen");
        return setup;
    }
}
