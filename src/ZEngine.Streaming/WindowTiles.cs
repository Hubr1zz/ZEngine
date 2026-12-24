using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// Keeps the tiles of a window around the camera loaded (<see cref="RainTiles"/>, <see cref="BoxTiles"/>), the most
/// urgent ones first. Loader threads fill a fixed number of buffers, so moving the window allocates nothing here. Uploads
/// share the frame's limit with the meshes. Render thread only.
/// </summary>
internal abstract class WindowTiles<TTile>
    where TTile : struct, IEquatable<TTile>
{
    /// <summary>Tiles being filled at the same time.</summary>
    private const int JobsAtOnce = 8;

    protected abstract class Job : LoadJob
    {
        public bool IsUsed { get; set; }

        public TTile Tile { get; set; }
    }

    private readonly LoadQueue _queue;
    private readonly Job[] _jobs = new Job[JobsAtOnce];

    protected WindowTiles(LoadQueue queue, Func<Job> createJob)
    {
        _queue = queue;
        for (var i = 0; i < _jobs.Length; i++)
            _jobs[i] = createJob();
    }

    /// <summary>Moves the window along.</summary>
    protected abstract void Follow(Vector3 camera);

    protected abstract bool Covers(TTile tile);

    /// <summary>The next tile to load: covered, not loaded and not <see cref="IsLoading"/>. It is loaded right away.</summary>
    protected abstract bool TryFindMissing(Vector3 camera, out TTile tile);

    /// <summary>Uploads what a job has filled and tells the window.</summary>
    protected abstract void Place(StreamedGeometry target, Job job);

    /// <param name="wait">Everything the window covers is there afterwards.</param>
    public virtual void Update(StreamedGeometry target, Vector3 camera, bool wait)
    {
        Follow(camera);
        Take(target, wait);
        Start(camera);
        while (wait && FirstUsed() is { } job)
        {
            job.Wait();
            Take(target, true);
            Start(camera);
        }
    }

    protected bool IsLoading(TTile tile)
    {
        foreach (var job in _jobs)
        {
            if (job.IsUsed && job.Tile.Equals(tile))
                return true;
        }
        return false;
    }

    private Job? FirstUsed()
    {
        foreach (var job in _jobs)
        {
            if (job.IsUsed)
                return job;
        }
        return null;
    }

    private void Take(StreamedGeometry target, bool unlimited)
    {
        foreach (var job in _jobs)
        {
            if (!job.IsUsed || !job.IsDone)
                continue;
            if (!unlimited && target.UploadedBytes >= WorldPresentation.UploadPerFrame)
                return;
            job.IsUsed = false;
            job.Wait();
            // The window may have moved on meanwhile.
            if (Covers(job.Tile))
                Place(target, job);
        }
    }

    private void Start(Vector3 camera)
    {
        foreach (var job in _jobs)
        {
            if (job.IsUsed)
                continue;
            if (!TryFindMissing(camera, out var tile))
                return;
            job.Tile = tile;
            job.IsUsed = true;
            _queue.Run(job);
        }
    }
}
