#if DEBUG
using System.Collections.Concurrent;
using System.Reflection.Metadata;

[assembly: MetadataUpdateHandler(typeof(ZTestbed.CodeUpdates))]

namespace ZTestbed;

/// <summary>
/// Hot reload layer 2 entry point (development builds): .NET calls <see cref="ClearCache"/> and
/// <see cref="UpdateApplication"/> after dotnet watch (or an IDE) applied a code change, on a worker thread. The types
/// are queued; the window loop takes them (<see cref="TryTake"/>) and clears caches and rebuilds its dispatch tables on
/// the main thread (<see cref="HotReloadHost"/>: renderer passes of the changed types are rebuilt, params re-applied).
/// Static constructors do not run again, so anything cached from reflection, delegates or shaders must be rebuilt there.
/// </summary>
internal static class CodeUpdates
{
    private static readonly ConcurrentQueue<Type[]> _updates = new();

    /// <summary>Called by the runtime before <see cref="UpdateApplication"/>; nothing caches per type outside the main loop yet.</summary>
    public static void ClearCache(Type[]? types)
    {
    }

    public static void UpdateApplication(Type[]? types) => _updates.Enqueue(types ?? []);

    /// <summary>Takes all queued updates as one set of changed types; false when none arrived.</summary>
    public static bool TryTake(out HashSet<Type> types)
    {
        types = [];
        var any = false;
        while (_updates.TryDequeue(out var batch))
        {
            any = true;
            types.UnionWith(batch);
        }
        return any;
    }
}
#endif
