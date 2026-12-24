namespace ZEngine.Tests;

/// <summary>Measures what a frame loop allocates on the calling thread.</summary>
internal static class ManagedAllocation
{
    private const int Rounds = 3;

    /// <summary>
    /// Managed bytes per frame over <paramref name="frames"/> calls; the lowest of up to three rounds. A background garbage
    /// collection caused by tests running in parallel counts the unused rest of this thread's allocation buffer as allocated:
    /// any multiple of 8 up to 8 KB, and only once, because the buffer stays empty until the thread allocates again. A frame
    /// that allocates does so in every round. The index restarts at 0 each round; state that must go on counts by itself.
    /// </summary>
    public static double PerFrame(int frames, Action<int> frame)
    {
        var lowest = long.MaxValue;
        for (var round = 0; round < Rounds && lowest > 0; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < frames; i++)
                frame(i);
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return lowest / (double)frames;
    }
}
