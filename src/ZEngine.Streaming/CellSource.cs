using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// The solids of a world's cells for <see cref="WorldStream"/>: built on the loader threads, handed out when the simulation
/// waits for them. Cells are shared between the worlds that run on one source and freed when the last one releases them.
/// </summary>
public sealed class CellSource : ICellSource, IDisposable
{
    private sealed class Load : IDisposable
    {
        public volatile bool Dropped;
        public Task<TerrainCollision?> Task = null!;

        public void Dispose()
        {
            Dropped = true;
            Task.ContinueWith(task => task.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private const int TriangleCacheCells = 256;

    private readonly WorldContent _content;
    private readonly LoadQueue _queue;
    private readonly TextWriter _log;
    private readonly ResourceTable<CellId, Load> _cells = new(load => load.Dispose(), 0);
    private readonly ConcurrentDictionary<CellId, Lazy<NavTriangles>> _triangles = new();

    /// <param name="log">Told about every tick that had to wait; <see cref="TextWriter.Null"/> for runs that do not play in real time.</param>
    public CellSource(WorldContent content, LoadQueue queue, TextWriter log)
    {
        _content = content;
        _queue = queue;
        _log = log;
    }

    public WorldStreamSettings Settings => _content.File.Stream;

    /// <summary>Cells somebody holds, loaded or loading.</summary>
    public int Count => _cells.Count;

    /// <summary>Times a running simulation had to stand still for a cell that was due, and how long altogether.</summary>
    public int Waits { get; private set; }

    public double WaitedMs { get; private set; }

    public bool Contains(CellId cell) => _content.SolidCells.ContainsKey(cell);

    public IEnumerable<CellId> All => _content.SolidCells.Keys;

    public void Request(CellId cell)
    {
        var handle = _cells.Acquire(cell, out var created);
        if (!created)
            return;
        var load = new Load();
        var parts = _content.SolidCells[cell];
        load.Task = _queue.Run(() => load.Dropped ? null : Build(parts), true);
        _cells.TrySet(handle, load, parts.Sum(part => (long)part.ColliderTriangles * 3 * (sizeof(int) + 12)));
    }

    public ISurfaceQuery Wait(CellId cell, long? tick)
    {
        var task = _cells.Get(_cells.Find(cell))!.Task;
        if (tick == null || task.IsCompleted)
            return task.GetAwaiter().GetResult()!;
        var started = Stopwatch.GetTimestamp();
        var solids = task.GetAwaiter().GetResult()!;
        var waited = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Waits++;
        WaitedMs += waited;
        _log.WriteLine($"stream: the simulation waited {waited:F1} ms at tick {tick} for cell {cell} to load");
        return solids;
    }

    public void Release(CellId cell)
    {
        _cells.Release(_cells.Find(cell), 0);
        _cells.Collect(0);
    }

    public void Dispose() => _cells.Clear();

    /// <summary>Kept for the last cells asked: a navigation chunk reads its 26 neighbors, so every cell is asked many times.</summary>
    public NavTriangles Triangles(CellId cell)
    {
        if (!_content.SolidCells.TryGetValue(cell, out var parts))
            return NavTriangles.Empty;
        if (_triangles.Count > TriangleCacheCells)
            _triangles.Clear();
        return _triangles.GetOrAdd(cell, _ => new Lazy<NavTriangles>(() =>
        {
            var (vertices, indices) = Collect(parts);
            return new NavTriangles(vertices, indices);
        })).Value;
    }

    private TerrainCollision Build(PartInfo[] parts) => new(Collect(parts));

    private (Vector3[] Vertices, int[] Indices) Collect(PartInfo[] parts)
    {
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        foreach (var part in parts)
        {
            var data = _content.LoadPart(part);
            var first = vertices.Count;
            vertices.AddRange(data.ColliderVertices);
            foreach (var index in data.ColliderIndices)
                indices.Add(first + index);
        }
        return ([.. vertices], [.. indices]);
    }
}
