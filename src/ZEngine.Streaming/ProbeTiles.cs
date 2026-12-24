using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Loads the tiles of a <see cref="ProbeWindow"/> and has the regions baked whose light is missing (<see cref="WorldProbes"/>).</summary>
/// <param name="waitForBakes">Every region the window reaches into is baked before a frame shows (headless pictures).</param>
internal sealed class ProbeTiles(WorldProbes probes, LoadQueue queue, bool waitForBakes) : BoxTiles(probes.Window, queue, () => new ProbeJob(probes))
{
    private sealed class ProbeJob(WorldProbes probes) : Job
    {
        public readonly ProbeBlocks.Buffers Buffers = new(probes.Window.HasTwoStates);

        protected override void Load() => probes.Fill(Tile, Buffers);
    }

    public WorldProbes Probes => probes;

    public override void Update(StreamedGeometry target, Vector3 camera, bool wait)
    {
        probes.Window.Follow(camera);
        probes.Update(camera, waitForBakes);
        while (probes.TryTakeChanged(out var region))
        {
            foreach (var tile in region.Blocks.Keys)
                Renew(tile);
        }
        base.Update(target, camera, wait);
    }

    protected override void Place(StreamedGeometry target, Job job)
    {
        var buffers = ((ProbeJob)job).Buffers;
        target.WriteProbeTile(job.Tile, buffers.Sh, buffers.Aux);
        probes.Window.MarkLoaded(job.Tile);
    }
}
