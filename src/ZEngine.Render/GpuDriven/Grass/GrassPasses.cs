using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Grass compute before the cull (S5): advances the displacement window (grass_interact.wgsl) and generates the blades of
/// the chunks that entered the ring this frame (grass_gen.wgsl). Timed as span "grass_sim". Skips without grass or work.
/// </summary>
public sealed unsafe class GrassSimPass(GpuDrivenResources resources) : IRenderPass
{
    private WGPUShaderModuleImpl* _interactShader;
    private WGPUShaderModuleImpl* _genShader;
    private WGPUBindGroupLayoutImpl* _interactLayout;
    private WGPUBindGroupLayoutImpl* _genLayout;
    private WGPUPipelineLayoutImpl* _interactPipelineLayout;
    private WGPUPipelineLayoutImpl* _genPipelineLayout;
    private WGPUComputePipelineImpl* _interact;
    private WGPUComputePipelineImpl* _gen;
    private WGPUBindGroupImpl* _genGroup;
    private readonly nint[] _interactGroups = new nint[2];

    public string Name => "GrassSim";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        var grass = resources.Grass;
        if (grass == null)
            return;
        var gpu = graph.Gpu;
        var compute = WGPU.WGPUShaderStage_Compute;
        var prelude = ShaderLibrary.Load("gpu_instances.wgsl") + ShaderLibrary.Load("grass_common.wgsl");
        _interactShader = gpu.CreateShader("grass_interact.wgsl", prelude + ShaderLibrary.Load("grass_interact.wgsl"));
        _genShader = gpu.CreateShader("grass_gen.wgsl", prelude + ShaderLibrary.Load("grass_gen.wgsl"));
        _interactLayout = GpuHelpers.CreateBindGroupLayout(gpu, "grass_interact.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.StorageTextureLayout(2, compute, GrassSystem.WindowFormat, WGPUTextureViewDimension._2D),
        ]);
        _genLayout = GpuHelpers.CreateBindGroupLayout(gpu, "grass_gen.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, compute, WGPUBufferBindingType.Storage),
            GpuHelpers.BufferLayout(2, compute, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureLayout(3, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.TextureLayout(4, compute, WGPUTextureSampleType.UnfilterableFloat),
        ]);
        _interactPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "grass_interact.layout", [(nint)_interactLayout]);
        _genPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "grass_gen.layout", [(nint)_genLayout]);
        _interact = GpuHelpers.CreateComputePipeline(gpu, "grass_interact", _interactPipelineLayout, _interactShader, "grass_interact");
        _gen = GpuHelpers.CreateComputePipeline(gpu, "grass_gen", _genPipelineLayout, _genShader, "grass_gen");
        var uniformSize = (ulong)sizeof(GrassUniforms);
        for (var write = 0; write < 2; write++)
        {
            _interactGroups[write] = (nint)GpuHelpers.CreateBindGroup(gpu, $"grass_interact.bg{write}", _interactLayout,
            [
                GpuHelpers.BufferEntry(0, grass.UniformBuffer, uniformSize),
                GpuHelpers.TextureEntry(1, grass.Window(write ^ 1).View),
                GpuHelpers.TextureEntry(2, grass.Window(write).View),
            ]);
        }
        _genGroup = GpuHelpers.CreateBindGroup(gpu, "grass_gen.bg", _genLayout,
        [
            GpuHelpers.BufferEntry(0, grass.UniformBuffer, uniformSize),
            GpuHelpers.BufferEntry(1, resources.InstanceBuffer, resources.InstanceBufferSize),
            GpuHelpers.BufferEntry(2, grass.JobBuffer, (ulong)(resources.Layout.GrassSlots * sizeof(GrassJob))),
            GpuHelpers.TextureEntry(3, grass.GroundTexture.View),
            GpuHelpers.TextureEntry(4, grass.DensityTexture.View),
        ]);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var grass = resources.Grass;
        if (grass == null || (!grass.InteractionActive && grass.JobCount == 0))
            return;
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "grass_sim"u8, resources.Spans?.Writes(GpuDrivenResources.SpanGrassSim));
        if (grass.InteractionActive)
        {
            WGPU.ComputePassEncoderSetPipeline(pass, _interact);
            WGPU.ComputePassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)_interactGroups[grass.WindowIndex], 0, null);
            var groups = GpuHelpers.Groups(GrassSystem.WindowTexels, 8);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, groups, 1);
        }
        if (grass.JobCount > 0)
        {
            WGPU.ComputePassEncoderSetPipeline(pass, _gen);
            WGPU.ComputePassEncoderSetBindGroup(pass, 0, _genGroup, 0, null);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, grass.GenerationGroups, 1, 1);
        }
        GpuHelpers.EndComputePass(pass);
    }

    public void Dispose()
    {
        foreach (var group in _interactGroups)
        {
            if (group != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
        }
        Array.Clear(_interactGroups);
        if (_genGroup != null)
            WGPU.BindGroupRelease(_genGroup);
        _genGroup = null;
        if (_interact != null)
            WGPU.ComputePipelineRelease(_interact);
        if (_gen != null)
            WGPU.ComputePipelineRelease(_gen);
        _interact = _gen = null;
        if (_interactPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_interactPipelineLayout);
        if (_genPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_genPipelineLayout);
        _interactPipelineLayout = _genPipelineLayout = null;
        if (_interactLayout != null)
            WGPU.BindGroupLayoutRelease(_interactLayout);
        if (_genLayout != null)
            WGPU.BindGroupLayoutRelease(_genLayout);
        _interactLayout = _genLayout = null;
        if (_interactShader != null)
            WGPU.ShaderModuleRelease(_interactShader);
        if (_genShader != null)
            WGPU.ShaderModuleRelease(_genShader);
        _interactShader = _genShader = null;
    }
}

