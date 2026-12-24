using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// The surfaces of a streamed world as voxels for its real-time probes (D22 "流式世界的实时更新"): per region and tile of the
/// <see cref="GiWindow"/> the surfels of the region's own meshes, cached beside its probes under a hash of what they are
/// made from. A tile joins those of all regions that reach into it (<see cref="VoxelTop"/>), so an edit of one region
/// derives only its own. <see cref="Fill"/> runs on loading threads.
/// </summary>
public sealed class WorldVoxels
{
    /// <summary>Change when the same region should give other voxels or the layout of a block changes.</summary>
    internal const int Version = 3;

    private readonly WorldContent _content;
    private readonly WorldProbes _probes;
    private readonly RenderSettings _settings;
    private readonly LoadQueue _background;
    private readonly TextWriter _log;
    private readonly RegionTiles[] _regions;
    private CancellationTokenSource _cancel = new();
    
    /// <summary>What to log about it; null = stopped before it was done.</summary>
    private Task<string?>? _derived;
    private bool _isFailed;

    /// <param name="probes">Those of the same world.</param>
    /// <param name="settings">The probe.* values; not changed any more.</param>
    /// <param name="background">Derives what the cache does not have; its owner outlives this.</param>
    public WorldVoxels(WorldContent content, WorldProbes probes, RenderSettings settings, LoadQueue background, TextWriter log)
    {
        _content = content;
        _probes = probes;
        _settings = settings;
        _background = background;
        _log = log;
        _regions = new RegionTiles[content.Regions.Count];
        Window = new GiWindow(settings);
    }

    public GiWindow Window { get; }

    /// <summary>
    /// Every region has its voxels. Starts to derive them; with <paramref name="wait"/> they are there afterwards, or it
    /// throws. In the background a failure is logged and leaves the light as baked.
    /// </summary>
    public bool IsReady(bool wait)
    {
        if (_derived == null)
        {
            _cancel = new CancellationTokenSource();
            var cancel = _cancel.Token;
            _derived = wait ? Task.FromResult<string?>(Derive(cancel)) : _background.Run(() => TryDerive(cancel));
        }
        if (!wait && !_derived.IsCompleted)
            return false;
        if (!wait && _derived.IsFaulted)
        {
            if (!_isFailed)
                _log.WriteLine($"voxels: error: {_derived.Exception.InnerException?.Message}; the indirect light does not follow the lamps");
            _isFailed = true;
            return false;
        }
        var message = _derived.GetAwaiter().GetResult();
        if (message == null)
        {
            _derived = null;
            return wait && IsReady(true);
        }
        if (message.Length == 0)
            return true;
        _log.WriteLine(message);
        _derived = Task.FromResult<string?>("");
        return true;
    }

    /// <summary>Stops what runs in the background; the next <see cref="IsReady"/> starts again.</summary>
    public void Stop() => _cancel.Cancel();

    private string? TryDerive(CancellationToken cancel)
    {
        try
        {
            return Derive(cancel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private string Derive(CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var paths = new string[_regions.Length];
        var derived = 0;
        for (var i = 0; i < _regions.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var name = _content.Regions[i].Region.Name;
            paths[i] = _content.Cache.VoxelsPath(name, Key(i));
            if (StreamCache.TryLoadVoxels(paths[i], Window.VoxelSize) is { } known)
            {
                _regions[i] = known;
                continue;
            }
            derived++;
            _content.Cache.SaveVoxels(paths[i], Window.VoxelSize, Build(i, cancel));
            _regions[i] = StreamCache.TryLoadVoxels(paths[i], Window.VoxelSize) ?? throw new IOException($"derived voxels of {name} cannot be read back from {paths[i]}");
        }
        if (derived == 0)
            return "";
        _content.Cache.CleanVoxels(paths);
        return FormattableString.Invariant($"voxels: {derived} of {_regions.Length} region(s) derived in {Stopwatch.GetElapsedTime(started).TotalSeconds:F2} s");
    }

    /// <summary>Hash of everything the voxels of a region are made from.</summary>
    internal string Key(int region)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{Version} {Window.VoxelSize} {_settings.ProbeAlbedoScale} {_settings.ProbeSkyRadiance}\n");
        _probes.AppendSurfaces(text, region, []);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
    }

    private List<((int X, int Y, int Z) Tile, byte[] Data)> Build(int region, CancellationToken cancel)
    {
        var scene = _probes.GatherMeshes([region], [], cancel);
        // The sky is far behind everything; its panels would fill many tiles.
        var materials = VoxelGi.Materials(scene, _settings);
        var triangles = TriangleBvh.Triangles(scene).Where(triangle => scene.Materials[triangle.Material] is not { Emissive: true, EmissiveKind: EmissiveKind.Sky }).ToList();
        var result = new List<((int, int, int), byte[])>();
        foreach (var (tile, inside) in ByTile(triangles))
        {
            cancel.ThrowIfCancellationRequested();
            var top = VoxelScene.BuildTop(inside, materials, Window.VoxelOrigin(tile), Window.VoxelSize);
            if (top.Surfels.Length > 0)
                result.Add((tile, Compress(top.Surfels)));
        }
        return result;
    }

    private SortedDictionary<(int X, int Y, int Z), List<BvhTriangle>> ByTile(List<BvhTriangle> triangles)
    {
        var tiles = new SortedDictionary<(int, int, int), List<BvhTriangle>>();
        var origin = Window.VoxelOrigin(default);
        foreach (var triangle in triangles)
        {
            var min = (Vector3.Min(triangle.A, Vector3.Min(triangle.B, triangle.C)) - origin) / Window.TileSize;
            var max = (Vector3.Max(triangle.A, Vector3.Max(triangle.B, triangle.C)) - origin) / Window.TileSize;
            for (var z = (int)MathF.Floor(min.Z); z <= (int)MathF.Floor(max.Z); z++)
            {
                for (var y = (int)MathF.Floor(min.Y); y <= (int)MathF.Floor(max.Y); y++)
                {
                    for (var x = (int)MathF.Floor(min.X); x <= (int)MathF.Floor(max.X); x++)
                    {
                        if (!tiles.TryGetValue((x, y, z), out var inside))
                            tiles.Add((x, y, z), inside = []);
                        inside.Add(triangle);
                    }
                }
            }
        }
        return tiles;
    }

    // The number of surfels, then the surfels.
    private static byte[] Compress(VoxelSurfel[] surfels)
    {
        using var bytes = new MemoryStream();
        bytes.Write(BitConverter.GetBytes(surfels.Length));
        using (var deflate = new DeflateStream(bytes, CompressionLevel.Fastest, true))
            deflate.Write(MemoryMarshal.AsBytes(surfels.AsSpan()));
        return bytes.ToArray();
    }

    /// <summary>The voxels of a tile of the window, from all regions.</summary>
    internal void Fill((int X, int Y, int Z) tile, VoxelTop top)
    {
        top.Clear();
        Span<byte> count = stackalloc byte[sizeof(int)];
        foreach (var region in _regions)
        {
            if (!region.Blocks.TryGetValue(tile, out var block))
                continue;
            using var stream = StreamCache.OpenTile(region, block);
            stream.ReadExactly(count);
            using var inflate = new DeflateStream(stream, CompressionMode.Decompress);
            inflate.ReadExactly(MemoryMarshal.AsBytes(top.Add(BitConverter.ToInt32(count))));
        }
        top.Join(BoxWindow.Place(tile));
    }
}
