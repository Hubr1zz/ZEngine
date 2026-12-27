using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Frame step Taa, between FogApply and bloom: writes <c>hdr.taa</c>, which bloom and present read. Active
/// (<see cref="TaaResources.Active"/>): the resolve (taa_resolve.wgsl) blends the fog-apply output with the history into
/// the other history texture, then the sharpen pass (taa_sharpen.wgsl, taa.sharpen) copies it into <c>hdr.taa</c>.
/// Inactive (taa.enabled = 0 or a debug view): only the sharpen pass runs with sharpen 0 on the fog-apply output, an exact
/// copy. Either way the pass is timed from its first to its last render pass (GpuTimer Taa pair always written).
/// </summary>
public sealed unsafe class TaaPass : IRenderPass
{
    public const string Output = "hdr.taa";
    public const WGPUTextureFormat OutputFormat = WGPUTextureFormat.RGBA16Float;

    private const string Motion = "gbuffer.motion";
    private const string Depth = "depth";

    private readonly SceneResources _scene;
    private readonly TaaResources _taa;
    private readonly nint[] _resolveGroups = new nint[2];
    private readonly nint[] _sharpenGroups = new nint[2];
    private WGPUShaderModuleImpl* _resolveShader;
    private WGPUShaderModuleImpl* _sharpenShader;
    private WGPUBindGroupLayoutImpl* _resolveLayout;
    private WGPUBindGroupLayoutImpl* _sharpenLayout;
    private WGPUPipelineLayoutImpl* _resolvePipelineLayout;
    private WGPUPipelineLayoutImpl* _sharpenPipelineLayout;
    private WGPURenderPipelineImpl* _resolvePipeline;
    private WGPURenderPipelineImpl* _sharpenPipeline;
    private WGPUBindGroupImpl* _copyGroup;
    private WGPUSamplerImpl* _sampler;
    private int _generation = -1;
    private int _historyGeneration = -1;

    public TaaPass(SceneResources scene, TaaResources taa)
    {
        _scene = scene;
        _taa = taa;
    }

    public string Name => "Taa";

    public IReadOnlyList<string> Reads => [FogApplyPass.Output, Depth, Motion];

