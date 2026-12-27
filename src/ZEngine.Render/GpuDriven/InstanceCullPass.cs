using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Compute pass at the start of the frame (S5): culls every GPU-driven instance against the frustum, the draw and shadow
/// distances and the previous frame's depth pyramid, and writes the indirect arguments and visible lists the
/// instanced shadow and geometry passes draw from (instance_cull.wgsl: cull_mark, cull_offsets, cull_place). Timed as
/// span "cull". No graph resources: the buffers live in <see cref="GpuDrivenResources"/>.
/// </summary>
public sealed unsafe class InstanceCullPass(GpuDrivenResources resources) : IRenderPass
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
    private int _hizGeneration = -1;

    public string Name => "InstanceCull";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        if (!resources.Active)
            return;
        var gpu = graph.Gpu;
        if (resources.Layout.GroupCount > 65535)
            throw new InvalidOperationException($"gpu_driven: {resources.Layout.GroupCount} workgroups exceed one dispatch dimension");
        _shader = gpu.CreateShader("instance_cull.wgsl", ShaderLibrary.Load("gpu_instances.wgsl") + ShaderLibrary.Load("hiz_common.wgsl") + ShaderLibrary.Load("instance_cull.wgsl"));
        var compute = WGPU.WGPUShaderStage_Compute;
        var read = WGPUBufferBindingType.ReadOnlyStorage;
        var write = WGPUBufferBindingType.Storage;
        _markLayout = GpuHelpers.CreateBindGroupLayout(gpu, "cull_mark.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, compute, read),
            GpuHelpers.BufferLayout(2, compute, read),
            GpuHelpers.BufferLayout(3, compute, read),
            GpuHelpers.BufferLayout(4, compute, read),
            GpuHelpers.BufferLayout(5, compute, write),
            GpuHelpers.BufferLayout(6, compute, write),
            GpuHelpers.TextureLayout(11, compute, WGPUTextureSampleType.UnfilterableFloat),
        ]);
        _offsetsLayout = GpuHelpers.CreateBindGroupLayout(gpu, "cull_offsets.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(4, compute, read),
            GpuHelpers.BufferLayout(6, compute, write),
            GpuHelpers.BufferLayout(7, compute, write),
            GpuHelpers.BufferLayout(8, compute, read),
            GpuHelpers.BufferLayout(9, compute, write),
            GpuHelpers.BufferLayout(10, compute, write),
            GpuHelpers.BufferLayout(12, compute, write),
        ]);
        _placeLayout = GpuHelpers.CreateBindGroupLayout(gpu, "cull_place.bgl",
        [
            GpuHelpers.BufferLayout(3, compute, read),
            GpuHelpers.BufferLayout(4, compute, read),
            GpuHelpers.BufferLayout(5, compute, write),
            GpuHelpers.BufferLayout(6, compute, write),
            GpuHelpers.BufferLayout(7, compute, write),
            GpuHelpers.BufferLayout(8, compute, read),
            GpuHelpers.BufferLayout(10, compute, write),
        ]);
        _markPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "cull_mark.layout", [(nint)_markLayout]);
        _offsetsPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "cull_offsets.layout", [(nint)_offsetsLayout]);
        _placePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "cull_place.layout", [(nint)_placeLayout]);
        _mark = GpuHelpers.CreateComputePipeline(gpu, "cull_mark", _markPipelineLayout, _shader, "cull_mark");
        _offsets = GpuHelpers.CreateComputePipeline(gpu, "cull_offsets", _offsetsPipelineLayout, _shader, "cull_offsets");
        _place = GpuHelpers.CreateComputePipeline(gpu, "cull_place", _placePipelineLayout, _shader, "cull_place");
        _emptyHiz = new GpuTexture(gpu, "gpu_driven.hiz.empty", 1, 1, GpuDrivenResources.HizFormat, WGPU.WGPUTextureUsage_TextureBinding);

        var r = resources;
        var layout = r.Layout;
        var instances = (ulong)layout.InstanceCount;
        var groups = (ulong)layout.GroupCount;
        var draws = (ulong)layout.Draws.Length;
        _offsetsGroup = GpuHelpers.CreateBindGroup(gpu, "cull_offsets.bg", _offsetsLayout,
        [
            GpuHelpers.BufferEntry(0, r.CullBuffer, (ulong)sizeof(CullUniforms)),
            GpuHelpers.BufferEntry(4, r.SegmentBuffer, (ulong)(layout.Segments.Length * sizeof(GpuCullSegment))),
            GpuHelpers.BufferEntry(6, r.GroupCountBuffer, groups * 4),
            GpuHelpers.BufferEntry(7, r.GroupOffsetBuffer, groups * 16),
            GpuHelpers.BufferEntry(8, r.DrawInfoBuffer, draws * 16),
            GpuHelpers.BufferEntry(9, r.ArgsBuffer, draws * GpuDrivenResources.ArgsStride),
            GpuHelpers.BufferEntry(10, r.VisibleBuffer, (ulong)Math.Max(layout.VisibleCount, 1) * 4),
            GpuHelpers.BufferEntry(12, r.CountBuffer, draws * 4),
        ]);
        _placeGroup = GpuHelpers.CreateBindGroup(gpu, "cull_place.bg", _placeLayout,
        [
            GpuHelpers.BufferEntry(3, r.GroupBuffer, groups * 8),
            GpuHelpers.BufferEntry(4, r.SegmentBuffer, (ulong)(layout.Segments.Length * sizeof(GpuCullSegment))),
            GpuHelpers.BufferEntry(5, r.FlagBuffer, instances * 4),
            GpuHelpers.BufferEntry(6, r.GroupCountBuffer, groups * 4),
            GpuHelpers.BufferEntry(7, r.GroupOffsetBuffer, groups * 16),
            GpuHelpers.BufferEntry(8, r.DrawInfoBuffer, draws * 16),
            GpuHelpers.BufferEntry(10, r.VisibleBuffer, (ulong)Math.Max(layout.VisibleCount, 1) * 4),
        ]);
    }

    private void RebuildMarkGroup(GpuDevice gpu)
    {
        if (_markGroup != null)
            WGPU.BindGroupRelease(_markGroup);
        var r = resources;
        var layout = r.Layout;
        var hizView = r.Hiz != null ? r.Hiz.View : _emptyHiz!.View;
        _markGroup = GpuHelpers.CreateBindGroup(gpu, "cull_mark.bg", _markLayout,
        [
            GpuHelpers.BufferEntry(0, r.CullBuffer, (ulong)sizeof(CullUniforms)),
            GpuHelpers.BufferEntry(1, r.InstanceBuffer, r.InstanceBufferSize),
            GpuHelpers.BufferEntry(2, r.CellBuffer, (ulong)(layout.Cells.Length * sizeof(GpuCullCell))),
            GpuHelpers.BufferEntry(3, r.GroupBuffer, (ulong)layout.GroupCount * 8),
            GpuHelpers.BufferEntry(4, r.SegmentBuffer, (ulong)(layout.Segments.Length * sizeof(GpuCullSegment))),
            GpuHelpers.BufferEntry(5, r.FlagBuffer, (ulong)layout.InstanceCount * 4),
            GpuHelpers.BufferEntry(6, r.GroupCountBuffer, (ulong)layout.GroupCount * 4),
            GpuHelpers.TextureEntry(11, hizView),
        ]);
        _hizGeneration = r.HizGeneration;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!resources.Active)
            return;
        if (_hizGeneration != resources.HizGeneration)
            RebuildMarkGroup(context.Graph.Gpu);
        var groups = (uint)resources.Layout.GroupCount;
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "instance_cull"u8, resources.SpanWrites(context, GpuDrivenResources.SpanCull));
        WGPU.ComputePassEncoderSetPipeline(pass, _mark);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _markGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, 1, 1);
        WGPU.ComputePassEncoderSetPipeline(pass, _offsets);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _offsetsGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, 1, 1, 1);
        WGPU.ComputePassEncoderSetPipeline(pass, _place);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _placeGroup, 0, null);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, 1, 1);
        GpuHelpers.EndComputePass(pass);
    }

    public void Dispose()
    {
        if (_markGroup != null)
            WGPU.BindGroupRelease(_markGroup);
        if (_offsetsGroup != null)
            WGPU.BindGroupRelease(_offsetsGroup);
        if (_placeGroup != null)
            WGPU.BindGroupRelease(_placeGroup);
        _markGroup = _offsetsGroup = _placeGroup = null;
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
