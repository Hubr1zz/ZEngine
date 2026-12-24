using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>Hatch</c> (hatch.wgsl, 176 bytes, uniform).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct HatchUniforms
{
    public float SpacingPx;
    public float WidthPx;
    public float Strength;
    public float BaseSpacing;
    public float FadeNear;
    public float FadeFar;
    public float FadeCurve;
    public float FarWidth;
    public float FarSpacing;
    public float ToneDark;
    public float ToneLight;
    public float Grain;
    public float Crease;
    public float Patch;
    public float LinesMin;
    public float LinesMax;
    public float StrokeLength;
    public float LengthRandom;
    public float SpacingRandom;
    public float GroupDensity;
    public float Scatter;
    public float Bend;
    public float Cross;
    public float CrossTurn;
    public float CrossShare;
    public float GrazeStart;
    public float GrazeEnd;
    public float CrossCos2;
    public float LongShare;
    public float LongLength;
    public float LightCut;
    public float Form;
    public float Reach;
    public float Stain;
    public float PaleStart;
    public float PaleEnd;
    public float PaleLines;
    public float PaleInk;
    public float CrossLength;
    public float CrossWidth;
    public float BreakWidth;
    public float Pad0;
    public float Pad1;
    public float Pad2;
}

/// <summary>
/// Uniform buffer of <see cref="HatchSettings"/>, read by the geometry passes (where lines lie) and the lighting pass (which
/// are drawn), and the tile with the groups of strokes (hatch_bake.wgsl), drawn again when a setting that shapes them changes.
/// </summary>
public sealed unsafe class HatchResources : IDisposable
{
    /// <summary>Line distances per side of the tile (HATCH_TILE_LINES) and texels per line distance.</summary>
    private const int TileLines = 128;
    private const int LineTexels = 8;

    private readonly WGPUShaderModuleImpl* _shader;
    private readonly WGPUBindGroupLayoutImpl* _layout;
    private readonly WGPUPipelineLayoutImpl* _pipelineLayout;
    private readonly WGPUComputePipelineImpl* _pipeline;
    private readonly WGPUBindGroupImpl* _group;
    private readonly GpuDevice _gpu;
    private HatchUniforms _wanted;
    private HatchUniforms? _baked;

