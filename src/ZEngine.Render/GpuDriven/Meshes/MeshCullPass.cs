using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Pipelines and bind groups of mesh_cull.wgsl shared by the two phases: one bind group layout per entry point (at most 5
/// storage buffers each), groups rebuilt when <see cref="MeshDrawResources.Generation"/> or the pyramid changed.
/// </summary>
internal sealed unsafe class MeshCullKernels(MeshDrawResources meshes, GpuDrivenResources gpuDriven) : IDisposable
{
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _markLayout;
    private WGPUBindGroupLayoutImpl* _offsetsLayout;
    private WGPUBindGroupLayoutImpl* _placeLayout;
    private WGPUPipelineLayoutImpl* _markPipelineLayout;
    private WGPUPipelineLayoutImpl* _offsetsPipelineLayout;
    private WGPUPipelineLayoutImpl* _placePipelineLayout;
    private WGPUComputePipelineImpl* _mark;
    private WGPUComputePipelineImpl* _offsets;
    private WGPUComputePipelineImpl* _place;
    private WGPUBindGroupImpl* _markGroup;
    private WGPUBindGroupImpl* _offsetsGroup;
    private WGPUBindGroupImpl* _placeGroup;
    private GpuTexture? _emptyHiz;
    private int _generation = -1;
    private int _hizGeneration = -1;

    public MeshDrawResources Meshes => meshes;

    public GpuDrivenResources GpuDriven => gpuDriven;

    /// <param name="late">Second phase: mesh_late_mark, mesh_offsets_late, mesh_place_late.</param>
    public void Setup(GpuDevice gpu, bool late)
    {
        _shader = gpu.CreateShader("mesh_cull.wgsl", ShaderLibrary.Load("hiz_common.wgsl") + ShaderLibrary.Load("mesh_lod.wgsl") + ShaderLibrary.Load("mesh_cull.wgsl"));
        var compute = WGPU.WGPUShaderStage_Compute;
        var read = WGPUBufferBindingType.ReadOnlyStorage;
        var write = WGPUBufferBindingType.Storage;
        var uniform = GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform);
        if (late)
        {
            _markLayout = GpuHelpers.CreateBindGroupLayout(gpu, "mesh_late_mark.bgl",
            [
                uniform,
                GpuHelpers.BufferLayout(1, compute, read),
                GpuHelpers.BufferLayout(4, compute, write),
                GpuHelpers.BufferLayout(5, compute, write),
                GpuHelpers.TextureLayout(10, compute, WGPUTextureSampleType.UnfilterableFloat),
            ]);
        }
        else
        {
            _markLayout = GpuHelpers.CreateBindGroupLayout(gpu, "mesh_mark.bgl",
            [
                uniform,
                GpuHelpers.BufferLayout(1, compute, read),
                GpuHelpers.BufferLayout(2, compute, read),
                GpuHelpers.BufferLayout(3, compute, read),
                GpuHelpers.BufferLayout(4, compute, write),
                GpuHelpers.BufferLayout(5, compute, write),
                GpuHelpers.TextureLayout(10, compute, WGPUTextureSampleType.UnfilterableFloat),
                GpuHelpers.BufferLayout(12, compute, WGPUBufferBindingType.Uniform),
            ]);
        }
        _offsetsLayout = GpuHelpers.CreateBindGroupLayout(gpu, "mesh_offsets.bgl",
        [
            uniform,
            GpuHelpers.BufferLayout(4, compute, write),
            GpuHelpers.BufferLayout(6, compute, write),
            GpuHelpers.BufferLayout(7, compute, read),
            GpuHelpers.BufferLayout(8, compute, write),
            GpuHelpers.BufferLayout(9, compute, write),
        ]);
        _placeLayout = GpuHelpers.CreateBindGroupLayout(gpu, "mesh_place.bgl",
        [
            uniform,
            GpuHelpers.BufferLayout(4, compute, write),
            GpuHelpers.BufferLayout(6, compute, write),
            GpuHelpers.BufferLayout(11, compute, write),
        ]);
        _markPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "mesh_mark.layout", [(nint)_markLayout]);
        _offsetsPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "mesh_offsets.layout", [(nint)_offsetsLayout]);
        _placePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "mesh_place.layout", [(nint)_placeLayout]);
        _mark = GpuHelpers.CreateComputePipeline(gpu, late ? "mesh_late_mark" : "mesh_mark", _markPipelineLayout, _shader, late ? "mesh_late_mark" : "mesh_mark");
        _offsets = GpuHelpers.CreateComputePipeline(gpu, late ? "mesh_offsets_late" : "mesh_offsets", _offsetsPipelineLayout, _shader, late ? "mesh_offsets_late" : "mesh_offsets");
        _place = GpuHelpers.CreateComputePipeline(gpu, late ? "mesh_place_late" : "mesh_place", _placePipelineLayout, _shader, late ? "mesh_place_late" : "mesh_place");
        _emptyHiz = new GpuTexture(gpu, "mesh_cull.hiz.empty", 1, 1, GpuDrivenResources.HizFormat, WGPU.WGPUTextureUsage_TextureBinding);
        _lateLayout = late;
    }

    private bool _lateLayout;

    /// <summary>Encodes mark, offsets and place over <paramref name="views"/> views (dispatch y) in one compute pass.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Encode(GpuDevice gpu, WGPUCommandEncoderImpl* encoder, ReadOnlySpan<byte> label, WGPUPassTimestampWrites* timestamps, uint views)
    {
        if (_generation != meshes.Generation || _hizGeneration != gpuDriven.HizGeneration)
            RebuildGroups(gpu);
        var groups = GpuHelpers.Groups((int)meshes.Words, 64);
        var pass = GpuHelpers.BeginComputePass(encoder, label, timestamps);
        WGPU.ComputePassEncoderSetPipeline(pass, _mark);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _markGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, views, 1);
        WGPU.ComputePassEncoderSetPipeline(pass, _offsets);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _offsetsGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, 1, views, 1);
        WGPU.ComputePassEncoderSetPipeline(pass, _place);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _placeGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, views, 1);
        GpuHelpers.EndComputePass(pass);
    }

    private void RebuildGroups(GpuDevice gpu)
    {
        ReleaseGroups();
        var m = meshes;
        var hizView = gpuDriven.Hiz != null ? gpuDriven.Hiz.View : _emptyHiz!.View;
        var cull = GpuHelpers.BufferEntry(0, m.CullBuffer, (ulong)sizeof(MeshCullUniforms));
        if (_lateLayout)
        {
            _markGroup = GpuHelpers.CreateBindGroup(gpu, "mesh_late_mark.bg", _markLayout,
            [
                cull,
                GpuHelpers.BufferEntry(1, m.BoundsBuffer, m.BoundsBytes),
                GpuHelpers.BufferEntry(4, m.BitBuffer, m.BitBytes),
                GpuHelpers.BufferEntry(5, m.RetestBuffer, m.RetestBytes),
                GpuHelpers.TextureEntry(10, hizView),
            ]);
        }
        else
        {
            _markGroup = GpuHelpers.CreateBindGroup(gpu, "mesh_mark.bg", _markLayout,
            [
                cull,
                GpuHelpers.BufferEntry(1, m.BoundsBuffer, m.BoundsBytes),
                GpuHelpers.BufferEntry(2, m.FlagBuffer, m.FlagBytes),
                GpuHelpers.BufferEntry(3, m.PlaneBuffer, m.PlaneBytes),
                GpuHelpers.BufferEntry(4, m.BitBuffer, m.BitBytes),
                GpuHelpers.BufferEntry(5, m.RetestBuffer, m.RetestBytes),
                GpuHelpers.TextureEntry(10, hizView),
                GpuHelpers.BufferEntry(12, m.LodBuffer, (ulong)sizeof(MeshLodUniforms)),
            ]);
        }
        _offsetsGroup = GpuHelpers.CreateBindGroup(gpu, "mesh_offsets.bg", _offsetsLayout,
        [
            cull,
            GpuHelpers.BufferEntry(4, m.BitBuffer, m.BitBytes),
            GpuHelpers.BufferEntry(6, m.WordOffsetBuffer, m.BitBytes),
            GpuHelpers.BufferEntry(7, m.RunBuffer, m.RunBytes),
            GpuHelpers.BufferEntry(8, m.ArgsBuffer, m.ArgsBytes),
            GpuHelpers.BufferEntry(9, m.CountBuffer, m.CountBytes),
        ]);
        _placeGroup = GpuHelpers.CreateBindGroup(gpu, "mesh_place.bg", _placeLayout,
        [
            cull,
            GpuHelpers.BufferEntry(4, m.BitBuffer, m.BitBytes),
            GpuHelpers.BufferEntry(6, m.WordOffsetBuffer, m.BitBytes),
            GpuHelpers.BufferEntry(11, m.VisibleBuffer, m.VisibleBytes),
        ]);
        _generation = m.Generation;
        _hizGeneration = gpuDriven.HizGeneration;
    }

    private void ReleaseGroups()
    {
        if (_markGroup != null)
            WGPU.BindGroupRelease(_markGroup);
        if (_offsetsGroup != null)
            WGPU.BindGroupRelease(_offsetsGroup);
        if (_placeGroup != null)
            WGPU.BindGroupRelease(_placeGroup);
        _markGroup = _offsetsGroup = _placeGroup = null;
    }

    public void Dispose()
    {
        ReleaseGroups();
        if (_mark != null)
            WGPU.ComputePipelineRelease(_mark);
        if (_offsets != null)
            WGPU.ComputePipelineRelease(_offsets);
        if (_place != null)
            WGPU.ComputePipelineRelease(_place);
        _mark = _offsets = _place = null;
        if (_markPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_markPipelineLayout);
        if (_offsetsPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_offsetsPipelineLayout);
        if (_placePipelineLayout != null)
            WGPU.PipelineLayoutRelease(_placePipelineLayout);
        _markPipelineLayout = _offsetsPipelineLayout = _placePipelineLayout = null;
        if (_markLayout != null)
            WGPU.BindGroupLayoutRelease(_markLayout);
        if (_offsetsLayout != null)
            WGPU.BindGroupLayoutRelease(_offsetsLayout);
        if (_placeLayout != null)
            WGPU.BindGroupLayoutRelease(_placeLayout);
        _markLayout = _offsetsLayout = _placeLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
        _emptyHiz?.Dispose();
        _emptyHiz = null;
    }
}

