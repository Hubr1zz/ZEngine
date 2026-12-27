using System.Globalization;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Frame steps FroxelInject + FroxelIntegrate in one timed compute pass. Inject (froxel_inject.wgsl, 4x4x4 groups) lights
/// every froxel at a jittered point (medium, main light with a disc-jittered cascade shadow and soft louver cookie,
/// shadowed local lights of the cluster cell the point shows in (<see cref="ClusterResources"/>), probe ambient, two-lobe
/// phase; stored as sun / lamp / ambient luminance, the hue is applied in fog apply) and blends it with the history; it runs
/// <see cref="FroxelResources.Dispatches"/> times, ping-ponging the scatter textures. Integrate (froxel_integrate.wgsl,
/// one thread per column) accumulates in-scatter and transmittance front to back. Group 0 = the scene bindings.
/// </summary>
public sealed unsafe class FroxelPass : IRenderPass
{
    private const int InjectGroup = 4;
    private const int IntegrateGroup = 8;

    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly ClusterResources _cluster;
    private readonly float? _floor;
    private readonly nint[] _injectGroups = new nint[2];
    private readonly nint[] _integrateGroups = new nint[2];
    private SceneBindings? _bindings;
    private WGPUShaderModuleImpl* _injectShader;
    private WGPUShaderModuleImpl* _integrateShader;
    private WGPUBindGroupLayoutImpl* _injectLayout;
    private WGPUBindGroupLayoutImpl* _integrateLayout;
    private WGPUPipelineLayoutImpl* _injectPipelineLayout;
    private WGPUPipelineLayoutImpl* _integratePipelineLayout;
    private WGPUComputePipelineImpl* _injectPipeline;
    private WGPUComputePipelineImpl* _integratePipeline;
    private int _generation = -1;

    /// <param name="floor">World height below which there is no fog (planar reflection: the air under the water is not there); null = fog everywhere.</param>
    public FroxelPass(SceneResources scene, ShadowResources shadows, FroxelResources froxels, ClusterResources cluster, float? floor = null)
    {
        _floor = floor;
        _scene = scene;
        _shadows = shadows;
        _froxels = froxels;
        _cluster = cluster;
    }

    public string Name => "Froxel";

