using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>One compute step of the grass sheet: a pipeline whose bind group follows <see cref="GrassSheetResources.Generation"/>.</summary>
internal sealed unsafe class GrassSheetKernel : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly string _label;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPUBindGroupImpl* _group;
    private readonly List<nint> _pipelines = [];

    public GrassSheetKernel(GpuDevice gpu, string label, string source, ReadOnlySpan<WGPUBindGroupLayoutEntry> layout, params string[] entryPoints)
    {
        _gpu = gpu;
        _label = label;
        _shader = gpu.CreateShader($"{label}.wgsl", source);
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, $"{label}.bgl", layout);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_layout]);
        foreach (var entry in entryPoints)
            _pipelines.Add((nint)GpuHelpers.CreateComputePipeline(gpu, $"{label}.{entry}", _pipelineLayout, _shader, entry));
    }

    public void Bind(ReadOnlySpan<WGPUBindGroupEntry> entries)
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = GpuHelpers.CreateBindGroup(_gpu, $"{_label}.bg", _layout, entries);
    }

    public void Dispatch(WGPUComputePassEncoderImpl* pass, uint groupsPerSide, int entry = 0)
    {
        WGPU.ComputePassEncoderSetPipeline(pass, (WGPUComputePipelineImpl*)_pipelines[entry]);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _group, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, groupsPerSide, groupsPerSide, 1);
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = null;
        foreach (var pipeline in _pipelines)
            WGPU.ComputePipelineRelease((WGPUComputePipelineImpl*)pipeline);
        _pipelines.Clear();
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_layout != null)
            WGPU.BindGroupLayoutRelease(_layout);
        _layout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}

/// <summary>
/// Grass sheet, compute: the field around the camera (sheet_wind.wgsl, sheet_build.wgsl, sheet_resolve.wgsl): wind,
/// tufts, clouds, height, thickness toward the sun, shadows. Recomputed from the time every frame; no state is kept.
/// </summary>
public sealed unsafe class GrassSheetFieldPass(GrassSheetResources sheet) : IRenderPass
{
    private GrassSheetKernel? _wind;
    private GrassSheetKernel? _build;
    private GrassSheetKernel? _resolve;
    private int _generation = -1;

    public string Name => "SheetField";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var compute = WGPU.WGPUShaderStage_Compute;
        var common = ShaderLibrary.Load("sheet_common.wgsl");
        _wind = new GrassSheetKernel(gpu, "sheet_wind", common + ShaderLibrary.Load("sheet_wind.wgsl"),
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            Storage(1, sheet.Wind.Format),
        ], "cs_main");
        _build = new GrassSheetKernel(gpu, "sheet_build", common + ShaderLibrary.Load("sheet_build.wgsl"),
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            Storage(2, WGPUTextureFormat.RGBA32Float),
            Storage(3, WGPUTextureFormat.RGBA16Float),
            Storage(4, WGPUTextureFormat.RGBA8Unorm),
            Storage(5, WGPUTextureFormat.RGBA8Unorm),
        ], "cs_main");
        _resolve = new GrassSheetKernel(gpu, "sheet_resolve", common + ShaderLibrary.Load("sheet_resolve.wgsl"),
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            Storage(2, WGPUTextureFormat.RGBA32Float),
            Storage(3, WGPUTextureFormat.RGBA16Float),
        ], "cs_main");
    }

    private static WGPUBindGroupLayoutEntry Storage(uint binding, WGPUTextureFormat format) => GpuHelpers.StorageTextureLayout(binding, WGPU.WGPUShaderStage_Compute, format, WGPUTextureViewDimension._2D);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!sheet.Active)
            return;
        if (_generation != sheet.Generation)
            Bind();
        var groups = GpuHelpers.Groups(sheet.Resolution, 8);
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "sheet_field"u8, context.SpanWrites());
        _wind!.Dispatch(pass, GpuHelpers.Groups(GrassSheetResources.WindSize, 8));
        _build!.Dispatch(pass, groups);
        _resolve!.Dispatch(pass, groups);
        GpuHelpers.EndComputePass(pass);
    }

    private void Bind()
    {
        var uniform = GpuHelpers.BufferEntry(0, sheet.UniformBuffer, (ulong)sizeof(GrassSheetUniforms));
        _wind!.Bind([uniform, GpuHelpers.TextureEntry(1, sheet.Wind.View)]);
        _build!.Bind([uniform, GpuHelpers.TextureEntry(1, sheet.Wind.View), GpuHelpers.TextureEntry(2, sheet.State.View), GpuHelpers.TextureEntry(3, sheet.Tuft.View), GpuHelpers.TextureEntry(4, sheet.Shape.View), GpuHelpers.TextureEntry(5, sheet.Mask.View)]);
        _resolve!.Bind([uniform, GpuHelpers.TextureEntry(1, sheet.State.View), GpuHelpers.TextureEntry(2, sheet.Field.View), GpuHelpers.TextureEntry(3, sheet.Land.View)]);
        _generation = sheet.Generation;
    }

    public void Dispose()
    {
        _wind?.Dispose();
        _build?.Dispose();
        _resolve?.Dispose();
    }
}

/// <summary>Grass sheet, compute: the blades in view and the instance counts of their two draws (sheet_generate.wgsl).</summary>
public sealed unsafe class GrassSheetBladesPass(GrassSheetResources sheet) : IRenderPass
{
    private GrassSheetKernel? _generate;
    private int _generation = -1;

    public string Name => "SheetBlades";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        var compute = WGPU.WGPUShaderStage_Compute;
        var source = string.Concat(new[] { "sheet_common.wgsl", "sheet_blade.wgsl", "sheet_root.wgsl", "sheet_generate.wgsl" }.Select(ShaderLibrary.Load));
        _generate = new GrassSheetKernel(graph.Gpu, "sheet_generate", source,
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.TextureLayout(2, compute, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(3, compute, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(4, compute, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(5, compute, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(6, compute),
            GpuHelpers.BufferLayout(7, compute, WGPUBufferBindingType.Storage),
            GpuHelpers.BufferLayout(8, compute, WGPUBufferBindingType.Storage),
        ], "cs_main", "cs_clamp");
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!sheet.Active)
            return;
        if (_generation != sheet.Generation)
            Bind();
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "sheet_blades"u8, context.SpanWrites());
        _generate!.Dispatch(pass, GpuHelpers.Groups(sheet.CellsPerSide, 8));
        _generate.Dispatch(pass, 1, 1);
        GpuHelpers.EndComputePass(pass);
    }

    private void Bind()
    {
        _generate!.Bind(
        [
            GpuHelpers.BufferEntry(0, sheet.UniformBuffer, (ulong)sizeof(GrassSheetUniforms)),
            GpuHelpers.TextureEntry(1, sheet.Field.View),
            GpuHelpers.TextureEntry(2, sheet.Land.View),
            GpuHelpers.TextureEntry(3, sheet.Mask.View),
            GpuHelpers.TextureEntry(4, sheet.Tuft.View),
            GpuHelpers.TextureEntry(5, sheet.Shape.View),
            GpuHelpers.SamplerEntry(6, sheet.Sampler),
            GpuHelpers.BufferEntry(7, sheet.BladeBuffer, sheet.BladeBytes),
            GpuHelpers.BufferEntry(8, sheet.DrawBuffer, 2 * GrassSheetResources.DrawStride),
        ]);
        _generation = sheet.Generation;
    }

    public void Dispose() => _generate?.Dispose();
}