/// <summary>
/// First phase of the mesh cull (mesh_cull.wgsl), at the start of the frame next to S5's <see cref="InstanceCullPass"/>
/// and before Shadow: the main view against its frustum and the previous frame's depth pyramid, every shadow view
/// against its own frustum; writes the visible lists and indirect arguments the shadow and geometry passes draw from.
/// Timed as span "mesh_cull". Skipped while there are no runs.
/// </summary>
public sealed unsafe class MeshCullPass(MeshDrawResources meshes, GpuDrivenResources gpuDriven) : IRenderPass
{
    private readonly MeshCullKernels _kernels = new(meshes, gpuDriven);

    public string Name => "MeshCull";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph) => _kernels.Setup(graph.Gpu, late: false);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (meshes.MainRunCount == 0)
            return;
        _kernels.Encode(context.Graph.Gpu, context.Encoder, "mesh_cull"u8, gpuDriven.Spans?.Writes(GpuDrivenResources.SpanMeshCull), (uint)meshes.CullViewCount);
    }

    public void Dispose() => _kernels.Dispose();
}

/// <summary>
/// Second phase of the mesh cull, after HiZ: the main-view slots the first phase rejected only by the old pyramid are
/// tested against this frame's pyramid and view-projection; those that pass go to the second-phase visible list and
/// arguments that <see cref="GeometryLatePass"/> draws. Timed as span "mesh_late". Skipped when the first phase tested no
/// occlusion.
/// </summary>
public sealed unsafe class MeshLateCullPass(MeshDrawResources meshes, GpuDrivenResources gpuDriven, GBufferLayout layout) : IRenderPass
{
    private readonly MeshCullKernels _kernels = new(meshes, gpuDriven);
    private readonly string[] _reads = [layout.Depth.Name];

    public string Name => "MeshLateCull";

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph) => _kernels.Setup(graph.Gpu, late: true);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!meshes.LateActive)
            return;
        _kernels.Encode(context.Graph.Gpu, context.Encoder, "mesh_late"u8, gpuDriven.Spans?.Writes(GpuDrivenResources.SpanMeshLate), 1);
    }

    public void Dispose() => _kernels.Dispose();
}
