using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Draws the GPU-driven instances into the G-buffer after <see cref="GeometryPass"/> (loads its colors and depth) with
/// indirect draws from the cull's visible lists (S5). Dressing cards (instance_card.wgsl): with
/// <c>gpu_driven.prepass = 1</c> a depth-only pass with the dithered alpha test, then the G-buffer pass with depth
/// compare Equal and no discard; with 0 one alpha-tested pass. Timed as span "cards" (both passes).
/// </summary>
public sealed unsafe class InstancedGeometryPass : IRenderPass
{
    private readonly GpuDrivenResources _resources;
    private readonly string[] _writes;
    private readonly GBufferLayout _layout;
    private readonly int[] _cardDraws;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _instanceLayout;
    private WGPUBindGroupLayoutImpl* _atlasLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _depthPipeline;
    private WGPURenderPipelineImpl* _equalPipeline;
    private WGPURenderPipelineImpl* _testedPipeline;
    private WGPUBindGroupImpl* _instanceGroup;
    private WGPUBindGroupImpl* _atlasGroup;

    public InstancedGeometryPass(GpuDrivenResources resources, GBufferLayout layout)
    {
        _resources = resources;
        _layout = layout;
        _writes = layout.GeometryColors.Append(layout.Depth).Select(channel => channel.Name).ToArray();
        var draws = new List<int>();
        foreach (var segment in resources.Layout.Segments)
        {
            if (segment.Kind != (uint)InstanceKind.Blade)
                draws.Add((int)segment.DrawMain);
        }
        _cardDraws = [.. draws];
    }

    public string Name => "InstancedGeometry";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => _writes;

    public void Setup(RenderGraph graph)
    {
        if (_cardDraws.Length == 0)
            return;
        var gpu = graph.Gpu;
        var scene = _resources.Scene;
        var stages = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _shader = gpu.CreateShader("instance_card.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("gpu_instances.wgsl") + ShaderLibrary.Load("instance_card.wgsl"));
        _instanceLayout = GpuHelpers.CreateBindGroupLayout(gpu, "instance_card.bgl",
        [
            GpuHelpers.BufferLayout(0, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, stages, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
        ]);
        _atlasLayout = GpuHelpers.CreateBindGroupLayout(gpu, "instance_card.atlas.bgl",
        [
            GpuHelpers.TextureLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(1, WGPU.WGPUShaderStage_Fragment),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "instance_card.layout", [(nint)_instanceLayout, (nint)_atlasLayout]);
        var formats = _layout.GeometryColors.Select(channel => channel.Format).ToArray();
        var depth = _layout.Depth.Format;
        _depthPipeline = GpuDrivenPipelines.CreateRender(gpu, "instance_card.depth", _pipelineLayout, _shader, [], new PipelineState("fs_depth", depth));
        _equalPipeline = GpuDrivenPipelines.CreateRender(gpu, "instance_card.gbuffer", _pipelineLayout, _shader, formats, new PipelineState("fs_gbuffer", depth, WGPUCompareFunction.Equal, false));
        _testedPipeline = GpuDrivenPipelines.CreateRender(gpu, "instance_card.tested", _pipelineLayout, _shader, formats, new PipelineState("fs_gbuffer_tested", depth));
        _instanceGroup = GpuHelpers.CreateBindGroup(gpu, "instance_card.bg", _instanceLayout,
        [
            GpuHelpers.BufferEntry(0, scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(1, _resources.InstanceBuffer, _resources.InstanceBufferSize),
            GpuHelpers.BufferEntry(2, scene.MaterialBuffer, scene.MaterialBufferSize),
            GpuHelpers.BufferEntry(3, _resources.VisibleBuffer, (ulong)Math.Max(_resources.Layout.VisibleCount, 1) * 4),
            GpuHelpers.BufferEntry(4, _resources.DrawSlotBuffer, (ulong)sizeof(GpuDrawSlot)),
        ]);
        _atlasGroup = GpuHelpers.CreateBindGroup(gpu, "instance_card.atlas.bg", _atlasLayout,
        [
            GpuHelpers.TextureEntry(0, scene.TextureView(_resources.FoliageAtlas, SceneResources.DefaultTexture.White)),
            GpuHelpers.SamplerEntry(1, scene.MaterialSampler),
        ]);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (_cardDraws.Length == 0)
            return;
        var graph = context.Graph;
        var depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(_layout.Depth.Name).View, depthLoadOp = WGPULoadOp.Load, depthStoreOp = WGPUStoreOp.Store };
        var spans = _resources.Spans;
        if (_resources.Prepass)
        {
            var prepass = GpuHelpers.BeginPass(context.Encoder, "instance_card.depth"u8, [], &depth, spans?.Writes(GpuDrivenResources.SpanCards, true, false));
            DrawCards(prepass, _depthPipeline);
            GpuHelpers.EndPass(prepass);
        }
        var channels = _layout.Colors;
        Span<WGPURenderPassColorAttachment> colors = stackalloc WGPURenderPassColorAttachment[channels.Count];
        var count = 0;
        for (var i = 0; i < channels.Count; i++)
        {
            if (!channels[i].WrittenByGeometry)
                continue;
            colors[count++] = new WGPURenderPassColorAttachment { view = graph.Texture(channels[i].Name).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        }
        var pass = GpuHelpers.BeginPass(context.Encoder, "instance_card.gbuffer"u8, colors[..count], &depth, spans?.Writes(GpuDrivenResources.SpanCards, !_resources.Prepass, true));
        DrawCards(pass, _resources.Prepass ? _equalPipeline : _testedPipeline);
        GpuHelpers.EndPass(pass);
    }

    private void DrawCards(WGPURenderPassEncoderImpl* pass, WGPURenderPipelineImpl* pipeline)
    {
        WGPU.RenderPassEncoderSetPipeline(pass, pipeline);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _resources.IndexBuffer, WGPUIndexFormat.Uint32, 0, _resources.IndexBufferSize);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _atlasGroup, 0, null);
        foreach (var draw in _cardDraws)
        {
            var offset = GpuDrivenResources.SlotOffset(draw);
            WGPU.RenderPassEncoderSetBindGroup(pass, 0, _instanceGroup, 1, &offset);
            WGPU.RenderPassEncoderDrawIndexedIndirect(pass, _resources.ArgsBuffer, GpuDrivenResources.ArgsOffset(draw));
        }
    }

    public void Dispose()
    {
        if (_instanceGroup != null)
            WGPU.BindGroupRelease(_instanceGroup);
        if (_atlasGroup != null)
            WGPU.BindGroupRelease(_atlasGroup);
        _instanceGroup = _atlasGroup = null;
        if (_depthPipeline != null)
            WGPU.RenderPipelineRelease(_depthPipeline);
        if (_equalPipeline != null)
            WGPU.RenderPipelineRelease(_equalPipeline);
        if (_testedPipeline != null)
            WGPU.RenderPipelineRelease(_testedPipeline);
        _depthPipeline = _equalPipeline = _testedPipeline = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_instanceLayout != null)
            WGPU.BindGroupLayoutRelease(_instanceLayout);
        if (_atlasLayout != null)
            WGPU.BindGroupLayoutRelease(_atlasLayout);
        _instanceLayout = _atlasLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}
