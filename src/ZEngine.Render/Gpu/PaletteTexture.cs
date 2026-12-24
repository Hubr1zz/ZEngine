using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>PaletteRow</c> (48 bytes): per-row attributes next to the palette texture.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuPaletteRow
{
    /// <summary>D22 edge color in OKLab.</summary>
    public Vector3 Edge;
    public float Dither;
    /// <summary>0 = soft ramp, n = n levels.</summary>
    public uint Steps;
    /// <summary>0 for rows the palette does not define (they render magenta).</summary>
    public uint Defined;
    public uint Pad0;
    public uint Pad1;
    /// <summary>Color of the hatching lines in OKLab.</summary>
    public Vector3 Ink;
    public uint Pad2;
}

/// <summary>
/// CPU bake of two palettes into the palette texture contents: per layer 256 columns (受光位置 0..1) x 256 rows
/// (row index = v), OKLab (L, a, b, 1) interpolated between stops; undefined rows are magenta.
/// </summary>
public static class PaletteBaker
{
    public const int Width = 256;
    public const int Height = Palette.MaxRows;

    /// <summary>Layers of one pair of palettes: open, closed.</summary>
    public const int Layers = 2;
    public const int TexelsPerLayer = Width * Height;

    /// <summary>OKLab of linear (1, 0, 1).</summary>
    public static Vector3 Magenta { get; } = OkLab.FromLinearSrgb(new Vector3(1f, 0f, 1f));

    /// <summary>Fills one layer: <paramref name="texels"/> holds <see cref="TexelsPerLayer"/> x 4 halves, <paramref name="rows"/> 256 entries.</summary>
    public static void BakeLayer(Palette palette, Span<Half> texels, Span<GpuPaletteRow> rows)
    {
        for (var v = 0; v < Height; v++)
        {
            for (var u = 0; u < Width; u++)
                Store(texels, v * Width + u, Magenta);
            rows[v] = new GpuPaletteRow { Edge = Magenta, Ink = Magenta };
        }
        foreach (var row in palette.Rows)
        {
            for (var u = 0; u < Width; u++)
                Store(texels, row.Index * Width + u, row.SampleOkLab(u / (float)(Width - 1)));
            rows[row.Index] = new GpuPaletteRow
            {
                Edge = OkLab.FromLinearSrgb(OkLab.SrgbToLinear(row.Edge)),
                Dither = row.RampDither,
                Steps = (uint)row.RampSteps,
                Defined = 1,
                Ink = row.InkOkLab(),
            };
        }
    }

    private static void Store(Span<Half> texels, int texel, Vector3 lab)
    {
        texels[texel * 4] = (Half)lab.X;
        texels[texel * 4 + 1] = (Half)lab.Y;
        texels[texel * 4 + 2] = (Half)lab.Z;
        texels[texel * 4 + 3] = (Half)1f;
    }
}

/// <summary>
/// D21 palettes on the GPU: RGBA16Float 2D array 256 x 256 with two layers per slot, 2 slot = open, 2 slot + 1 = closed
/// (blended by <see cref="RenderSettings.PaletteBlend"/>), contents in OKLab; plus a storage buffer of 256
/// <see cref="GpuPaletteRow"/> per layer. Slot 0 holds the world's palettes, the others those of its regions
/// (<see cref="RegionPalettes.Pairs"/>). The shader reads it with textureLoad and interpolates between two columns itself.
/// </summary>
public sealed unsafe class PaletteTexture : IDisposable
{
    private readonly GpuDevice _gpu;
    private GpuTexture? _texture;

    /// <summary>What the layers hold; null = nothing yet.</summary>
    private Palette?[] _layers = [];

    public PaletteTexture(GpuDevice gpu)
    {
        _gpu = gpu;
    }

    public WGPUTextureViewImpl* View => _texture!.View;

    public WGPUBufferImpl* RowBuffer { get; private set; }

    public ulong RowBufferSize { get; private set; }

    /// <summary>Increments whenever <see cref="View"/> and <see cref="RowBuffer"/> are replaced (bind groups that hold them must be rebuilt).</summary>
    public int Generation { get; private set; }

    /// <summary>Bakes the palettes that changed on the CPU and uploads their texture layers and row attributes.</summary>
    public void Upload(Palette open, Palette closed, RegionPalettes regions)
    {
        Palette[] layers = [open, closed, .. regions.Pairs.SelectMany(pair => new[] { pair.Open, pair.Closed })];
        if (layers.Length > _layers.Length)
            Allocate(layers.Length);
        Half[]? texels = null;
        var rows = new GpuPaletteRow[Palette.MaxRows];
        for (var layer = 0; layer < layers.Length; layer++)
        {
            if (_layers[layer] == layers[layer])
                continue;
            texels ??= new Half[PaletteBaker.TexelsPerLayer * 4];
            _layers[layer] = layers[layer];
            PaletteBaker.BakeLayer(layers[layer], texels, rows);
            _texture!.Upload(_gpu, 0, layer, MemoryMarshal.AsBytes(texels.AsSpan()), PaletteBaker.Width, PaletteBaker.Height, 8);
            _gpu.Write<GpuPaletteRow>(RowBuffer, (ulong)(layer * Palette.MaxRows * sizeof(GpuPaletteRow)), rows);
        }
    }

    private void Allocate(int layers)
    {
        Dispose();
        _layers = new Palette?[layers];
        _texture = new GpuTexture(_gpu, "palette", PaletteBaker.Width, PaletteBaker.Height, WGPUTextureFormat.RGBA16Float, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst, layers, 1, isArray: true);
        RowBufferSize = (ulong)(layers * Palette.MaxRows * sizeof(GpuPaletteRow));
        RowBuffer = _gpu.CreateBuffer("palette.rows", RowBufferSize, WGPU.WGPUBufferUsage_Storage);
        Generation++;
    }

    public void Dispose()
    {
        _texture?.Dispose();
        _texture = null;
        if (RowBuffer != null)
            WGPU.BufferRelease(RowBuffer);
        RowBuffer = null;
    }
}
