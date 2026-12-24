using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Roslyn.Utilities;

namespace ZEngine.Core;

/// <summary>Work over an index range. Implemented by structs so <see cref="WorkerPool.Run"/> does not allocate.</summary>
public interface IRangeJob
{
    /// <summary>Processes indices [<paramref name="start"/>, <paramref name="end"/>).</summary>
    /// <param name="worker">Slot of the executing thread in [0, <see cref="WorkerPool.Threads"/>), for per-thread scratch data.</param>
    void Execute(int start, int end, int worker);
}

/// <summary>
/// The engine's only way to run work on several cores (docs/性能与资源设计.md, section 3). A fixed set of threads sized by
/// <see cref="MachineBudget"/>; <see cref="Run"/> splits an index range into fixed chunks, the calling thread and the
/// workers claim chunks until none is left, and it returns when all are done. Chunk boundaries depend only on the count
/// and the chunk size, never on the thread count, so a job that writes each index's result to its own place gives the
/// same result on any machine. A <see cref="Run"/> issued from inside a job runs serially on the calling thread.
/// </summary>
public sealed unsafe class WorkerPool : IDisposable
{
    private static readonly Lazy<WorkerPool> _shared = new(() => new WorkerPool(MachineBudget.Detect().WorkerThreads));

    [ThreadStatic]
    private static bool _inJob;

    [ThreadStatic]
    private static int _slot;

    [ThreadStatic]
    private static bool _isExecuting;

    // The pool whose worker this thread is; _slot only means something to that pool.
    [ThreadStatic]
    private static WorkerPool? _owner;

    private readonly Thread[] _workers;
    private readonly SemaphoreSlim _wake = new(0);
    // Released once by the worker that finishes last. Not a ManualResetEventSlim: that allocates its lock object on the
    // first wait that blocks, which can happen on any Run and breaks the zero-allocation guarantee.
    private readonly SemaphoreSlim _done = new(0);
    private readonly Lock _gate = new();
    private delegate*<void*, int, int, int, void> _invoke;
    private void* _job;
    private int _count;
    private int _chunk;
    private int _chunks;
    private int _next;
    private int _pending;
    private Exception? _error;
    private volatile bool _disposed;

    /// <param name="threads">Threads that execute a job, the calling thread included (1 = no worker threads).</param>
    public WorkerPool(int threads)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads);
        _workers = new Thread[threads - 1];
        for (var i = 0; i < _workers.Length; i++)
        {
            // The one place that may create threads; everything else goes through this pool.
#pragma warning disable RS0030
            _workers[i] = new Thread(WorkerLoop) { IsBackground = true, Name = $"zengine.worker.{i + 1}" };
#pragma warning restore RS0030
            _workers[i].Start(i + 1);
        }
    }

    /// <summary>Process-wide pool sized by <see cref="MachineBudget.Detect"/>. Threads are a machine resource, so subsystems share it.</summary>
    public static WorkerPool Shared => _shared.Value;

    /// <summary>
    /// The calling thread is inside a job, whether it runs on several threads or, because it is small or the pool is busy, only
    /// on this one. Code that must not run in a job checks it, so that it fails the same on every machine.
    /// </summary>
    public static bool IsInJob => _isExecuting;

    /// <summary>Threads that execute a job, the calling thread included.</summary>
    public int Threads => _workers.Length + 1;

    /// <summary>
    /// Runs <paramref name="job"/> over [0, <paramref name="count"/>) in chunks of <paramref name="chunk"/> indices (the
    /// last one may be shorter) and returns when every chunk is done. The job is copied once; its fields are shared by
    /// all threads, so results belong in arrays it references. The first exception a chunk throws is rethrown here after
    /// the remaining running chunks finish; chunks not yet started are skipped. A caller never waits for another caller:
    /// when the pool is busy (or the call comes from inside a job) the whole job runs on the calling thread, so a frame
    /// cannot stall behind a long background job. Long background work should call Run once per slice of its input.
    /// <c>worker</c> values are unique within one Run call only.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Run<TJob>(in TJob job, int count, int chunk) where TJob : struct, IRangeJob
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunk);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0)
            return;
        var local = job;
        var chunks = (int)(((long)count + chunk - 1) / chunk);
        var helpers = Math.Min(_workers.Length, chunks - 1);
        if (helpers == 0 || _inJob || !_gate.TryEnter())
        {
            // A worker of another pool has a slot number that may exceed this pool's Threads, so it runs as slot 0.
            var slot = 0;
            if (ReferenceEquals(_owner, this))
                slot = _slot;
            var outer = _isExecuting;
            _isExecuting = true;
            try
            {
                for (long start = 0; start < count; start += chunk)
                    local.Execute((int)start, (int)Math.Min(start + chunk, count), slot);
            }
            finally
            {
                _isExecuting = outer;
            }
            return;
        }
        try
        {
            // local lives on this thread's stack until the wait below returns, so the workers may use its address.
            _invoke = &Invoke<TJob>;
            _job = Unsafe.AsPointer(ref local);
            _count = count;
            _chunk = chunk;
            _chunks = chunks;
            _error = null;
            Volatile.Write(ref _next, 0);
            Volatile.Write(ref _pending, helpers);
            _wake.Release(helpers);
            var outer = _isExecuting;
            _inJob = _isExecuting = true;
            RunChunks(0);
            _inJob = false;
            _isExecuting = outer;
            // Always wait: the worker that finishes last releases _done, and that release must be consumed by this Run.
            _done.Wait();
            _job = null;
            var error = _error;
            _error = null;
            if (error != null)
                ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            _gate.Exit();
        }
    }

    private static void Invoke<TJob>(void* job, int start, int end, int worker) where TJob : struct, IRangeJob => Unsafe.AsRef<TJob>(job).Execute(start, end, worker);

    /// <summary>Claims and runs chunks until none is left. Never throws: the first exception is kept for <see cref="Run"/>.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void RunChunks(int worker)
    {
        try
        {
            while (true)
            {
                var index = Interlocked.Increment(ref _next) - 1;
                if (index >= _chunks)
                    return;
                var start = (long)index * _chunk;
                _invoke(_job, (int)start, (int)Math.Min(start + _chunk, _count), worker);
            }
        }
        catch (Exception e)
        {
            Interlocked.CompareExchange(ref _error, e, null);
            // Stop handing out chunks; each thread increments at most once more, so this cannot overflow.
            Volatile.Write(ref _next, int.MaxValue / 2);
        }
    }

    private void WorkerLoop(object? state)
    {
        var worker = (int)state!;
        _slot = worker;
        _owner = this;
        _inJob = _isExecuting = true;
        while (true)
        {
            _wake.Wait();
            if (_disposed)
                return;
            RunChunks(worker);
            if (Interlocked.Decrement(ref _pending) == 0)
                _done.Release();
        }
    }

    /// <summary>Stops the worker threads. Must not be called while a <see cref="Run"/> is in progress.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_workers.Length > 0)
            _wake.Release(_workers.Length);
        foreach (var worker in _workers)
            worker.Join();
        _wake.Dispose();
        _done.Dispose();
    }
}
