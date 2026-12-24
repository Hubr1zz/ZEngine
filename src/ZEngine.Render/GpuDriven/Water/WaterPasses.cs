using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Shallow-water compute (S5, water_sim.wgsl): keeps last frame's depth for the motion vectors, then runs
/// <see cref="WaterSystem.Steps"/> virtual-pipe steps (flux, depth). Timed as span "water_sim". Skips without water.
/// </summary>
public sealed unsafe class WaterSimPass(GpuDrivenResources resources) : IRenderPass
{
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPUComputePipelineImpl* _flux;
    private WGPUComputePipelineImpl* _depth;
    private WGPUBindGroupImpl* _group;

    public string Name => "WaterSim";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        var water = resources.Water;
        if (water == null)
            return;
        var gpu = graph.Gpu;
        var compute = WGPU.WGPUShaderStage_Compute;
        _shader = gpu.CreateShader("water_sim.wgsl", ShaderLibrary.Load("water_common.wgsl") + ShaderLibrary.Load("water_sim.wgsl"));
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "water_sim.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, compute, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, compute, WGPUBufferBindingType.Storage),
            GpuHelpers.BufferLayout(3, compute, WGPUBufferBindingType.Storage),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "water_sim.layout", [(nint)_layout]);
        _flux = GpuHelpers.CreateComputePipeline(gpu, "water_flux", _pipelineLayout, _shader, "water_flux");
        _depth = GpuHelpers.CreateComputePipeline(gpu, "water_depth", _pipelineLayout, _shader, "water_depth");
        _group = GpuHelpers.CreateBindGroup(gpu, "water_sim.bg", _layout,
        [
            GpuHelpers.BufferEntry(0, water.UniformBuffer, (ulong)sizeof(WaterUniforms)),
            GpuHelpers.BufferEntry(1, water.BedBuffer, water.CellBytes),
            GpuHelpers.BufferEntry(2, water.DepthBuffer, water.CellBytes),
            GpuHelpers.BufferEntry(3, water.FluxBuffer, water.CellBytes * 4),
        ]);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var water = resources.Water;
        if (water == null)
            return;
        // Every frame, frozen or not, so a frozen surface reads as still in the motion vectors.
        WGPU.CommandEncoderCopyBufferToBuffer(context.Encoder, water.DepthBuffer, 0, water.PrevDepthBuffer, 0, water.CellBytes);
        if (water.Steps == 0)
            return;
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "water_sim"u8, resources.Spans?.Writes(GpuDrivenResources.SpanWaterSim));
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _group, 0, null);
        var groups = GpuHelpers.Groups(water.Patch.Resolution, 8);
        for (var step = 0; step < water.Steps; step++)
        {
            WGPU.ComputePassEncoderSetPipeline(pass, _flux);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, groups, 1);
            WGPU.ComputePassEncoderSetPipeline(pass, _depth);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, groups, 1);
        }
        GpuHelpers.EndComputePass(pass);
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = null;
        if (_flux != null)
            WGPU.ComputePipelineRelease(_flux);
        if (_depth != null)
            WGPU.ComputePipelineRelease(_depth);
        _flux = _depth = null;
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
/// Shallow-water surface (S5, water.wgsl), an engine render feature at <see cref="RenderStage.Forward"/> (D32): after
/// FogApply, premultiplied blend over <c>hdr.fog</c>, fogged by the water itself from the froxel volume (D35); writes depth
/// and blends its motion vector into <c>gbuffer.motion</c> by coverage, so TAA and the particles treat it as a surface.
/// Timed as span "water".
/// </summary>
public sealed unsafe class WaterPass : IRenderPass
{
    private readonly GpuDrivenResources _resources;
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly GBufferLayout _layout;
    private readonly string _motion;
    private readonly string[] _reads;
    private readonly string[] _writes;
    private SceneBindings? _bindings;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _waterLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _waterGroup;
    private int _froxelGeneration = -1;

