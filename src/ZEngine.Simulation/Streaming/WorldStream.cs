using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>Where a cell of a streamed world stands for the simulation.</summary>
public enum CellPhase
{
    /// <summary>Asked for; loading. The simulation does not read it.</summary>
    Requested,
    /// <summary>The simulation reads its solids.</summary>
    Active,
    /// <summary>Not read any more; its data stays until the phase ends, in case the focus turns back.</summary>
    Released,
}

/// <summary>Phase of a cell and the tick it began at.</summary>
public readonly record struct CellState(CellPhase Phase, long Tick);

/// <summary>
/// What a <see cref="WorldStream"/> loads its cells from; made by the host (ZEngine.Streaming). Called on the simulation
/// thread only; loading itself may happen anywhere. Several worlds can share one source: it counts requests.
/// </summary>
public interface ICellSource
{
    WorldStreamSettings Settings { get; }

    /// <summary>True when the cell has something for the simulation; other cells never enter the state.</summary>
    bool Contains(CellId cell);

    /// <summary>Every cell <see cref="Contains"/> is true for, in any order; asked when the world is kept whole (<see cref="WorldStreamSettings.IsResident"/>).</summary>
    IEnumerable<CellId> All => [];

    /// <summary>Starts loading and keeps the cell until <see cref="Release"/>.</summary>
    void Request(CellId cell);

    /// <summary>The solids of a requested cell. Blocks until they are loaded; how long that takes must not change the result.</summary>
    /// <param name="tick">For the log: the tick that stands still, or null before the first one (<see cref="WorldStream.Bind"/>), where waiting is expected.</param>
    ISurfaceQuery Wait(CellId cell, long? tick);

    void Release(CellId cell);

    /// <summary>
    /// The collision triangles that reach into a cell, whether it is requested or not: what navigation chunks are built
    /// from (S8). A pure function of the world, callable from any thread. A source without navigation has none.
    /// </summary>
    NavTriangles Triangles(CellId cell) => NavTriangles.Empty;
}

/// <summary>
/// Streaming side of the determinism contract (docs/引擎MVP架构.md 2.2): which cells of a world the simulation may read.
/// From the focus (<see cref="IGame.Focus"/>) in the state it decides what to request; a cell requested at tick T becomes
/// active at the end of tick T + K, no matter how fast it loaded: the world waits for a late one. All of that is state, so
/// loading speed changes only how long a run takes. Step it last, so every module of a tick sees the same cells.
/// Cells within the active radius that are not active (the first tick, a teleport) become active at once: decided from the
/// state as well, and the game never stands in a place without solids.
/// A stream read from state text knows its cells but not their data: <see cref="Bind"/> before the next step.
/// </summary>
[State]
public sealed class WorldStream : IWorldModule, ISurfaceQuery, IDisposable
{
    [Id("world.stream")] public const string ModuleId = "world.stream";

    private const string CellPrefix = "stream.cell.";

    /// <summary>Beyond this (m) the focus is a mistake of the game, such as a body that flew off; the cells then stay as they are.</summary>
    private const float FarthestFocus = 1e6f;

    /// <summary>Most cells one query looks up by id; a longer ray scans the active cells.</summary>
    private const int MaxCovered = 64;

    /// <summary>Below this many active cells a scan is as fast as looking cells up.</summary>
    private const int MinIndexed = 8;

    /// <summary>Looking one cell up costs about as much as testing this many boxes in a scan.</summary>
    private const int IndexedCost = 4;