/// <summary>
/// Grass blades into the G-buffer after the instanced cards (S5, grass.wgsl): blade.main without discard, then blade.alt
/// (the thinning fade band) with the dithered discard TAA resolves; depth Less with writes, motion vectors from the
/// previous wind time and displacement window. Timed as span "grass".
/// </summary>
public sealed unsafe class GrassPass : IRenderPass
{
    private readonly GpuDrivenResources _resources;
    private readonly GBufferLayout _layout;
    private readonly string[] _writes;
    private readonly int _mainDraw = -1;
    private readonly int _altDraw = -1;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _instanceLayout;
    private WGPUBindGroupLayoutImpl* _grassLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _mainPipeline;
    private WGPURenderPipelineImpl* _fadePipeline;
    private WGPUBindGroupImpl* _instanceGroup;
    private WGPUSamplerImpl* _sampler;
    private readonly nint[] _grassGroups = new nint[2];

    public GrassPass(GpuDrivenResources resources, GBufferLayout layout)
    {
        _resources = resources;
        _layout = layout;
        _writes = layout.GeometryColors.Append(layout.Depth).Select(channel => channel.Name).ToArray();
        var segment = resources.Layout.GrassSegment;
        if (segment < 0)
            return;
        _mainDraw = (int)resources.Layout.Segments[segment].DrawMain;
        _altDraw = (int)resources.Layout.Segments[segment].DrawAlt;
    }

    public string Name => "Grass";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => _writes;

