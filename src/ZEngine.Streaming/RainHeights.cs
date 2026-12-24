using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// Derives how high a region's own meshes reach, seen along the falling rain, in the tiles of both layers of
/// <see cref="RainWindow"/> (docs/雨淋潮湿.md 12.1). A region knows nothing of what stands above it in another one: the
/// tiles are merged by the greater height when they are shown (<see cref="WorldRain"/>), so editing one region derives
/// only its own.
/// </summary>
internal static class RainHeights
{
    /// <summary>Change when the same region should give different heights or the file layout changes.</summary>
    public const int Version = 1;

    private const int TileCells = RainWindow.TileCells;

    /// <summary>What the heights depend on besides the region (<see cref="RegionBuilder.Hash"/>), for the file name.</summary>
    public static string Suffix(RainSettings settings) => FormattableString.Invariant($"rain{Version}_{settings.Cell}_{settings.Tilt.X}_{settings.Tilt.Y}");

    /// <param name="scene">The region only, at its place in the world.</param>
    public static List<(int Layer, int X, int Z, byte[] Heights)> Build(Scene scene, RainSettings settings)
    {
        var triangles = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        for (var index = 0; index < scene.Instances.Count; index++)
        {
            var instance = scene.Instances[index];
            if (RegionBuilder.IsMovable(scene, index))
                continue;
            if (instance.MaterialIndex >= 0 && instance.MaterialIndex < scene.Materials.Count && scene.Materials[instance.MaterialIndex].Foliage)
                continue;
            var mesh = scene.Meshes[instance.MeshIndex];
            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
                triangles.Add((RainMap.Vertex(mesh.Vertices, mesh.Indices[i], instance.World), RainMap.Vertex(mesh.Vertices, mesh.Indices[i + 1], instance.World), RainMap.Vertex(mesh.Vertices, mesh.Indices[i + 2], instance.World)));
        }
        var result = new List<(int, int, int, byte[])>();
        var heights = new float[TileCells * TileCells];
        for (var layer = 0; layer < RainWindow.Layers; layer++)
        {
            var cell = RainWindow.CellOf(settings.Cell, layer);
            // Sorted into tiles first: one tile of heights at a time in memory, however large the region is.
            foreach (var ((x, z), inside) in ByTile(triangles, cell * TileCells, settings.Tilt))
            {
                Array.Fill(heights, RainMap.Empty);
                foreach (var index in inside)
                {
                    var (a, b, c) = triangles[index];
                    RainMap.Rasterize(heights, TileCells, TileCells, new Vector2(x, z) * (cell * TileCells), cell, settings.Tilt, a, b, c);
                }
                if (heights.Any(height => height > RainMap.Empty))
                    result.Add((layer, x, z, Compress(heights)));
            }
        }
        return result;
    }

    public static void Decompress(Stream stream, float[] heights)
    {
        using var inflate = new DeflateStream(stream, CompressionMode.Decompress, true);
        inflate.ReadExactly(MemoryMarshal.AsBytes(heights.AsSpan()));
    }

    private static byte[] Compress(float[] heights)
    {
        using var bytes = new MemoryStream();
        using (var deflate = new DeflateStream(bytes, CompressionLevel.Fastest, true))
            deflate.Write(MemoryMarshal.AsBytes(heights.AsSpan()));
        return bytes.ToArray();
    }

    private static SortedDictionary<(int X, int Z), List<int>> ByTile(List<(Vector3 A, Vector3 B, Vector3 C)> triangles, float size, Vector2 tilt)
    {
        var tiles = new SortedDictionary<(int, int), List<int>>();
        for (var i = 0; i < triangles.Count; i++)
        {
            var a = RainMap.Project(triangles[i].A, tilt) / size;
            var b = RainMap.Project(triangles[i].B, tilt) / size;
            var c = RainMap.Project(triangles[i].C, tilt) / size;
            var min = Vector2.Min(a, Vector2.Min(b, c));
            var max = Vector2.Max(a, Vector2.Max(b, c));
            for (var z = (int)MathF.Floor(min.Y); z <= (int)MathF.Floor(max.Y); z++)
            {
                for (var x = (int)MathF.Floor(min.X); x <= (int)MathF.Floor(max.X); x++)
                {
                    if (!tiles.TryGetValue((x, z), out var inside))
                        tiles.Add((x, z), inside = []);
                    inside.Add(i);
                }
            }
        }
        return tiles;
    }
}