    [StateByHand("Write: stream.cell.<x>_<y>_<z>, one key per cell")] private readonly SortedDictionary<CellId, CellState> _cells = [];
    [NotState("the active cells of _cells with their data")] private readonly List<(CellId Cell, Vector3 Min, Vector3 Max, ISurfaceQuery[] Queries)> _active = [];
    [NotState("index into _active")] private readonly Dictionary<CellId, int> _activeIndex = [];
    [NotState("query objects handed out until the next step")] private readonly List<ISurfaceQuery> _threads = [];
    [NotState("solids of no cell, one query object per thread; set again by the module that owns them")] private ISurfaceQuery[] _ground = [];
    [NotState("scratch of one update")] private readonly List<(CellId Cell, CellState? State)> _changes = [];
    [NotState("the data of the cells, bound by the host")] private ICellSource? _source;
    [NotState("bound by the host; reads the state of the world")] private Func<World, Vector3?> _focus = _ => null;

    /// <param name="reference">Repository-relative path of the <c>.world</c> file.</param>
    public WorldStream(string reference)
    {
        Reference = reference;
    }

    public string Id => ModuleId;

    /// <summary>The world file the cells belong to; the host binds the source of this file.</summary>
    [StateByHand("Write: stream.world")]
    public string Reference { get; }

    public bool IsBound => _source != null;

    /// <summary>What the cells come from, null before <see cref="Bind"/>.</summary>
    public ICellSource? Source => _source;

    /// <summary>The point the cells load around, as <see cref="Bind"/> was told to find it; null before that.</summary>
    public Vector3? FocusOf(World world) => _focus(world);

    /// <summary>Cells that are requested, active or released, in cell order.</summary>
    public IReadOnlyDictionary<CellId, CellState> Cells => _cells;

    /// <summary>
    /// Connects the stream to its data and to the focus. Loads what the state says is active, or, in a world that has not
    /// started, everything around the focus; both wait for the loading. Cells the source does not know any more (the world
    /// was edited since) are dropped.
    /// </summary>
    public void Bind(World world, ICellSource source, Func<World, Vector3?> focus)
    {
        if (_source != null)
            throw new InvalidOperationException("the world stream is already bound");
        _source = source;
        _focus = focus;
        foreach (var cell in _cells.Keys.Where(cell => !source.Contains(cell)).ToArray())
            _cells.Remove(cell);
        foreach (var cell in _cells.Keys)
            source.Request(cell);
        if (source.Settings.IsResident)
        {
            // Kept whole: what the state does not have active (a new world, or one edited since) is active at once.
            foreach (var cell in source.All)
            {
                if (!(_cells.TryGetValue(cell, out var state) && state.Phase == CellPhase.Active))
                    _changes.Add((cell, new CellState(CellPhase.Active, world.Tick)));
            }
            Apply(source);
            CollectActive(null);
            return;
        }
        if (_cells.Count == 0 && world.Tick == 0)
            Update(world, 0, true);
        else
            CollectActive(null);
    }

    public void Step(World world, InputFrame input)
    {
        if (_source == null)
            throw new InvalidOperationException($"the world stream of {Reference} has no data; the host must bind it before the first step");
        Update(world, world.Tick, false);
    }

