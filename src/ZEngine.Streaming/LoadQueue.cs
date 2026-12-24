using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace ZEngine.Streaming;

/// <summary>A job that can be queued again after it is done, for what is loaded over and over: queueing it allocates nothing.</summary>
public abstract class LoadJob
{
    private readonly ManualResetEventSlim _done = new(true);
    private ExceptionDispatchInfo? _error;

    /// <summary>Not waiting or running.</summary>
    public bool IsDone => _done.IsSet;

    /// <summary>Waits until the job is done; throws what it threw.</summary>
    public void Wait()
    {
        _done.Wait();
        _error?.Throw();
    }

    /// <summary>Runs on a loading thread.</summary>
    protected abstract void Load();

    internal void Begin()
    {
        if (!IsDone)
            throw new InvalidOperationException("the job is queued already");
        _error = null;
        _done.Reset();
    }

    internal void Execute(int slowdown)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            Load();
        }
#pragma warning disable CA1031 // Comes out of Wait, as with a task.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _error = ExceptionDispatchInfo.Capture(e);
        }
        LoadQueue.Slow(started, slowdown);
        _done.Set();
    }
}

/// <summary>
/// Background threads for loading: read files, decode, build CPU data, never the GPU. Jobs of the simulation run before
/// those of the picture, each in the order they came.
/// </summary>
public sealed class LoadQueue : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Queue<Task> _simulation = new();
    private readonly Queue<(Task? Task, LoadJob? Job)> _picture = new();
    private readonly SemaphoreSlim _work = new(0);
    private readonly Thread[] _threads;
    private readonly int _slowdown;
    private int _pending;
    private volatile bool _stopped;

    /// <param name="slowdown">To test slow disks: every job takes this many times as long as it needs, and at least this many milliseconds.</param>
    public LoadQueue(int threads = 2, int slowdown = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(slowdown, 1);
        _slowdown = slowdown;
        _threads = new Thread[threads];
        for (var i = 0; i < threads; i++)
        {
            // Long-lived loading threads that mostly wait for the disk, not CPU-parallel work (docs/性能与资源设计.md 3.4).
#pragma warning disable RS0030
            _threads[i] = new Thread(Work) { Name = $"load{i}", IsBackground = true, Priority = ThreadPriority.BelowNormal };
#pragma warning restore RS0030
            _threads[i].Start();
        }
    }

    /// <summary>Jobs waiting or running.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>Queues a job; its exception comes out of the task.</summary>
    public Task<T> Run<T>(Func<T> job, bool forSimulation = false)
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        // Whoever awaits the job goes on elsewhere: on a loading thread it would hold up the jobs behind it, and could not dispose the queue.
        var task = new Task<T>(_slowdown == 1 ? job : () => Slowed(job), TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _pending);
        lock (_gate)
        {
            if (forSimulation)
                _simulation.Enqueue(task);
            else
                _picture.Enqueue((task, null));
        }
        _work.Release();
        return task;
    }

    /// <summary>Queues a job of the picture that is not queued already.</summary>
    public void Run(LoadJob job)
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        job.Begin();
        Interlocked.Increment(ref _pending);
        lock (_gate)
            _picture.Enqueue((null, job));
        _work.Release();
    }

    /// <summary>Ends the threads after their current jobs; jobs that still wait never run.</summary>
    public void Dispose()
    {
        if (_stopped)
            return;
        _stopped = true;
        _work.Release(_threads.Length);
        foreach (var thread in _threads)
            thread.Join();
        _work.Dispose();
    }

    private T Slowed<T>(Func<T> job)
    {
        var started = Stopwatch.GetTimestamp();
        var result = job();
        Slow(started, _slowdown);
        return result;
    }

    internal static void Slow(long started, int slowdown)
    {
        if (slowdown > 1)
            Thread.Sleep((int)Math.Max(slowdown, Stopwatch.GetElapsedTime(started).TotalMilliseconds * (slowdown - 1)));
    }

    private void Work()
    {
        while (true)
        {
            _work.Wait();
            if (_stopped)
                return;
            Task? task;
            LoadJob? job = null;
            lock (_gate)
            {
                if (!_simulation.TryDequeue(out task))
                    (task, job) = _picture.Dequeue();
            }
            task?.RunSynchronously();
            job?.Execute(_slowdown);
            Interlocked.Decrement(ref _pending);
        }
    }
}
