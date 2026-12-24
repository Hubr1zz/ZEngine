using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Loads the tiles of a <see cref="BoxWindow"/>, the nearest ones first.</summary>
internal abstract class BoxTiles(BoxWindow window, LoadQueue queue, Func<WindowTiles<(int X, int Y, int Z)>.Job> createJob) : WindowTiles<(int X, int Y, int Z)>(queue, createJob)
{
    /// <summary>By the place in the texture (<see cref="BoxWindow.Place"/>): the tile is there, but what it is made from has changed since.</summary>
    private readonly bool[] _old = new bool[BoxWindow.Tiles];
    private int _oldCount;

    protected override void Follow(Vector3 camera) => window.Follow(camera);

    protected override bool Covers((int X, int Y, int Z) tile) => window.Covers(tile);

    /// <summary>Loads a covered tile again; until then the picture keeps what it shows.</summary>
    protected void Renew((int X, int Y, int Z) tile)
    {
        if (!window.Covers(tile) || _old[BoxWindow.Place(tile)])
            return;
        _old[BoxWindow.Place(tile)] = true;
        _oldCount++;
    }

    protected override bool TryFindMissing(Vector3 camera, out (int X, int Y, int Z) tile)
    {
        tile = default;
        if (window.IsComplete && _oldCount == 0)
            return false;
        var at = camera / window.TileSize - new Vector3(0.5f);
        var first = window.First;
        var best = float.MaxValue;
        for (var i = 0; i < BoxWindow.Tiles; i++)
        {
            var candidate = (X: first.X + i % BoxWindow.Side, Y: first.Y + i / BoxWindow.Side % BoxWindow.Levels, Z: first.Z + i / (BoxWindow.Side * BoxWindow.Levels));
            var distance = Vector3.DistanceSquared(at, new Vector3(candidate.X, candidate.Y, candidate.Z));
            if (distance >= best || (window.IsLoaded(candidate) && !_old[BoxWindow.Place(candidate)]) || IsLoading(candidate))
                continue;
            best = distance;
            tile = candidate;
        }
        if (best == float.MaxValue)
            return false;
        // The caller loads it now, from what there is now.
        if (_old[BoxWindow.Place(tile)])
        {
            _old[BoxWindow.Place(tile)] = false;
            _oldCount--;
        }
        return true;
    }
}
