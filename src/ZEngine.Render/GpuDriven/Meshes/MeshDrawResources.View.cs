using System.Numerics;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Cull state of one more main-like view of the mesh draws (<see cref="PlanarReflection"/>): the buffers mesh_cull.wgsl and
/// the geometry pass read or write per view. Same sizes as those of <see cref="MeshDrawResources"/>, which prepares them and
/// puts them in the place of its own while that view is encoded.
/// </summary>
internal sealed unsafe class MeshViewBuffers : IDisposable
{
    public WGPUBufferImpl* Cull;
    public WGPUBufferImpl* Lod;
    public WGPUBufferImpl* Planes;
    public WGPUBufferImpl* Bits;
    public WGPUBufferImpl* Retest;
    public WGPUBufferImpl* WordOffsets;
    public WGPUBufferImpl* Args;
    public WGPUBufferImpl* Counts;
    public WGPUBufferImpl* Visible;
    public WGPUBufferImpl* ArgsRead;

    /// <summary><see cref="MeshDrawResources.Generation"/> the buffers were made for.</summary>
    public int Generation = -1;

    public void Dispose()
    {
        Release(ref Cull);
        Release(ref Lod);
        Release(ref Planes);
        Release(ref Bits);
        Release(ref Retest);
        Release(ref WordOffsets);
        Release(ref Args);
        Release(ref Counts);
        Release(ref Visible);
        Release(ref ArgsRead);
    }

    private static void Release(ref WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
        buffer = null;
    }
}

public sealed unsafe partial class MeshDrawResources
{
    /// <summary>
    /// Cull uniforms, planes and levels of detail of an extra view (after <see cref="Prepare"/> of the frame): frustum only, no
    /// depth pyramid. <paramref name="coarser"/>: how many levels coarser than in the picture models of the same size are.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    internal void PrepareView(MeshViewBuffers view, Vector3 camera, in Matrix4x4 viewProj, int coarser)
    {
        if (view.Generation != Generation)
            CreateView(view);
        Span<Vector4> planes = stackalloc Vector4[6];
        MeshCullMath.Planes(viewProj, planes);
        _gpu.Write<Vector4>(view.Planes, 0, planes);
        _gpu.Write(view.Cull, _cull with { ViewProj = viewProj, PrevViewProj = viewProj, HizValid = 0 });
        var lod = _lod with { Camera = camera };
        // Any size is below the first switches, so the finest levels are never picked.
        const float always = 1e9f;
        for (var k = 0; k < coarser; k++)
            lod.Switches = new Vector4(always, lod.Switches.X, lod.Switches.Y, 0f);
        _gpu.Write(view.Lod, lod);
    }

    /// <summary>Exchanges the per-view buffers with those of <paramref name="view"/>; call it again to put them back.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    internal void SwapView(MeshViewBuffers view)
    {
        var cull = CullBuffer;
        CullBuffer = view.Cull;
        view.Cull = cull;
        var lod = LodBuffer;
        LodBuffer = view.Lod;
        view.Lod = lod;
        var planes = PlaneBuffer;
        PlaneBuffer = view.Planes;
        view.Planes = planes;
        var bits = BitBuffer;
        BitBuffer = view.Bits;
        view.Bits = bits;
        var retest = RetestBuffer;
        RetestBuffer = view.Retest;
        view.Retest = retest;
        var offsets = WordOffsetBuffer;
        WordOffsetBuffer = view.WordOffsets;
        view.WordOffsets = offsets;
        var args = ArgsBuffer;
        ArgsBuffer = view.Args;
        view.Args = args;
        var counts = CountBuffer;
        CountBuffer = view.Counts;
        view.Counts = counts;
        var visible = VisibleBuffer;
        VisibleBuffer = view.Visible;
        view.Visible = visible;
    }

    internal void EncodeViewStats(WGPUCommandEncoderImpl* encoder, MeshViewBuffers view)
    {
        if (MainRunCount > 0)
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, view.Args, 0, view.ArgsRead, 0, (ulong)MainRunCount * ArgsStride);
    }

    /// <summary>Blocks until the arguments copied by <see cref="EncodeViewStats"/> are readable and adds up their instances and triangles per level of detail.</summary>
    internal void ReadViewStats(MeshViewBuffers view, MeshLevelStats[] levels)
    {
        Array.Clear(levels);
        if (MainRunCount == 0)
            return;
        var bytes = (nuint)(MainRunCount * ArgsStride);
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, view.ArgsRead, 0, bytes, out var message))
            throw new InvalidOperationException($"mesh view stats map failed: {message}");
        var args = (uint*)WGPU.BufferGetConstMappedRange(view.ArgsRead, 0, bytes);
        foreach (ref readonly var run in Runs)
        {
            ref var stats = ref levels[MeshLodMath.LevelOf(_flags[run.FirstSlot])];
            var instances = args[run.ArgsMain * 5 + 1];
            stats.Draws += instances;
            stats.Triangles += (long)args[run.ArgsMain * 5] / 3 * instances;
        }
        WGPU.BufferUnmap(view.ArgsRead);
    }

    private void CreateView(MeshViewBuffers view)
    {
        view.Dispose();
        var storage = WGPU.WGPUBufferUsage_Storage;
        view.Cull = _gpu.CreateBuffer("mesh.view.cull", (ulong)sizeof(MeshCullUniforms), WGPU.WGPUBufferUsage_Uniform);
        view.Lod = _gpu.CreateBuffer("mesh.view.lod", (ulong)sizeof(MeshLodUniforms), WGPU.WGPUBufferUsage_Uniform);
        view.Planes = _gpu.CreateBuffer("mesh.view.planes", PlaneBytes, storage);
        view.Bits = _gpu.CreateBuffer("mesh.view.bits", BitBytes, storage);
        view.Retest = _gpu.CreateBuffer("mesh.view.retest", RetestBytes, storage);
        view.WordOffsets = _gpu.CreateBuffer("mesh.view.word_offsets", BitBytes, storage);
        view.Args = _gpu.CreateBuffer("mesh.view.args", ArgsBytes, storage | WGPU.WGPUBufferUsage_Indirect | WGPU.WGPUBufferUsage_CopySrc);
        view.Counts = _gpu.CreateBuffer("mesh.view.counts", CountBytes, storage);
        view.Visible = _gpu.CreateBuffer("mesh.view.visible", VisibleBytes, storage | WGPU.WGPUBufferUsage_Vertex);
        view.ArgsRead = _gpu.CreateBuffer("mesh.view.args_read", ArgsBytes, WGPU.WGPUBufferUsage_MapRead);
        view.Generation = Generation;
    }
}