    public void Setup(RenderGraph graph)
    {
        var grass = _resources.Grass;
        if (grass == null || _mainDraw < 0)
            return;
        var gpu = graph.Gpu;
        var scene = _resources.Scene;
        var stages = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _shader = gpu.CreateShader("grass.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("gpu_instances.wgsl") + ShaderLibrary.Load("grass_common.wgsl") + ShaderLibrary.Load("grass.wgsl"));
        _instanceLayout = GpuHelpers.CreateBindGroupLayout(gpu, "grass.instances.bgl",
        [
            GpuHelpers.BufferLayout(0, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, stages, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
        ]);
        _grassLayout = GpuHelpers.CreateBindGroupLayout(gpu, "grass.window.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, WGPU.WGPUShaderStage_Vertex, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(2, WGPU.WGPUShaderStage_Vertex, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(3, WGPU.WGPUShaderStage_Vertex),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "grass.layout", [(nint)_instanceLayout, (nint)_grassLayout]);
        var formats = _layout.GeometryColors.Select(channel => channel.Format).ToArray();
        var depth = _layout.Depth.Format;
        _mainPipeline = GpuDrivenPipelines.CreateRender(gpu, "grass.main", _pipelineLayout, _shader, formats, new PipelineState("fs_main", depth));
        _fadePipeline = GpuDrivenPipelines.CreateRender(gpu, "grass.fade", _pipelineLayout, _shader, formats, new PipelineState("fs_fade", depth));
        _sampler = GpuHelpers.CreateSampler(gpu, "grass.window"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _instanceGroup = GpuHelpers.CreateBindGroup(gpu, "grass.instances.bg", _instanceLayout,
        [
            GpuHelpers.BufferEntry(0, scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(1, _resources.InstanceBuffer, _resources.InstanceBufferSize),
            GpuHelpers.BufferEntry(2, scene.MaterialBuffer, scene.MaterialBufferSize),
            GpuHelpers.BufferEntry(3, _resources.VisibleBuffer, (ulong)Math.Max(_resources.Layout.VisibleCount, 1) * 4),
            GpuHelpers.BufferEntry(4, _resources.DrawSlotBuffer, (ulong)sizeof(GpuDrawSlot)),
        ]);
        for (var now = 0; now < 2; now++)
        {
            _grassGroups[now] = (nint)GpuHelpers.CreateBindGroup(gpu, $"grass.window.bg{now}", _grassLayout,
            [
                GpuHelpers.BufferEntry(0, grass.UniformBuffer, (ulong)sizeof(GrassUniforms)),
                GpuHelpers.TextureEntry(1, grass.Window(now).View),
                GpuHelpers.TextureEntry(2, grass.Window(now ^ 1).View),
                GpuHelpers.SamplerEntry(3, _sampler),
            ]);
        }
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var grass = _resources.Grass;
        if (grass == null || _mainDraw < 0)
            return;
        var graph = context.Graph;
        var depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(_layout.Depth.Name).View, depthLoadOp = WGPULoadOp.Load, depthStoreOp = WGPUStoreOp.Store };
        var channels = _layout.Colors;
        Span<WGPURenderPassColorAttachment> colors = stackalloc WGPURenderPassColorAttachment[channels.Count];
        var count = 0;
        for (var i = 0; i < channels.Count; i++)
        {
            if (!channels[i].WrittenByGeometry)
                continue;
            colors[count++] = new WGPURenderPassColorAttachment { view = graph.Texture(channels[i].Name).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        }
        var pass = GpuHelpers.BeginPass(context.Encoder, "grass"u8, colors[..count], &depth, _resources.SpanWrites(context, GpuDrivenResources.SpanGrass));
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _resources.IndexBuffer, WGPUIndexFormat.Uint32, 0, _resources.IndexBufferSize);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, (WGPUBindGroupImpl*)_grassGroups[grass.WindowIndex], 0, null);
        Draw(pass, _mainPipeline, _mainDraw);
        Draw(pass, _fadePipeline, _altDraw);
        GpuHelpers.EndPass(pass);
    }

    private void Draw(WGPURenderPassEncoderImpl* pass, WGPURenderPipelineImpl* pipeline, int draw)
    {
        WGPU.RenderPassEncoderSetPipeline(pass, pipeline);
        var offset = GpuDrivenResources.SlotOffset(draw);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _instanceGroup, 1, &offset);
        WGPU.RenderPassEncoderDrawIndexedIndirect(pass, _resources.ArgsBuffer, GpuDrivenResources.ArgsOffset(draw));
    }

    public void Dispose()
    {
        foreach (var group in _grassGroups)
        {
            if (group != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
        }
        Array.Clear(_grassGroups);
        if (_instanceGroup != null)
            WGPU.BindGroupRelease(_instanceGroup);
        _instanceGroup = null;
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        _sampler = null;
        if (_mainPipeline != null)
            WGPU.RenderPipelineRelease(_mainPipeline);
        if (_fadePipeline != null)
            WGPU.RenderPipelineRelease(_fadePipeline);
        _mainPipeline = _fadePipeline = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_instanceLayout != null)
            WGPU.BindGroupLayoutRelease(_instanceLayout);
        if (_grassLayout != null)
            WGPU.BindGroupLayoutRelease(_grassLayout);
        _instanceLayout = _grassLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}