    public HatchResources(GpuDevice gpu)
    {
        _gpu = gpu;
        UniformBuffer = gpu.CreateBuffer("hatch.uniforms", (ulong)sizeof(HatchUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        Tile = new GpuTexture(gpu, "hatch.tile", TileLines * LineTexels, TileLines * LineTexels, WGPUTextureFormat.RGBA16Float, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_StorageBinding);
        Middles = new GpuTexture(gpu, "hatch.middles", TileLines * LineTexels, TileLines * LineTexels, WGPUTextureFormat.RGBA16Float, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_StorageBinding);
        _shader = gpu.CreateShader("hatch_bake.wgsl", ShaderLibrary.Load("hatch.wgsl") + ShaderLibrary.Load("hatch_bake.wgsl"));
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "hatch.bake.bgl", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Compute, WGPUBufferBindingType.Uniform), GpuHelpers.StorageTextureLayout(1, WGPU.WGPUShaderStage_Compute, WGPUTextureFormat.RGBA16Float, WGPUTextureViewDimension._2D), GpuHelpers.StorageTextureLayout(2, WGPU.WGPUShaderStage_Compute, WGPUTextureFormat.RGBA16Float, WGPUTextureViewDimension._2D)]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "hatch.bake.layout", [(nint)_layout]);
        _pipeline = GpuHelpers.CreateComputePipeline(gpu, "hatch.bake", _pipelineLayout, _shader);
        _group = GpuHelpers.CreateBindGroup(gpu, "hatch.bake.bg", _layout, [GpuHelpers.BufferEntry(0, UniformBuffer, (ulong)sizeof(HatchUniforms)), GpuHelpers.TextureEntry(1, Tile.View), GpuHelpers.TextureEntry(2, Middles.View)]);
    }

    public WGPUBufferImpl* UniformBuffer { get; }

    /// <summary>Distance to the strokes and rank of the groups of both layers (hatch_bake.wgsl).</summary>
    public GpuTexture Tile { get; }

    /// <summary>The way from each place of <see cref="Tile"/> to the middle of its group.</summary>
    public GpuTexture Middles { get; }

    public void Upload(HatchSettings settings)
    {
        var uniforms = new HatchUniforms
        {
            SpacingPx = settings.SpacingPx,
            WidthPx = settings.WidthPx,
            Strength = settings.Strength,
            BaseSpacing = settings.BaseSpacing,
            FadeNear = settings.FadeNear,
            FadeFar = settings.FadeFar,
            FadeCurve = settings.FadeCurve,
            FarWidth = settings.FarWidth,
            FarSpacing = settings.FarSpacing,
            ToneDark = settings.ToneDark,
            ToneLight = settings.ToneLight,
            Grain = settings.Grain,
            Crease = settings.Crease,
            Patch = settings.Patch,
            LinesMin = settings.LinesMin,
            LinesMax = settings.LinesMax,
            StrokeLength = settings.StrokeLength,
            LengthRandom = settings.LengthRandom,
            SpacingRandom = settings.SpacingRandom,
            GroupDensity = settings.GroupDensity,
            Scatter = float.DegreesToRadians(settings.Scatter),
            Bend = settings.Bend,
            Cross = settings.Cross,
            CrossTurn = float.DegreesToRadians(90f - settings.CrossAngle),
            CrossShare = settings.CrossShare,
            GrazeStart = MathF.Cos(float.DegreesToRadians(settings.GrazeStart)),
            GrazeEnd = MathF.Cos(float.DegreesToRadians(settings.GrazeEnd)),
            CrossCos2 = MathF.Pow(MathF.Sin(float.DegreesToRadians(settings.CrossAngle)), 2f),
            LongShare = settings.LongShare,
            LongLength = settings.LongLength,
            LightCut = settings.LightCut,
            Form = settings.Form,
            Reach = settings.Reach,
            Stain = settings.Stain,
            PaleStart = settings.PaleStart,
            PaleEnd = settings.PaleEnd,
            PaleLines = settings.PaleLines,
            PaleInk = settings.PaleInk,
            CrossLength = settings.CrossLength,
            CrossWidth = settings.CrossWidth,
            BreakWidth = settings.BreakWidth,
        };
        _gpu.Write(UniformBuffer, uniforms);
        // The tile only changes with what shapes the groups.
        _wanted = new HatchUniforms { LinesMin = uniforms.LinesMin, LinesMax = uniforms.LinesMax, StrokeLength = uniforms.StrokeLength, LengthRandom = uniforms.LengthRandom, SpacingRandom = uniforms.SpacingRandom, GroupDensity = uniforms.GroupDensity, Scatter = uniforms.Scatter, Bend = uniforms.Bend, CrossTurn = uniforms.CrossTurn, CrossShare = uniforms.CrossShare, CrossLength = uniforms.CrossLength, LongShare = uniforms.LongShare, LongLength = uniforms.LongLength };
    }

    /// <summary>Draws the tile when a setting that shapes the groups changed since the last time.</summary>
    public void Bake(WGPUCommandEncoderImpl* encoder)
    {
        if (_baked is { } baked && MemoryMarshal.AsBytes(new ReadOnlySpan<HatchUniforms>(in baked)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<HatchUniforms>(in _wanted))))
            return;
        _baked = _wanted;
        var pass = GpuHelpers.BeginComputePass(encoder, "hatch.bake"u8);
        WGPU.ComputePassEncoderSetPipeline(pass, _pipeline);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _group, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, TileLines, TileLines, 1);
        GpuHelpers.EndComputePass(pass);
    }

    public void Dispose()
    {
        WGPU.BindGroupRelease(_group);
        WGPU.ComputePipelineRelease(_pipeline);
        WGPU.PipelineLayoutRelease(_pipelineLayout);
        WGPU.BindGroupLayoutRelease(_layout);
        WGPU.ShaderModuleRelease(_shader);
        Tile.Dispose();
        Middles.Dispose();
        WGPU.BufferRelease(UniformBuffer);
    }
}
