using System.Numerics;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Cull state of one more view of the GPU-driven instances (<see cref="PlanarReflection"/>): the buffers instance_cull.wgsl
/// writes and the card and grass passes draw from. <see cref="GpuDrivenResources"/> puts them in the place of its own while
/// that view is set up and encoded. Null buffers without instances.
/// </summary>
internal sealed unsafe class InstanceViewBuffers : IDisposable
{
    public WGPUBufferImpl* Cull;
    public WGPUBufferImpl* Flags;
    public WGPUBufferImpl* GroupCounts;
    public WGPUBufferImpl* GroupOffsets;
    public WGPUBufferImpl* Args;
    public WGPUBufferImpl* Visible;
    public WGPUBufferImpl* Counts;

    /// <summary>The main view's timer while the two are exchanged: the passes of this view time themselves in their own graph.</summary>
    public GpuSpanTimer? Spans;

    public void Dispose()
    {
        Release(ref Cull);
        Release(ref Flags);
        Release(ref GroupCounts);
        Release(ref GroupOffsets);
        Release(ref Args);
        Release(ref Visible);
        Release(ref Counts);
    }

    private static void Release(ref WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
        buffer = null;
    }
}

public sealed unsafe partial class GpuDrivenResources
{
    internal InstanceViewBuffers CreateView()
    {
        var view = new InstanceViewBuffers();
        if (!Active)
            return view;
        var storage = WGPU.WGPUBufferUsage_Storage;
        view.Cull = _gpu.CreateBuffer("gpu_driven.view.cull", (ulong)sizeof(CullUniforms), WGPU.WGPUBufferUsage_Uniform);
        view.Flags = _gpu.CreateBuffer("gpu_driven.view.flags", (ulong)_layout.InstanceCount * 4, storage);
        view.GroupCounts = _gpu.CreateBuffer("gpu_driven.view.group_counts", (ulong)_layout.GroupCount * 4, storage);
        view.GroupOffsets = _gpu.CreateBuffer("gpu_driven.view.group_offsets", (ulong)_layout.GroupCount * 16, storage);
        view.Args = _gpu.CreateBuffer("gpu_driven.view.args", (ulong)_layout.Draws.Length * ArgsStride, storage | WGPU.WGPUBufferUsage_Indirect);
        view.Visible = _gpu.CreateBuffer("gpu_driven.view.visible", (ulong)Math.Max(_layout.VisibleCount, 1) * 4, storage);
        view.Counts = _gpu.CreateBuffer("gpu_driven.view.counts", (ulong)_layout.Draws.Length * 4, storage | WGPU.WGPUBufferUsage_CopySrc);
        return view;
    }

    /// <summary>Cull uniforms of an extra view (after <see cref="Prepare"/> of the frame): frustum and distances, no depth pyramid, no shadow casters.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    internal void PrepareView(InstanceViewBuffers view, Vector3 camera, Matrix4x4 viewProj)
    {
        if (!Active)
            return;
        var cull = _cull;
        cull.SetFrustum(viewProj);
        cull.Camera = camera;
        cull.HizValid = 0;
        cull.ShadowDistance = float.MinValue;
        _gpu.Write(view.Cull, cull);
    }

    /// <summary>Exchanges the per-view buffers with those of <paramref name="view"/>; call it again to put them back.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    internal void SwapView(InstanceViewBuffers view)
    {
        (Spans, view.Spans) = (view.Spans, Spans);
        var cull = CullBuffer;
        CullBuffer = view.Cull;
        view.Cull = cull;
        var flags = FlagBuffer;
        FlagBuffer = view.Flags;
        view.Flags = flags;
        var counts = GroupCountBuffer;
        GroupCountBuffer = view.GroupCounts;
        view.GroupCounts = counts;
        var offsets = GroupOffsetBuffer;
        GroupOffsetBuffer = view.GroupOffsets;
        view.GroupOffsets = offsets;
        var args = ArgsBuffer;
        ArgsBuffer = view.Args;
        view.Args = args;
        var visible = VisibleBuffer;
        VisibleBuffer = view.Visible;
        view.Visible = visible;
        var drawn = CountBuffer;
        CountBuffer = view.Counts;
        view.Counts = drawn;
    }

    /// <summary>Timestamp writes of a pass that also draws extra views: its span here in the main view, its own span in the graph of an extra one.</summary>
    internal WGPUPassTimestampWrites* SpanWrites(in PassContext context, int span, bool begin = true, bool end = true) => Spans != null ? Spans.Writes(span, begin, end) : context.SpanWrites(begin, end);
}