    public WaterPass(GpuDrivenResources resources, SceneResources scene, ShadowResources shadows, FroxelResources froxels, GBufferLayout layout)
    {
        _resources = resources;
        _scene = scene;
        _shadows = shadows;
        _froxels = froxels;
        _layout = layout;
        _motion = layout.Colors.First(channel => channel.Name == "gbuffer.motion").Name;
        _reads = [.. SceneBindings.Reads, FogApplyPass.Output];
        _writes = [FogApplyPass.Output, _motion, layout.Depth.Name];
    }

    public string Name => "Water";

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => _writes;

    public void Setup(RenderGraph graph)
    {
        var water = _resources.Water;
        if (water == null)
            return;
        var gpu = graph.Gpu;
        var stages = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _shader = gpu.CreateShader("water.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + ShaderLibrary.Load("shade_fog.wgsl") + ShaderLibrary.Load("water_common.wgsl") + ShaderLibrary.Load("water.wgsl"));
        _bindings = new SceneBindings(graph, _scene, _shadows, "water");
        _waterLayout = GpuHelpers.CreateBindGroupLayout(gpu, "water.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(2, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.Texture3DLayout(5, WGPU.WGPUShaderStage_Fragment),
            GpuHelpers.SamplerLayout(6, WGPU.WGPUShaderStage_Fragment),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "water.layout", [(nint)_bindings.Layout, (nint)_waterLayout]);
        var motionFormat = _layout.Colors.First(channel => channel.Name == _motion).Format;
        _pipeline = GpuDrivenPipelines.CreateRender(gpu, "water", _pipelineLayout, _shader, [RenderStages.ColorFormat, motionFormat], new PipelineState("fs_water", _layout.Depth.Format, PremultipliedBlend: true, VertexEntry: "vs_water"));
    }

    /// <summary>The water group holds the fog volume, so it is rebuilt when the volume is replaced.</summary>
    private void RebuildWaterGroup(GpuDevice gpu, WaterSystem water)
    {
        if (_waterGroup != null)
            WGPU.BindGroupRelease(_waterGroup);
        _waterGroup = GpuHelpers.CreateBindGroup(gpu, "water.bg", _waterLayout,
        [
            GpuHelpers.BufferEntry(0, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(1, water.UniformBuffer, (ulong)sizeof(WaterUniforms)),
            GpuHelpers.BufferEntry(2, water.BedBuffer, water.CellBytes),
            GpuHelpers.BufferEntry(3, water.DepthBuffer, water.CellBytes),
            GpuHelpers.BufferEntry(4, water.PrevDepthBuffer, water.CellBytes),
            GpuHelpers.TextureEntry(5, _froxels.IntegratedView),
            GpuHelpers.SamplerEntry(6, _froxels.Sampler),
        ]);
        _froxelGeneration = _froxels.Generation;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var water = _resources.Water;
        if (water == null || !water.Visible)
            return;
        var graph = context.Graph;
        if (_froxelGeneration != _froxels.Generation || _waterGroup == null)
            RebuildWaterGroup(graph.Gpu, water);
        var depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(_layout.Depth.Name).View, depthLoadOp = WGPULoadOp.Load, depthStoreOp = WGPUStoreOp.Store };
        Span<WGPURenderPassColorAttachment> colors =
        [
            new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
            new WGPURenderPassColorAttachment { view = graph.Texture(_motion).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
        ];
        var pass = GpuHelpers.BeginPass(context.Encoder, "water"u8, colors, &depth, _resources.Spans?.Writes(GpuDrivenResources.SpanWater));
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _waterGroup, 0, null);
        WGPU.RenderPassEncoderDraw(pass, water.VertexCount, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    public void Dispose()
    {
        if (_waterGroup != null)
            WGPU.BindGroupRelease(_waterGroup);
        _waterGroup = null;
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        _pipeline = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_waterLayout != null)
            WGPU.BindGroupLayoutRelease(_waterLayout);
        _waterLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
        _bindings?.Dispose();
        _bindings = null;
    }
}
