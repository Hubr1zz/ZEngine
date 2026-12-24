using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Loads the tiles of a <see cref="MoistureWindow"/>.</summary>
internal sealed class MoistureTiles(WorldMoisture moisture, MoistureWindow window, LoadQueue queue) : BoxTiles(window, queue, () => new MoistureJob(moisture))
{
    private sealed class MoistureJob(WorldMoisture moisture) : Job
    {
        public readonly WorldMoisture.Buffers Buffers = new();

        protected override void Load() => moisture.Fill(Tile, Buffers);
    }

    public MoistureWindow Window => window;

    protected override void Place(StreamedGeometry target, Job job)
    {
        target.WriteMoistureTile(job.Tile, ((MoistureJob)job).Buffers.Texels);
        window.MarkLoaded(job.Tile);
    }
}
