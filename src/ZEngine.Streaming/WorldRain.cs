using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// The rain map of an opened world (docs/雨淋潮湿.md 12.1), a tile at a time from any thread: the greatest height of all
/// regions, and for the near layer the puddle potential and the eaves, which need the merged heights some way around the tile.
/// </summary>
public sealed class WorldRain
{
    private const int TileCells = RainWindow.TileCells;

    private readonly StreamCache _cache;
    private readonly Dictionary<(int Layer, int X, int Z), List<(RegionHeights Region, RainTile Tile)>> _tiles = [];

    internal WorldRain(StreamCache cache, RainSettings settings, IReadOnlyList<RegionHeights> regions)
    {
        _cache = cache;
        Settings = settings;
        Border = (int)MathF.Ceiling(settings.PuddleRadius / settings.Cell) + 1;
        foreach (var region in regions)
        {
            foreach (var tile in region.Tiles)
            {
                var key = (tile.Layer, tile.X, tile.Z);
                if (!_tiles.TryGetValue(key, out var sources))
                    _tiles.Add(key, sources = []);
                sources.Add((region, tile));
            }
        }
    }

    public RainSettings Settings { get; }

    /// <summary>Cells around a tile of the near layer that its puddles depend on.</summary>
    public int Border { get; }

    /// <summary>Working memory of <see cref="Fill"/>, reused from tile to tile by one thread at a time.</summary>
    public sealed class Buffers(WorldRain rain)
    {
        internal readonly float[] Source = new float[TileCells * TileCells];
        internal readonly float[] Heights = new float[(TileCells + 2 * rain.Border) * (TileCells + 2 * rain.Border)];
        internal readonly float[] Potential = new float[(TileCells + 2 * rain.Border) * (TileCells + 2 * rain.Border)];
        internal readonly RainMap.EaveGroup[] EaveGroups = new RainMap.EaveGroup[RainMap.EaveGroups(TileCells, TileCells, rain.Settings.Cell)];
        internal readonly float[] Texels = new float[TileCells * TileCells * 2];

        /// <summary>The eaves of the filled tile (near layer); may be swapped for another list.</summary>
        public List<RainEave> Eaves { get; set; } = [];

        /// <summary>The filled tile as the texture takes it.</summary>
        public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(Texels.AsSpan());

        /// <summary>Top height of a cell of the filled tile.</summary>
        public float Height(int x, int z) => Texels[2 * (z * TileCells + x)];

        /// <summary>Puddle potential of a cell of the filled tile.</summary>
        public float PotentialOf(int x, int z) => Texels[2 * (z * TileCells + x) + 1];
    }

    public void Fill(int layer, int x, int z, Buffers buffers)
    {
        var width = TileCells + 2 * Border;
        var heights = buffers.Heights;
        var potential = buffers.Potential;
        Array.Fill(heights, RainMap.Empty);
        var isNear = layer != RainWindow.FarLayer;
        var reach = isNear ? (Border + TileCells - 1) / TileCells : 0;
        for (var dz = -reach; dz <= reach; dz++)
        {
            for (var dx = -reach; dx <= reach; dx++)
                Merge(layer, x + dx, z + dz, Border + dx * TileCells, Border + dz * TileCells, width, buffers);
        }
        buffers.Eaves.Clear();
        if (isNear)
        {
            var origin = new Vector2(x * TileCells - Border, z * TileCells - Border) * Settings.Cell;
            RainMap.ComputePotential(heights, potential, width, width, Settings.Cell, Settings, Border);
            RainMap.ApplyMasks(Settings.PuddleMasks, heights, potential, width, origin, Settings.Cell, Settings.Tilt);
            RainMap.FindEaves(heights, width, width, Border, origin, Settings.Cell, Settings.Tilt, Settings.DripDrop, buffers.EaveGroups, buffers.Eaves);
        }
        for (var row = 0; row < TileCells; row++)
        {
            var from = (row + Border) * width + Border;
            for (var i = 0; i < TileCells; i++)
            {
                buffers.Texels[2 * (row * TileCells + i)] = heights[from + i];
                buffers.Texels[2 * (row * TileCells + i) + 1] = isNear ? potential[from + i] : 0f;
            }
        }
    }

    // Raises the heights to those of a tile whose first cell lies at (left, top) of the buffer.
    private void Merge(int layer, int x, int z, int left, int top, int width, Buffers buffers)
    {
        if (!_tiles.TryGetValue((layer, x, z), out var sources))
            return;
        var first = Math.Max(-left, 0);
        var count = Math.Min(width - left, TileCells) - first;
        foreach (var (region, tile) in sources)
        {
            _cache.LoadHeights(region, tile, buffers.Source);
            for (var row = Math.Max(-top, 0); row < Math.Min(width - top, TileCells); row++)
            {
                var from = buffers.Source.AsSpan(row * TileCells + first, count);
                var to = buffers.Heights.AsSpan((top + row) * width + left + first, count);
                for (var i = 0; i < from.Length; i++)
                    to[i] = MathF.Max(to[i], from[i]);
            }
        }
    }
}