    public IReadOnlyList<string> Writes => [Output];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var fragment = WGPU.WGPUShaderStage_Fragment;
        _resolveShader = gpu.CreateShader("taa_resolve.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("taa_resolve.wgsl"));
        _sharpenShader = gpu.CreateShader("taa_sharpen.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("taa_sharpen.wgsl"));
        _resolveLayout = GpuHelpers.CreateBindGroupLayout(gpu, "taa_resolve.bgl",
        [
            GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.Depth),
            GpuHelpers.TextureLayout(2, fragment, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.TextureLayout(3, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(4, fragment),
            GpuHelpers.BufferLayout(5, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(6, fragment, WGPUBufferBindingType.Uniform),
        ]);
        _sharpenLayout = GpuHelpers.CreateBindGroupLayout(gpu, "taa_sharpen.bgl",
        [
            GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.BufferLayout(1, fragment, WGPUBufferBindingType.Uniform),
        ]);
        _resolvePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "taa_resolve.layout", [(nint)_resolveLayout]);
        _sharpenPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "taa_sharpen.layout", [(nint)_sharpenLayout]);
        _resolvePipeline = GpuHelpers.CreateRenderPipeline(gpu, "taa_resolve", _resolvePipelineLayout, _resolveShader, [], [TaaResources.Format], WGPUTextureFormat.Undefined);
        _sharpenPipeline = GpuHelpers.CreateRenderPipeline(gpu, "taa_sharpen", _sharpenPipelineLayout, _sharpenShader, [], [OutputFormat], WGPUTextureFormat.Undefined);
        _sampler = GpuHelpers.CreateSampler(gpu, "taa.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var graph = context.Graph;
        if (_generation != graph.Generation)
            RebuildCopyGroup(graph);
        var output = graph.Texture(Output).View;
        if (!_taa.Active)
        {
            Draw(context, _sharpenPipeline, _copyGroup, output, "taa_copy"u8, GpuTimer.TaaBegin, GpuTimer.TaaEnd);
            return;
        }
        if (_historyGeneration != _taa.Generation)
            RebuildHistoryGroups(graph);
        var write = _taa.WriteIndex;
        Draw(context, _resolvePipeline, (WGPUBindGroupImpl*)_resolveGroups[_taa.ReadIndex], _taa.History(write)!.View, "taa_resolve"u8, GpuTimer.TaaBegin, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED);
        Draw(context, _sharpenPipeline, (WGPUBindGroupImpl*)_sharpenGroups[write], output, "taa_sharpen"u8, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, GpuTimer.TaaEnd);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private static void Draw(in PassContext context, WGPURenderPipelineImpl* pipeline, WGPUBindGroupImpl* group, WGPUTextureViewImpl* target, ReadOnlySpan<byte> label, uint timerBegin, uint timerEnd)
    {
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(timerBegin, timerEnd);
        var pass = GpuHelpers.BeginPass(context.Encoder, label, [GpuHelpers.ClearAttachment(target, default)], null, timestamps);
        WGPU.RenderPassEncoderSetPipeline(pass, pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, group, 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    /// <summary>
    /// Pass-through group: the sharpen pass reading the fog-apply output (sharpen is 0 while inactive). Rebuilt after the
    /// graph reallocated, which also invalidates the history groups (they hold graph views too).
    /// </summary>
    private void RebuildCopyGroup(RenderGraph graph)
    {
        if (_copyGroup != null)
            WGPU.BindGroupRelease(_copyGroup);
        _copyGroup = GpuHelpers.CreateBindGroup(graph.Gpu, "taa_copy.bg", _sharpenLayout, [GpuHelpers.TextureEntry(0, graph.Texture(FogApplyPass.Output).View), GpuHelpers.BufferEntry(1, _taa.UniformBuffer, (ulong)sizeof(TaaUniforms))]);
        _generation = graph.Generation;
        _historyGeneration = -1;
    }

    /// <summary>Resolve group i reads history i (writes 1 - i); sharpen group i reads history i.</summary>
    private void RebuildHistoryGroups(RenderGraph graph)
    {
        ReleaseHistoryGroups();
        var gpu = graph.Gpu;
        for (var i = 0; i < 2; i++)
        {
            var history = _taa.History(i)!;
            _resolveGroups[i] = (nint)GpuHelpers.CreateBindGroup(gpu, $"taa_resolve.bg{i}", _resolveLayout,
            [
                GpuHelpers.TextureEntry(0, graph.Texture(FogApplyPass.Output).View),
                GpuHelpers.TextureEntry(1, graph.Texture(Depth).View),
                GpuHelpers.TextureEntry(2, graph.Texture(Motion).View),
                GpuHelpers.TextureEntry(3, history.View),
                GpuHelpers.SamplerEntry(4, _sampler),
                GpuHelpers.BufferEntry(5, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
                GpuHelpers.BufferEntry(6, _taa.UniformBuffer, (ulong)sizeof(TaaUniforms)),
            ]);
            _sharpenGroups[i] = (nint)GpuHelpers.CreateBindGroup(gpu, $"taa_sharpen.bg{i}", _sharpenLayout, [GpuHelpers.TextureEntry(0, history.View), GpuHelpers.BufferEntry(1, _taa.UniformBuffer, (ulong)sizeof(TaaUniforms))]);
        }
        _historyGeneration = _taa.Generation;
    }

    private void ReleaseHistoryGroups()
    {
        for (var i = 0; i < 2; i++)
        {
            if (_resolveGroups[i] != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)_resolveGroups[i]);
            if (_sharpenGroups[i] != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)_sharpenGroups[i]);
            _resolveGroups[i] = 0;
            _sharpenGroups[i] = 0;
        }
    }

    public void Dispose()
    {
        ReleaseHistoryGroups();
        if (_copyGroup != null)
            WGPU.BindGroupRelease(_copyGroup);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_resolvePipeline != null)
            WGPU.RenderPipelineRelease(_resolvePipeline);
        if (_sharpenPipeline != null)
            WGPU.RenderPipelineRelease(_sharpenPipeline);
        if (_resolvePipelineLayout != null)
            WGPU.PipelineLayoutRelease(_resolvePipelineLayout);
        if (_sharpenPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_sharpenPipelineLayout);
        if (_resolveLayout != null)
            WGPU.BindGroupLayoutRelease(_resolveLayout);
        if (_sharpenLayout != null)
            WGPU.BindGroupLayoutRelease(_sharpenLayout);
        if (_resolveShader != null)
            WGPU.ShaderModuleRelease(_resolveShader);
        if (_sharpenShader != null)
            WGPU.ShaderModuleRelease(_sharpenShader);
        _copyGroup = null;
        _sampler = null;
        _resolvePipeline = null;
        _sharpenPipeline = null;
        _resolvePipelineLayout = null;
        _sharpenPipelineLayout = null;
        _resolveLayout = null;
        _sharpenLayout = null;
        _resolveShader = null;
        _sharpenShader = null;
    }
}