    /// <summary>First front-facing solid of the active cells along the ray.</summary>
    public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit) => Raycast(0, origin, delta, out hit);

    /// <summary>Deepest contact with the solids of the active cells.</summary>
    public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth) => SphereContact(0, center, radius, out normal, out depth);

    /// <summary>
    /// Query objects for <paramref name="count"/> threads, each answering exactly as the stream does; the first is the
    /// stream itself. Null when the solids of an active cell can be read from one thread only
    /// (<see cref="IThreadedSurface"/>). Ask on the simulation thread; they hold until the next <see cref="Step"/>.
    /// </summary>
    public IReadOnlyList<ISurfaceQuery>? Threads(int count)
    {
        if (_ground.Length > 0 && _ground.Length < count)
        {
            if (_ground[0] is not IThreadedSurface ground)
                return null;
            var queries = new ISurfaceQuery[count];
            _ground.CopyTo(queries, 0);
            for (var k = _ground.Length; k < count; k++)
                queries[k] = ground.CreateQuery();
            _ground = queries;
        }
        for (var i = 0; i < _active.Count; i++)
        {
            var cell = _active[i];
            if (cell.Queries.Length >= count)
                continue;
            if (cell.Queries[0] is not IThreadedSurface surface)
                return null;
            var queries = new ISurfaceQuery[count];
            cell.Queries.CopyTo(queries, 0);
            for (var k = cell.Queries.Length; k < count; k++)
                queries[k] = surface.CreateQuery();
            _active[i] = cell with { Queries = queries };
        }
        while (_threads.Count < count)
            _threads.Add(_threads.Count == 0 ? this : new ThreadQuery(this, _threads.Count));
        return _threads;
    }

    private bool Raycast(int thread, Vector3 origin, Vector3 delta, out SurfaceHit hit)
    {
        // The ground first: with no cell in the way the answer is its own, bit for bit.
        hit = default;
        var found = false;
        if (_ground.Length > 0 && _ground[thread].Raycast(origin, delta, out var ground))
        {
            hit = ground;
            found = true;
        }
        var min = Vector3.Min(origin, origin + delta);
        var max = Vector3.Max(origin, origin + delta);
        Span<int> covered = stackalloc int[MaxCovered];
        var count = Covered(min, max, covered);
        for (var k = 0; k < (count < 0 ? _active.Count : count); k++)
        {
            var cell = _active[count < 0 ? k : covered[k]];
            if (!Overlaps(cell.Min, cell.Max, min, max) || !cell.Queries[thread].Raycast(origin, delta, out var candidate))
                continue;
            if (found && candidate.Fraction >= hit.Fraction)
                continue;
            hit = candidate;
            found = true;
        }
        return found;
    }

    private bool SphereContact(int thread, Vector3 center, float radius, out Vector3 normal, out float depth)
    {
        // With no cell in the way the answer is the ground's own, also when it touches without depth.
        var found = true;
        if (_ground.Length == 0 || !_ground[thread].SphereContact(center, radius, out normal, out depth))
        {
            normal = default;
            depth = 0f;
            found = false;
        }
        var min = center - new Vector3(radius);
        var max = center + new Vector3(radius);
        Span<int> covered = stackalloc int[MaxCovered];
        var count = Covered(min, max, covered);
        for (var k = 0; k < (count < 0 ? _active.Count : count); k++)
        {
            var cell = _active[count < 0 ? k : covered[k]];
            if (!Overlaps(cell.Min, cell.Max, min, max) || !cell.Queries[thread].SphereContact(center, radius, out var candidate, out var candidateDepth) || candidateDepth <= depth)
                continue;
            normal = candidate;
            depth = candidateDepth;
        }
        return found || depth > 0f;
    }

    // Indices into _active of the cells a box can touch, in cell order, or -1 when looking at every active cell is no
    // slower or the box is no place of a world. The range is widened until the cells next to it fail the very test
    // Overlaps makes (it counts a shared face), and the caller still tests each cell, so the answer is the one a scan of
    // all active cells gives.
    private int Covered(Vector3 min, Vector3 max, Span<int> covered)
    {
        if (_active.Count < MinIndexed || !(min.Length() < FarthestFocus && max.Length() < FarthestFocus))
            return -1;
        var size = _source!.Settings.Cell;
        var low = CellId.Of(min, size);
        var high = CellId.Of(max, size);
        var lowX = Lowest(low.X, min.X, size);
        var lowY = Lowest(low.Y, min.Y, size);
        var lowZ = Lowest(low.Z, min.Z, size);
        var highX = Highest(high.X, max.X, size);
        var highY = Highest(high.Y, max.Y, size);
        var highZ = Highest(high.Z, max.Z, size);
        var cells = ((long)highX - lowX + 1) * ((long)highY - lowY + 1) * ((long)highZ - lowZ + 1);
        if (cells > covered.Length || cells * IndexedCost > _active.Count)
            return -1;
        var count = 0;
        for (var x = lowX; x <= highX; x++)
        {
            for (var y = lowY; y <= highY; y++)
            {
                for (var z = lowZ; z <= highZ; z++)
                {
                    if (_activeIndex.TryGetValue(new CellId(x, y, z), out var index))
                        covered[count++] = index;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Solids that belong to no cell and are there from the first query on: the terrain of the creatures
    /// (<see cref="CreatureField.Connect"/>). They answer with the cells, the nearer hit and the deeper contact win. Not
    /// state: the module they come from has them in its own and sets them again after a state was read. Null takes them away.
    /// Call on the simulation thread, before the query objects of a step are asked for (<see cref="Threads"/>).
    /// </summary>
    public void SetGround(ISurfaceQuery? ground)
    {
        _ground = ground == null ? [] : [ground];
        ActiveVersion++;
    }

    /// <summary>Changes whenever the set of active cells or the ground does; for hosts that derive something from the solids. Not state.</summary>
    [NotState("counts changes of _active for hosts")]
    public int ActiveVersion { get; private set; }

    /// <summary>True when every cell within <paramref name="radius"/> of a point that holds solids is active, so that nothing there falls through a floor still to come.</summary>
    public bool IsActiveAround(Vector3 center, float radius)
    {
        if (_source == null)
            return false;
        var size = _source.Settings.Cell;
        var low = CellId.Of(center - new Vector3(radius), size);
        var high = CellId.Of(center + new Vector3(radius), size);
        for (var x = low.X; x <= high.X; x++)
        {
            for (var y = low.Y; y <= high.Y; y++)
            {
                for (var z = low.Z; z <= high.Z; z++)
                {
                    var cell = new CellId(x, y, z);
                    if (_source.Contains(cell) && !(_cells.TryGetValue(cell, out var state) && state.Phase == CellPhase.Active))
                        return false;
                }
            }
        }
        return true;
    }

    public void Write(ParamWriter writer)
    {
        writer.Set("stream.world", Reference);
        foreach (var (cell, state) in _cells)
            writer.Set(CellPrefix + cell, string.Create(CultureInfo.InvariantCulture, $"{PhaseName(state.Phase)} {state.Tick}"));
    }

    public static WorldStream Read(ParamReader reader)
    {
        var stream = new WorldStream(reader.GetString("stream.world"));
        foreach (var key in reader.Keys.Where(key => key.StartsWith(CellPrefix, StringComparison.Ordinal)))
        {
            var parts = reader.GetString(key).Split(' ');
            if (!CellId.TryParse(key[CellPrefix.Length..], out var cell) || parts.Length != 2 || !TryPhase(parts[0], out var phase) || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var tick))
                throw new FormatException($"key '{reader.Prefix}{key}' must be {CellPrefix}<x>_<y>_<z> = requested|active|released <tick>");
            stream._cells.Add(cell, new CellState(phase, tick));
        }
        return stream;
    }

    /// <summary>Gives every cell back to the source.</summary>
    public void Dispose()
    {
        if (_source == null)
            return;
        foreach (var cell in _cells.Keys)
            _source.Release(cell);
        _cells.Clear();
        _active.Clear();
        _activeIndex.Clear();
        _ground = [];
        _source = null;
    }

    private void Update(World world, long tick, bool binding)
    {
        var source = _source!;
        var settings = source.Settings;
        // Bind made every cell active and nothing changes that.
        if (settings.IsResident)
            return;
        _changes.Clear();
        if (_focus(world) is { } focus && focus.Length() < FarthestFocus)
        {
            var keep = settings.KeepRadius(world.TickRate);
            foreach (var (cell, state) in _cells)
            {
                if (state.Phase != CellPhase.Released && cell.Distance(focus, settings.Cell) > keep)
                    _changes.Add((cell, new CellState(CellPhase.Released, tick)));
            }
            Apply(source);
            var request = new Vector3(settings.RequestRadius(world.TickRate));
            foreach (var cell in CellId.Overlapping(focus - request, focus + request, settings.Cell))
            {
                var distance = cell.Distance(focus, settings.Cell);
                if (distance > request.X || !source.Contains(cell))
                    continue;
                var known = _cells.TryGetValue(cell, out var state);
                if (distance <= settings.ActiveRadius && !(known && state.Phase == CellPhase.Active))
                    _changes.Add((cell, new CellState(CellPhase.Active, tick)));
                else if (!known || state.Phase == CellPhase.Released)
                    _changes.Add((cell, new CellState(CellPhase.Requested, tick)));
            }
            Apply(source);
        }
        foreach (var (cell, state) in _cells)
        {
            if (tick - state.Tick < settings.ActivationTicks)
                continue;
            if (state.Phase == CellPhase.Requested)
                _changes.Add((cell, new CellState(CellPhase.Active, tick)));
            else if (state.Phase == CellPhase.Released)
                _changes.Add((cell, null));
        }
        Apply(source);
        CollectActive(binding ? null : tick);
    }

    private void Apply(ICellSource source)
    {
        foreach (var (cell, state) in _changes)
        {
            if (state is not { } next)
            {
                _cells.Remove(cell);
                source.Release(cell);
                continue;
            }
            if (!_cells.ContainsKey(cell))
                source.Request(cell);
            _cells[cell] = next;
        }
        _changes.Clear();
    }

    // Keeps the query objects of cells that stay active; order is cell order, so ties between cells do not depend on history.
    private void CollectActive(long? tick)
    {
        var next = 0;
        var version = ActiveVersion;
        foreach (var (cell, state) in _cells)
        {
            if (state.Phase != CellPhase.Active)
                continue;
            while (next < _active.Count && _active[next].Cell.CompareTo(cell) < 0)
            {
                _active.RemoveAt(next);
                ActiveVersion++;
            }
            if (next == _active.Count || _active[next].Cell != cell)
            {
                ActiveVersion++;
                var size = _source!.Settings.Cell;
                _active.Insert(next, (cell, cell.Min(size), cell.Max(size), [_source.Wait(cell, tick)]));
            }
            next++;
        }
        if (next < _active.Count)
            ActiveVersion++;
        _active.RemoveRange(next, _active.Count - next);
        if (version == ActiveVersion)
            return;
        _activeIndex.Clear();
        for (var i = 0; i < _active.Count; i++)
            _activeIndex.Add(_active[i].Cell, i);
    }

    // The upper face of cell - 1 is cell * size, as CellId.Max computes it.
    private static int Lowest(int cell, float min, float size)
    {
        while (cell * size >= min)
            cell--;
        return cell;
    }

    private static int Highest(int cell, float max, float size)
    {
        while ((cell + 1) * size <= max)
            cell++;
        return cell;
    }

    private sealed class ThreadQuery(WorldStream stream, int thread) : ISurfaceQuery
    {
        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit) => stream.Raycast(thread, origin, delta, out hit);

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth) => stream.SphereContact(thread, center, radius, out normal, out depth);
    }

    private static bool Overlaps(Vector3 minA, Vector3 maxA, Vector3 minB, Vector3 maxB) => minA.X <= maxB.X && minA.Y <= maxB.Y && minA.Z <= maxB.Z && maxA.X >= minB.X && maxA.Y >= minB.Y && maxA.Z >= minB.Z;

    private static string PhaseName(CellPhase phase) => phase switch
    {
        CellPhase.Requested => "requested",
        CellPhase.Active => "active",
        _ => "released",
    };

    private static bool TryPhase(string text, out CellPhase phase)
    {
        phase = CellPhase.Requested;
        foreach (var candidate in (ReadOnlySpan<CellPhase>)[CellPhase.Requested, CellPhase.Active, CellPhase.Released])
        {
            if (PhaseName(candidate) != text)
                continue;
            phase = candidate;
            return true;
        }
        return false;
    }
}
