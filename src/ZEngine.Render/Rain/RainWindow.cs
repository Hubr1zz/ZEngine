using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>
/// Placement of the rain map of a streamed world (docs/雨淋潮湿.md 12.1): two layers of tiles around the camera, a near one
/// with cells of rain.cell and a far one with cells <see cref="FarScale"/> times as large. Tiles are counted from the
/// world origin on the projection plane of <see cref="RainMap"/> and wrap around in the texture, so a tile keeps its
/// texels while the window moves. Where the near tiles are not there yet the shader takes the far layer, and
/// without that no rain falls. CPU state only; render thread.
/// </summary>
public sealed class RainWindow
{
    /// <summary>Cells along a tile.</summary>
    public const int TileCells = 160;

    /// <summary>Tiles along the window, in both layers.</summary>
    public const int Side = 8;

    public const int Cells = TileCells * Side;
    public const int Layers = 2;
    public const int FarLayer = 1;
    public const int FarScale = 8;
    public const int BytesPerTile = TileCells * TileCells * 2 * sizeof(float);

    /// <summary>The window moves once the camera is this many tiles off its middle: more than half, so it does not go to and fro at a border.</summary>
    private const float Slack = 0.75f;

    /// <summary>Per tile of a layer: itself and its neighbours inside the window.</summary>
    private static readonly ulong[] _around = Around();

    private readonly (int X, int Z)[] _first = new (int, int)[Layers];
    private readonly ulong[] _loaded = new ulong[Layers];
    /// <summary>Per place of a near tile in the texture, so it stays with the tile while the window moves.</summary>
    private readonly List<RainEave>[] _eaves = [.. Enumerable.Range(0, Side * Side).Select(_ => new List<RainEave>())];
    private bool _placed;

    public RainWindow(float cell, Vector2 tilt)
    {
        Cell = cell;
        Tilt = tilt;
    }

    /// <summary>Cell of the near layer (m).</summary>
    public float Cell { get; }

    public Vector2 Tilt { get; }

    public static float CellOf(float cell, int layer) => layer == FarLayer ? cell * FarScale : cell;

    /// <summary>Edge of a tile (m).</summary>
    public float TileSize(int layer) => CellOf(Cell, layer) * TileCells;

    /// <summary>The covered tile with the lowest x and z.</summary>
    public (int X, int Z) First(int layer) => _first[layer];

    /// <summary>Bit z * <see cref="Side"/> + x, counted from <see cref="First"/>: the tile's texels are in the texture.</summary>
    public ulong Loaded(int layer) => _loaded[layer];

    public bool Covers(int layer, int x, int z)
    {
        var (firstX, firstZ) = _first[layer];
        return _placed && x >= firstX && x < firstX + Side && z >= firstZ && z < firstZ + Side;
    }

    public bool IsLoaded(int layer, int x, int z) => Covers(layer, x, z) && (_loaded[layer] & Bit(layer, x, z)) != 0;

    /// <summary>Loaded tiles whose covered neighbours are loaded too, so the shader may look a few cells beyond their edge.</summary>
    public ulong Complete(int layer)
    {
        var complete = 0UL;
        for (var z = 0; z < Side; z++)
        {
            for (var x = 0; x < Side; x++)
            {
                if ((_loaded[layer] & _around[z * Side + x]) == _around[z * Side + x])
                    complete |= 1UL << (z * Side + x);
            }
        }
        return complete;
    }

    public void MarkLoaded(int layer, int x, int z)
    {
        if (Covers(layer, x, z))
            _loaded[layer] |= Bit(layer, x, z);
    }

    /// <summary>Changes whenever <see cref="Eaves"/> may give something else.</summary>
    public int EavesVersion { get; private set; }

    /// <summary>The eaves of a tile of the near layer, none while it is not loaded.</summary>
    public ReadOnlySpan<RainEave> Eaves(int x, int z) => IsLoaded(0, x, z) ? CollectionsMarshal.AsSpan(_eaves[Place(x, z)]) : [];

    /// <summary>Takes the eaves of a covered near tile and gives a list to reuse back.</summary>
    public List<RainEave> SwapEaves(int x, int z, List<RainEave> eaves)
    {
        EavesVersion++;
        var place = Place(x, z);
        var old = _eaves[place];
        _eaves[place] = eaves;
        return old;
    }

    /// <summary>Keeps the camera near the middle; true when a layer covers other tiles than before.</summary>
    public bool Follow(Vector3 camera)
    {
        var moved = false;
        for (var layer = 0; layer < Layers; layer++)
        {
            var at = RainMap.Project(camera, Tilt) / TileSize(layer);
            var (x, z) = _first[layer];
            if (!_placed || MathF.Abs(at.X - (x + Side / 2)) > Slack)
                x = (int)MathF.Round(at.X) - Side / 2;
            if (!_placed || MathF.Abs(at.Y - (z + Side / 2)) > Slack)
                z = (int)MathF.Round(at.Y) - Side / 2;
            if (_placed && (x, z) == _first[layer])
                continue;
            _loaded[layer] = Shifted(_loaded[layer], x - _first[layer].X, z - _first[layer].Z);
            _first[layer] = (x, z);
            EavesVersion++;
            moved = true;
        }
        _placed = true;
        return moved;
    }

    /// <summary>Forgets all tiles (the texture is gone).</summary>
    public void Clear()
    {
        _placed = false;
        EavesVersion++;
        Array.Clear(_loaded);
    }

    /// <summary>First texel of a tile in the texture, on either axis.</summary>
    public static int Texel(int tile) => Wrapped(tile) * TileCells;

    private static int Wrapped(int tile) => ((tile % Side) + Side) % Side;

    private static int Place(int x, int z) => Wrapped(z) * Side + Wrapped(x);

    private ulong Bit(int layer, int x, int z) => 1UL << ((z - _first[layer].Z) * Side + x - _first[layer].X);

    private static ulong[] Around()
    {
        var around = new ulong[Side * Side];
        for (var i = 0; i < around.Length; i++)
        {
            for (var z = Math.Max(i / Side - 1, 0); z <= Math.Min(i / Side + 1, Side - 1); z++)
            {
                for (var x = Math.Max(i % Side - 1, 0); x <= Math.Min(i % Side + 1, Side - 1); x++)
                    around[i] |= 1UL << (z * Side + x);
            }
        }
        return around;
    }

    private static ulong Shifted(ulong tiles, int dx, int dz)
    {
        var kept = 0UL;
        for (var z = 0; z < Side; z++)
        {
            for (var x = 0; x < Side; x++)
            {
                var (oldX, oldZ) = (x + dx, z + dz);
                if (oldX is >= 0 and < Side && oldZ is >= 0 and < Side && (tiles >> (oldZ * Side + oldX) & 1) != 0)
                    kept |= 1UL << (z * Side + x);
            }
        }
        return kept;
    }
}
