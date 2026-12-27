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
/// FogApply, premultiplied blend over <c>hdr.fog</c>, lit by the lights of each pixel's cluster cell with their shadow maps
/// (cluster.wgsl, shade_light.wgsl), fogged by the water itself from the froxel volume (D35); writes depth
/// and blends its motion vector into <c>gbuffer.motion</c> by coverage, so TAA and the particles treat it as a surface.
/// Timed as span "water".
/// </summary>
public sealed unsafe class WaterPass : IRenderPass
{
    private readonly GpuDrivenResources _resources;
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly RainResources _rain;
    private readonly ClusterResources _cluster;
    private readonly GBufferLayout _layout;
    private readonly string _motion;
    private readonly string[] _reads;
    private readonly string[] _writes;
    private SceneBindings? _bindings;
    private WGPUBindGroupLayoutImpl* _waterLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private Surface? _dry;
    private Surface? _rained;
    private Surface? _reflecting;
    private Surface? _rainedReflecting;
    private WGPUBindGroupImpl* _waterGroup;
    private int _froxelGeneration = -1;
    /// <summary>The planar reflection in the water group and its generation; null = the placeholder.</summary>
    private PlanarReflection? _reflection;
    private int _reflectionGeneration;
    private GpuTexture? _noReflection;

    public WaterPass(GpuDrivenResources resources, SceneResources scene, ShadowResources shadows, FroxelResources froxels, RainResources rain, ClusterResources cluster, GBufferLayout layout)
    {
        _cluster = cluster;
        _resources = resources;
        _scene = scene;
        _shadows = shadows;
        _froxels = froxels;
        _rain = rain;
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
        _bindings = new SceneBindings(graph, _scene, _shadows, "water");
        _noReflection = new GpuTexture(gpu, "water.no_reflection", 1, 1, LightingPass.OutputFormat, WGPU.WGPUTextureUsage_TextureBinding);
        _waterLayout = GpuHelpers.CreateBindGroupLayout(gpu, "water.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(2, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.Texture3DLayout(5, WGPU.WGPUShaderStage_Fragment),
            GpuHelpers.SamplerLayout(6, WGPU.WGPUShaderStage_Fragment),
            GpuHelpers.TextureLayout(7, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.BufferLayout(8, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureArrayLayout(9, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.UnfilterableFloat),
            .. ClusterResources.LayoutEntries(10, WGPU.WGPUShaderStage_Fragment),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "water.layout", [(nint)_bindings.Layout, (nint)_waterLayout]);
        // Also while the reflection is off or no rain can fall: made here, hot reload knows their files. The surface without them
        // runs a shader that knows nothing of them, so its picture does not change by a rounding either.
        _dry = CreateSurface(gpu, "water_sky.wgsl", false);
        _rained = CreateSurface(gpu, "water_sky.wgsl", true);
        _reflecting = CreateSurface(gpu, "water_reflection.wgsl", false);
        _rainedReflecting = CreateSurface(gpu, "water_reflection.wgsl", true);
    }

    /// <summary>Complete WGSL source; <paramref name="surroundings"/>: the file with what the surface mirrors, <paramref name="rained"/>: with the rings of the drops.</summary>
    private static string Source(string surroundings, bool rained) => $"const WATER_RAINED: bool = {(rained ? "true" : "false")};\n" + ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + ShaderLibrary.Load("cluster.wgsl") + ShaderLibrary.Load("shade_light.wgsl") + ShaderLibrary.Load("shade_fog.wgsl") + ShaderLibrary.Load("water_common.wgsl") + ShaderLibrary.Load("rain_map.wgsl") + ShaderLibrary.Load("water_rain.wgsl") + ShaderLibrary.Load("water.wgsl") + ShaderLibrary.Load(surroundings);

    private Surface CreateSurface(GpuDevice gpu, string surroundings, bool rained)
    {
        var shader = gpu.CreateShader(surroundings == "water_sky.wgsl" ? "water.wgsl" : surroundings, Source(surroundings, rained));
        var motionFormat = _layout.Colors.First(channel => channel.Name == _motion).Format;
        return new Surface(shader, GpuDrivenPipelines.CreateRender(gpu, "water", _pipelineLayout, shader, [RenderStages.ColorFormat, motionFormat], new PipelineState("fs_water", _layout.Depth.Format, PremultipliedBlend: true, VertexEntry: "vs_water")));
    }

    /// <summary>The water group holds the fog volume and the planar reflection, so it is rebuilt when one of them is replaced.</summary>
    private void RebuildWaterGroup(GpuDevice gpu, WaterSystem water, WGPUTextureViewImpl* reflection)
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
            GpuHelpers.TextureEntry(7, reflection),
            GpuHelpers.BufferEntry(8, _rain.UniformBuffer, (ulong)sizeof(RainUniforms)),
            GpuHelpers.TextureEntry(9, _rain.Texture.View),
            .. _cluster.Entries(10),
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
        var reflection = _noReflection!.View;
        var reflectionGeneration = 0;
        var surface = _rain.FallsOnWater ? _rained! : _dry!;
        var mirrored = water.Reflection is { Active: true } active ? active : null;
        if (mirrored != null)
        {
            mirrored.Execute(context.Encoder);
            reflection = mirrored.View;
            reflectionGeneration = mirrored.Generation;
            surface = _rain.FallsOnWater ? _rainedReflecting! : _reflecting!;
        }
        if (_froxelGeneration != _froxels.Generation || _reflection != mirrored || _reflectionGeneration != reflectionGeneration || _waterGroup == null)
            RebuildWaterGroup(graph.Gpu, water, reflection);
        _reflection = mirrored;
        _reflectionGeneration = reflectionGeneration;
        var depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(_layout.Depth.Name).View, depthLoadOp = WGPULoadOp.Load, depthStoreOp = WGPUStoreOp.Store };
        Span<WGPURenderPassColorAttachment> colors =
        [
            new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
            new WGPURenderPassColorAttachment { view = graph.Texture(_motion).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
        ];
        var pass = GpuHelpers.BeginPass(context.Encoder, "water"u8, colors, &depth, _resources.Spans?.Writes(GpuDrivenResources.SpanWater));
        WGPU.RenderPassEncoderSetPipeline(pass, surface.Pipeline);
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
        _dry?.Dispose();
        _rained?.Dispose();
        _reflecting?.Dispose();
        _rainedReflecting?.Dispose();
        _dry = _rained = _reflecting = _rainedReflecting = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_waterLayout != null)
            WGPU.BindGroupLayoutRelease(_waterLayout);
        _waterLayout = null;
        _bindings?.Dispose();
        _bindings = null;
        _noReflection?.Dispose();
        _noReflection = null;
    }

    /// <summary>One variant of the surface: its shader and pipeline.</summary>
    private sealed class Surface(WGPUShaderModuleImpl* shader, WGPURenderPipelineImpl* pipeline) : IDisposable
    {
        public WGPURenderPipelineImpl* Pipeline { get; } = pipeline;

        public void Dispose()
        {
            WGPU.RenderPipelineRelease(Pipeline);
            WGPU.ShaderModuleRelease(shader);
        }
    }
}