    public IReadOnlyList<string> Reads => SceneBindings.Reads;

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var common = ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl");
        _injectShader = gpu.CreateShader("froxel_inject.wgsl", common + ShaderLibrary.Load("cluster.wgsl") + ShaderLibrary.Load("shade_light.wgsl") + ShaderLibrary.Load("froxel_inject.wgsl") + FogShare(_floor));
        _integrateShader = gpu.CreateShader("froxel_integrate.wgsl", common + ShaderLibrary.Load("shade_fog.wgsl") + ShaderLibrary.Load("froxel_integrate.wgsl"));
        _bindings = new SceneBindings(graph, _scene, _shadows, "froxel");
        var compute = WGPU.WGPUShaderStage_Compute;
        _injectLayout = GpuHelpers.CreateBindGroupLayout(gpu, "froxel_inject.bgl",
        [
            GpuHelpers.Texture3DLayout(0, compute),
            GpuHelpers.SamplerLayout(1, compute),
            GpuHelpers.StorageTextureLayout(2, compute, FroxelResources.Format, WGPUTextureViewDimension._3D),
            GpuHelpers.BufferLayout(3, compute, WGPUBufferBindingType.Uniform, true),
            .. ClusterResources.LayoutEntries(4, compute),
        ]);
        _integrateLayout = GpuHelpers.CreateBindGroupLayout(gpu, "froxel_integrate.bgl",
        [
            GpuHelpers.Texture3DLayout(0, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.StorageTextureLayout(1, compute, FroxelResources.Format, WGPUTextureViewDimension._3D),
        ]);
        _injectPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "froxel_inject.layout", [(nint)_bindings.Layout, (nint)_injectLayout]);
        _integratePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "froxel_integrate.layout", [(nint)_bindings.Layout, (nint)_integrateLayout]);
        _injectPipeline = GpuHelpers.CreateComputePipeline(gpu, "froxel_inject", _injectPipelineLayout, _injectShader);
        _integratePipeline = GpuHelpers.CreateComputePipeline(gpu, "froxel_integrate", _integratePipelineLayout, _integrateShader);
    }

    /// <summary>The function froxel_inject.wgsl scales the medium with.</summary>
    private static string FogShare(float? floor)
    {
        if (floor is not { } height)
            return "fn fog_share(p: vec3f) -> f32 { return 1.0; }\n";
        return string.Create(CultureInfo.InvariantCulture, $"fn fog_share(p: vec3f) -> f32 {{ return select(0.0, 1.0, p.y > f32({height:F6})); }}\n");
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!_froxels.Active)
            return;
        var graph = context.Graph;
        if (_generation != _froxels.Generation)
            RebuildGroups(graph.Gpu);
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.FroxelBegin, GpuTimer.FroxelEnd);
        if (timestamps == null)
            timestamps = context.SpanWrites();
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "froxel"u8, timestamps);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.ComputePassEncoderSetPipeline(pass, _injectPipeline);
        var groupsX = GpuHelpers.Groups(_froxels.GridX, InjectGroup);
        var groupsY = GpuHelpers.Groups(_froxels.GridY, InjectGroup);
        var groupsZ = GpuHelpers.Groups(_froxels.Slices, InjectGroup);
        for (var k = 0; k < _froxels.Dispatches; k++)
        {
            var offset = (uint)(k * FroxelResources.SlotBytes);
            WGPU.ComputePassEncoderSetBindGroup(pass, 1, (WGPUBindGroupImpl*)_injectGroups[_froxels.Current], 1, &offset);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, groupsX, groupsY, groupsZ);
            _froxels.Current = 1 - _froxels.Current;
        }
        WGPU.ComputePassEncoderSetPipeline(pass, _integratePipeline);
        WGPU.ComputePassEncoderSetBindGroup(pass, 1, (WGPUBindGroupImpl*)_integrateGroups[_froxels.Current], 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, GpuHelpers.Groups(_froxels.GridX, IntegrateGroup), GpuHelpers.Groups(_froxels.GridY, IntegrateGroup), 1);
        GpuHelpers.EndComputePass(pass);
    }

    /// <summary>Inject group i reads scatter i (history) and writes scatter 1 - i; integrate group i reads scatter i.</summary>
    private void RebuildGroups(GpuDevice gpu)
    {
        ReleaseGroups();
        for (var i = 0; i < 2; i++)
        {
            _injectGroups[i] = (nint)GpuHelpers.CreateBindGroup(gpu, $"froxel_inject.bg{i}", _injectLayout,
            [
                GpuHelpers.TextureEntry(0, _froxels.Scatter(i).View),
                GpuHelpers.SamplerEntry(1, _froxels.Sampler),
                GpuHelpers.TextureEntry(2, _froxels.Scatter(1 - i).View),
                GpuHelpers.BufferEntry(3, _froxels.DispatchBuffer, (ulong)sizeof(FroxelDispatch)),
                .. _cluster.Entries(4),
            ]);
            _integrateGroups[i] = (nint)GpuHelpers.CreateBindGroup(gpu, $"froxel_integrate.bg{i}", _integrateLayout,
            [
                GpuHelpers.TextureEntry(0, _froxels.Scatter(i).View),
                GpuHelpers.TextureEntry(1, _froxels.Integrated.View),
            ]);
        }
        _generation = _froxels.Generation;
    }

    private void ReleaseGroups()
    {
        for (var i = 0; i < 2; i++)
        {
            if (_injectGroups[i] != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)_injectGroups[i]);
            if (_integrateGroups[i] != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)_integrateGroups[i]);
            _injectGroups[i] = 0;
            _integrateGroups[i] = 0;
        }
    }

    public void Dispose()
    {
        ReleaseGroups();
        if (_injectPipeline != null)
            WGPU.ComputePipelineRelease(_injectPipeline);
        if (_integratePipeline != null)
            WGPU.ComputePipelineRelease(_integratePipeline);
        if (_injectPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_injectPipelineLayout);
        if (_integratePipelineLayout != null)
            WGPU.PipelineLayoutRelease(_integratePipelineLayout);
        if (_injectLayout != null)
            WGPU.BindGroupLayoutRelease(_injectLayout);
        if (_integrateLayout != null)
            WGPU.BindGroupLayoutRelease(_integrateLayout);
        if (_injectShader != null)
            WGPU.ShaderModuleRelease(_injectShader);
        if (_integrateShader != null)
            WGPU.ShaderModuleRelease(_integrateShader);
        _bindings?.Dispose();
        _bindings = null;
        _injectPipeline = null;
        _integratePipeline = null;
        _injectPipelineLayout = null;
        _integratePipelineLayout = null;
        _injectLayout = null;
        _integrateLayout = null;
        _injectShader = null;
        _integrateShader = null;
    }
}
