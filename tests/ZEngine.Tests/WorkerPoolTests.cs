using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class WorkerPoolTests
{
    private const int TimeoutMs = 30_000;

    private static readonly int[] _counts = [0, 1, 7, 1000, 100_003];
    private static readonly int[] _chunkSizes = [1, 16, 1000];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public void EveryIndexRunsExactlyOnce(int threads)
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(threads);
            Assert.Equal(threads, pool.Threads);
            foreach (var count in _counts)
            {
                foreach (var chunk in _chunkSizes)
                {
                    var hits = new int[count];
                    var badWorker = new int[1];
                    pool.Run(new CountJob(hits, 0, badWorker, threads), count, chunk);
                    Assert.All(hits, hit => Assert.Equal(1, hit));
                    Assert.Equal(0, badWorker[0]);
                }
            }
        });
    }

    [Fact]
    public void ChunksDoNotDependOnThreadCount()
    {
        WithTimeout(() =>
        {
            using var single = new WorkerPool(1);
            using var eight = new WorkerPool(8);
            foreach (var (count, chunk) in new[] { (1000, 16), (100_003, 1000), (7, 1) })
                Assert.Equal(Chunks(single, count, chunk), Chunks(eight, count, chunk));
        });
    }

    [Fact]
    public void NestedRunCompletesAndCoversItsRange()
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(4);
            const int outer = 8;
            const int inner = 1000;
            var hits = new int[outer * inner];
            pool.Run(new NestedJob(pool, hits, inner), outer, 1);
            Assert.All(hits, hit => Assert.Equal(1, hit));
        });
    }

    [Fact]
    public void ExceptionIsRethrownAndPoolKeepsWorking()
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(4);
            var error = Assert.Throws<InvalidOperationException>(() => pool.Run(new ThrowJob(500), 1000, 10));
            Assert.Equal("chunk 500", error.Message);
            var hits = new int[1000];
            pool.Run(new CountJob(hits, 0, new int[1], pool.Threads), hits.Length, 10);
            Assert.All(hits, hit => Assert.Equal(1, hit));
        });
    }

    [Fact]
    public void ConcurrentCallersAllGetCorrectResults()
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(4);
            var results = new int[4][];
            var errors = new ConcurrentQueue<Exception>();
            var callers = new Thread[4];
            for (var c = 0; c < callers.Length; c++)
            {
                var caller = c;
                callers[c] = new Thread(() =>
                {
                    try
                    {
                        var hits = new int[50_000];
                        for (var repeat = 0; repeat < 20; repeat++)
                            pool.Run(new CountJob(hits, 0, new int[1], pool.Threads), hits.Length, 64);
                        results[caller] = hits;
                    }
                    catch (Exception e)
                    {
                        errors.Enqueue(e);
                    }
                });
                callers[c].Start();
            }
            foreach (var caller in callers)
                Assert.True(caller.Join(TimeoutMs), "caller thread did not finish");
            Assert.Empty(errors);
            Assert.All(results, hits => Assert.All(hits, hit => Assert.Equal(20, hit)));
        });
    }

    [Fact]
    public void SteadyStateRunDoesNotAllocate()
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(4);
            var hits = new int[10_000];
            var badWorker = new int[1];
            var job = new CountJob(hits, 0, badWorker, pool.Threads);
            var runs = 0;
            for (var i = 0; i < 10; i++)
                Run();
            Assert.Equal(0.0, ManagedAllocation.PerFrame(100, _ => Run()));
            Assert.All(hits, hit => Assert.Equal(runs, hit));

            void Run()
            {
                pool.Run(job, hits.Length, 100);
                runs++;
            }
        });
    }

    [Theory]
    [InlineData(1, 8)]
    [InlineData(4, 1)]
    [InlineData(4, 8)]
    public void CodeInAJobKnowsIt(int threads, int count)
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(threads);
            var hits = new int[count];
            Assert.False(WorkerPool.IsInJob);
            pool.Run(new InJobJob(pool, hits), count, 1);
            Assert.False(WorkerPool.IsInJob);
            Assert.All(hits, hit => Assert.Equal(1, hit));
            Assert.Throws<InvalidOperationException>(() => pool.Run(new ThrowJob(0), count, 1));
            Assert.False(WorkerPool.IsInJob);
        });
    }

    [Fact]
    public void BusyPoolRunsTheCallerInline()
    {
        WithTimeout(() =>
        {
            using var pool = new WorkerPool(4);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Exception? blockedError = null;
            var blocked = new Thread(() =>
            {
                try
                {
                    pool.Run(new BlockJob(entered, release), 4, 1);
                }
                catch (Exception e)
                {
                    blockedError = e;
                }
            });
            blocked.Start();
            try
            {
                Assert.True(entered.Wait(TimeoutMs), "job A did not start");
                var hits = new int[100];
                var spy = new int[2];
                pool.Run(new SpyJob(hits, spy, Environment.CurrentManagedThreadId), hits.Length, 10);
                Assert.False(release.IsSet);
                Assert.True(blocked.IsAlive, "job A finished before job B returned");
                Assert.All(hits, hit => Assert.Equal(1, hit));
                Assert.Equal(0, spy[0]);
                Assert.Equal(0, spy[1]);
            }
            finally
            {
                release.Set();
                Assert.True(blocked.Join(TimeoutMs), "job A did not finish");
            }
            Assert.Null(blockedError);
        });
    }

    [Fact]
    public void RunFromAnotherPoolsJobStaysInSlotRange()
    {
        WithTimeout(() =>
        {
            using var outer = new WorkerPool(8);
            using var inner = new WorkerPool(2);
            const int count = 20_000;
            var hits = new int[outer.Threads * count];
            var badWorker = new int[1];
            outer.Run(new CrossPoolJob(inner, hits, count, badWorker), outer.Threads, 1);
            Assert.Equal(0, badWorker[0]);
            Assert.All(hits, hit => Assert.Equal(1, hit));
        });
    }

    private static (int Start, int End)[] Chunks(WorkerPool pool, int count, int chunk)
    {
        var chunks = new ConcurrentQueue<(int Start, int End)>();
        pool.Run(new RecordJob(chunks), count, chunk);
        return [.. chunks.OrderBy(c => c.Start)];
    }

    /// <summary>Runs <paramref name="body"/> on its own thread so a deadlock fails the test instead of hanging the run.</summary>
    private static void WithTimeout(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.Start();
        Assert.True(thread.Join(TimeoutMs), "timed out (deadlock?)");
        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    private readonly struct CountJob(int[] hits, int offset, int[] badWorker, int threads) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            if (worker < 0 || worker >= threads)
                Interlocked.Increment(ref badWorker[0]);
            for (var i = start; i < end; i++)
                Interlocked.Increment(ref hits[offset + i]);
        }
    }

    /// <summary>Counts indices for which the code was in a job, before and after a nested run.</summary>
    private readonly struct InJobJob(WorkerPool pool, int[] hits) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
            {
                var before = WorkerPool.IsInJob;
                pool.Run(new CountJob(new int[4], 0, new int[1], pool.Threads), 4, 1);
                if (before && WorkerPool.IsInJob)
                    Interlocked.Increment(ref hits[i]);
            }
        }
    }

    private readonly struct RecordJob(ConcurrentQueue<(int Start, int End)> chunks) : IRangeJob
    {
        public void Execute(int start, int end, int worker) => chunks.Enqueue((start, end));
    }

    private readonly struct NestedJob(WorkerPool pool, int[] hits, int inner) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                pool.Run(new CountJob(hits, i * inner, new int[1], pool.Threads), inner, 16);
        }
    }

    /// <summary>Signals <paramref name="entered"/>, then holds its chunk (and so the pool) until <paramref name="release"/> is set.</summary>
    private readonly struct BlockJob(ManualResetEventSlim entered, ManualResetEventSlim release) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            entered.Set();
            release.Wait(TimeoutMs);
        }
    }

    /// <summary>Counts indices; spy[0] counts chunks with a worker other than 0, spy[1] chunks on a thread other than <paramref name="threadId"/>.</summary>
    private readonly struct SpyJob(int[] hits, int[] spy, int threadId) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            if (worker != 0)
                Interlocked.Increment(ref spy[0]);
            if (Environment.CurrentManagedThreadId != threadId)
                Interlocked.Increment(ref spy[1]);
            for (var i = start; i < end; i++)
                Interlocked.Increment(ref hits[i]);
        }
    }

    /// <summary>Each outer index runs <paramref name="count"/> indices on the <paramref name="inner"/> pool.</summary>
    private readonly struct CrossPoolJob(WorkerPool inner, int[] hits, int count, int[] badWorker) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                inner.Run(new CountJob(hits, i * count, badWorker, inner.Threads), count, 16);
        }
    }

    private readonly struct ThrowJob(int failAt) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            if (start <= failAt && failAt < end)
                throw new InvalidOperationException($"chunk {failAt}");
        }
    }
}
