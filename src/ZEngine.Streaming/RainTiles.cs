using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Loads the tiles of a <see cref="RainWindow"/>: the far layer first, then the nearest ones.</summary>
internal sealed class RainTiles(WorldRain rain, LoadQueue queue) : WindowTiles<(int Layer, int X, int Z)>(queue, () => new RainJob(rain))
{
    private sealed class RainJob(WorldRain rain) : Job
    {
        public readonly WorldRain.Buffers Buffers = new(rain);

        protected override void Load() => rain.Fill(Tile.Layer, Tile.X, Tile.Z, Buffers);
    }

    public RainWindow Window { get; } = new(rain.Settings.Cell, rain.Settings.Tilt);

    protected override void Follow(Vector3 camera) => Window.Follow(camera);

    protected override bool Covers((int Layer, int X, int Z) tile) => Window.Covers(tile.Layer, tile.X, tile.Z);

    protected override void Place(StreamedGeometry target, Job job)
    {
        var (layer, x, z) = job.Tile;
        var buffers = ((RainJob)job).Buffers;
        target.WriteRainTile(layer, x, z, buffers.Bytes);
        Window.MarkLoaded(layer, x, z);
        if (layer != RainWindow.FarLayer)
            buffers.Eaves = Window.SwapEaves(x, z, buffers.Eaves);
    }

    protected override bool TryFindMissing(Vector3 camera, out (int Layer, int X, int Z) tile) => TryFindMissing(RainWindow.FarLayer, camera, out tile) || TryFindMissing(0, camera, out tile);

    private bool TryFindMissing(int layer, Vector3 camera, out (int Layer, int X, int Z) nearest)
    {
        nearest = default;
        if (Window.Loaded(layer) == ulong.MaxValue)
            return false;
        var at = RainMap.Project(camera, Window.Tilt) / Window.TileSize(layer) - new Vector2(0.5f);
        var (firstX, firstZ) = Window.First(layer);
        var best = float.MaxValue;
        for (var z = firstZ; z < firstZ + RainWindow.Side; z++)
        {
            for (var x = firstX; x < firstX + RainWindow.Side; x++)
            {
                var distance = Vector2.DistanceSquared(at, new Vector2(x, z));
                if (distance >= best || Window.IsLoaded(layer, x, z) || IsLoading((layer, x, z)))
                    continue;
                best = distance;
                nearest = (layer, x, z);
            }
        }
        return best < float.MaxValue;
    }
}
