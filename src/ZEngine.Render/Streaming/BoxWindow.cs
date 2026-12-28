using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Placement of a 3D texture that follows the camera through a streamed world: tiles around the camera, counted from the
/// world origin and wrapping around in the texture. The shader uses the box from <see cref="Min"/> to <see cref="Max"/>,
/// which holds loaded tiles only. CPU state only; render thread.
/// </summary>
/// <param name="cell">Edge of a cell, which is one texel (m).</param>
/// <param name="tileCells">Cells along a tile.</param>
public abstract class BoxWindow(float cell, int tileCells)
{
    /// <summary>Tiles along x and z.</summary>
    public const int Side = 8;

    /// <summary>Tiles along y.</summary>
    public const int Levels = 4;

    public const int Tiles = Side * Levels * Side;

    /// <summary>The window moves once the camera is this many tiles off its middle: more than half, so it does not go to and fro at a border.</summary>
    private const float Slack = 0.75f;

    /// <summary>By the place in the texture.</summary>
    private readonly bool[] _loaded = new bool[Tiles];
    private int _missing = Tiles;
    private (int X, int Y, int Z) _first;
    private (int X, int Y, int Z) _min;
    private (int X, int Y, int Z) _max;
    private bool _placed;

    /// <summary>Edge of a tile (m).</summary>
    public float TileSize { get; } = cell * tileCells;

    /// <summary>
    /// What the window is there for (m), or null. Along an axis where this fits with a tile to spare on either side, the
    /// window stays around its middle wherever the camera is: a world smaller than the window has no edge of the window, and
    /// none of the fading towards it, inside. Set before the first <see cref="Follow"/>.
    /// </summary>
    public (Vector3 Min, Vector3 Max)? Content { get; set; }

    /// <summary>The covered tile with the lowest coordinates.</summary>
    public (int X, int Y, int Z) First => _first;

    /// <summary>Lowest corner of the box the shader uses; the box is empty while nothing is there.</summary>
    public Vector3 Min => new Vector3(_min.X, _min.Y, _min.Z) * TileSize;

    public Vector3 Max => new Vector3(_max.X, _max.Y, _max.Z) * TileSize;

    /// <summary>First tile of the box from <see cref="Min"/> to <see cref="Max"/>.</summary>
    public (int X, int Y, int Z) MinTile => _min;

    /// <summary>The tile after the last one of the box.</summary>
    public (int X, int Y, int Z) MaxTile => _max;

    public bool IsComplete => _missing == 0;

    public int LoadedTiles => Tiles - _missing;

    public bool Covers((int X, int Y, int Z) tile) => _placed && tile.X >= _first.X && tile.X < _first.X + Side && tile.Y >= _first.Y && tile.Y < _first.Y + Levels && tile.Z >= _first.Z && tile.Z < _first.Z + Side;

    public bool IsLoaded((int X, int Y, int Z) tile) => Covers(tile) && _loaded[Place(tile)];

    /// <summary>The tile's texels are in the texture.</summary>
    public void MarkLoaded((int X, int Y, int Z) tile)
    {
        if (!Covers(tile) || _loaded[Place(tile)])
            return;
        _loaded[Place(tile)] = true;
        if (--_missing > 0)
            return;
        _min = _first;
        _max = (_first.X + Side, _first.Y + Levels, _first.Z + Side);
    }

    /// <summary>Keeps the camera near the middle; true when other tiles are covered than before.</summary>
    public bool Follow(Vector3 camera) => MoveTo(Target(camera));

    /// <summary>Where the window's first tile belongs for a camera: where it is, unless the camera is too far off its middle.</summary>
    public (int X, int Y, int Z) Target(Vector3 camera)
    {
        var at = camera / TileSize;
        return (Moved(_first.X, at.X, Side, 0), Moved(_first.Y, at.Y, Levels, 1), Moved(_first.Z, at.Z, Side, 2));
    }

    /// <summary>Nothing is covered before the first move.</summary>
    public bool IsPlaced => _placed;

    /// <summary>Covers the tiles from <paramref name="first"/> on; true when these are others than before.</summary>
    public bool MoveTo((int X, int Y, int Z) first)
    {
        if (_placed && first == _first)
            return false;
        var old = _first;
        var wasPlaced = _placed;
        _first = first;
        _placed = true;
        _missing = 0;
        for (var i = 0; i < Tiles; i++)
        {
            var tile = (X: _first.X + i % Side, Y: _first.Y + i / Side % Levels, Z: _first.Z + i / (Side * Levels));
            var isKept = wasPlaced && tile.X >= old.X && tile.X < old.X + Side && tile.Y >= old.Y && tile.Y < old.Y + Levels && tile.Z >= old.Z && tile.Z < old.Z + Side;
            _loaded[Place(tile)] &= isKept;
            if (!_loaded[Place(tile)])
                _missing++;
        }
        // What stays covered stays loaded, so the smaller box is good until the new tiles are there.
        _min = (Math.Max(_min.X, _first.X), Math.Max(_min.Y, _first.Y), Math.Max(_min.Z, _first.Z));
        _max = (Math.Min(_max.X, _first.X + Side), Math.Min(_max.Y, _first.Y + Levels), Math.Min(_max.Z, _first.Z + Side));
        return true;
    }

    /// <summary>Forgets all tiles (the texture is gone).</summary>
    public void Clear()
    {
        _placed = false;
        _missing = Tiles;
        _min = _max = default;
        Array.Clear(_loaded);
    }

    /// <summary>First texel of a tile in the texture.</summary>
    public (int X, int Y, int Z) Texel((int X, int Y, int Z) tile) => (Wrapped(tile.X, Side) * tileCells, Wrapped(tile.Y, Levels) * tileCells, Wrapped(tile.Z, Side) * tileCells);

    private int Moved(int first, float at, int count, int axis)
    {

        if (Content is { } content && (content.Max[axis] - content.Min[axis]) / TileSize <= count - 2)
            return (int)MathF.Round((content.Min[axis] + content.Max[axis]) * 0.5f / TileSize) - count / 2;
        if (_placed && MathF.Abs(at - (first + count / 2)) <= Slack)
            return first;
        return (int)MathF.Round(at) - count / 2;
    }

    /// <summary>The same number for tiles that use the same place in the texture, below <see cref="Tiles"/>.</summary>
    public static int Place((int X, int Y, int Z) tile) => (Wrapped(tile.Z, Side) * Levels + Wrapped(tile.Y, Levels)) * Side + Wrapped(tile.X, Side);

    private static int Wrapped(int tile, int count) => ((tile % count) + count) % count;
}
