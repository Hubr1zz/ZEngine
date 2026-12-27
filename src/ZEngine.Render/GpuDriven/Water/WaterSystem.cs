using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>WaterUniforms</c> (128 bytes) of water_common.wgsl.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterUniforms
{
    public Vector2 Origin;
    public float Cell;
    public uint Resolution;
    public float Dt;
    public float Gravity;
    public float Damping;
    public uint MoverCount;
    public float Absorb;
    public uint Material;
    public float EdgeFade;
    public uint Pad;
    public Vector4 Mover0;
    public Vector4 Mover1;
    public Vector4 Mover2;
    public Vector4 Mover3;
    /// <summary>Planar reflection: Y water.reflectivity, Z water.reflection_distort.</summary>
    public Vector4 Reflection;

    public void SetMover(int index, Vector4 mover)
    {
        switch (index)
        {
            case 0: Mover0 = mover; break;
            case 1: Mover1 = mover; break;
            case 2: Mover2 = mover; break;
            default: Mover3 = mover; break;
        }
    }
}

/// <summary>
/// GPU state of the shallow-water patch (S5, docs/S5GPU驱动.md 7): bed, depth and the four pipe outflows per cell in
/// storage buffers, the previous frame's depth (motion vectors), and the uniforms. <see cref="Prepare"/> fills the
/// uniforms from the settings and the presentation movers without allocating; <see cref="WaterSimPass"/> steps the
/// virtual-pipe model <see cref="Steps"/> times per frame, <see cref="WaterPass"/> draws the surface. Presentation only
/// (D10): nothing is read back.
/// </summary>
public sealed unsafe class WaterSystem : IDisposable
{
    private readonly GpuDevice _gpu;
    private WaterUniforms _uniforms;

    public WaterSystem(GpuDevice gpu, WaterPatch patch, int materialIndex)
    {
        _gpu = gpu;
        Patch = patch;
        var cells = patch.Resolution * patch.Resolution;
        var storage = WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc;
        BedBuffer = gpu.CreateBuffer<float>("water.bed", patch.Bed, storage);
        DepthBuffer = gpu.CreateBuffer<float>("water.depth", patch.Depth, storage);
        PrevDepthBuffer = gpu.CreateBuffer<float>("water.depth_prev", patch.Depth, storage | WGPU.WGPUBufferUsage_CopyDst);
        FluxBuffer = gpu.CreateBuffer("water.flux", (ulong)cells * 16, storage);
        UniformBuffer = gpu.CreateBuffer("water.uniforms", (ulong)sizeof(WaterUniforms), WGPU.WGPUBufferUsage_Uniform);
        CellBytes = (ulong)cells * 4;
        _uniforms = new WaterUniforms { Origin = patch.Origin, Cell = patch.CellSize, Resolution = (uint)patch.Resolution, Gravity = WaterMath.Gravity, Material = (uint)materialIndex };
    }

    public WaterPatch Patch { get; }

    public WGPUBufferImpl* BedBuffer { get; private set; }

    public WGPUBufferImpl* DepthBuffer { get; private set; }

    public WGPUBufferImpl* PrevDepthBuffer { get; private set; }

    public WGPUBufferImpl* FluxBuffer { get; private set; }

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    /// <summary>Bytes of one f32-per-cell buffer.</summary>
    public ulong CellBytes { get; }

    /// <summary>Simulation steps this frame (0 = frozen).</summary>
    public int Steps { get; private set; }

    /// <summary>False under a debug view: the surface is not drawn over the debug output.</summary>
    public bool Visible { get; private set; } = true;

    /// <summary>Surface vertices of the draw: two triangles per pair of neighbouring cell centres.</summary>
    public uint VertexCount => (uint)((Patch.Resolution - 1) * (Patch.Resolution - 1) * 6);

    /// <summary>The uniforms of the current frame (tests).</summary>
    public WaterUniforms CurrentUniforms => _uniforms;

    /// <summary>Per-frame uniforms: each of the frame's <paramref name="clockSteps"/> fixed 1/60 s steps split into water.substeps steps, damping, shading, movers.</summary>
    public void Prepare(WaterSettings settings, PresentationMovers movers, bool visible, int clockSteps = 1)
    {
        Visible = visible;
        Steps = settings.Simulate ? settings.Substeps * clockSteps : 0;
        _uniforms.Dt = RenderClock.StepSeconds / settings.Substeps;
        _uniforms.Damping = MathF.Exp(-settings.Damping * _uniforms.Dt);
        _uniforms.Absorb = settings.Absorb;
        _uniforms.EdgeFade = settings.EdgeFade;
        _uniforms.Reflection = Vector4.Zero;
        _uniforms.MoverCount = (uint)movers.Count;
        for (var i = 0; i < PresentationMovers.Max; i++)
            _uniforms.SetMover(i, i < movers.Count ? movers[i] : Vector4.Zero);
        _gpu.Write(UniformBuffer, _uniforms);
    }

    /// <summary>The planar reflection <see cref="WaterPass"/> draws first and then reads; null while water.reflection was never on.</summary>
    internal PlanarReflection? Reflection { get; set; }

    /// <summary>After <see cref="Prepare"/>: the surface shows <see cref="Reflection"/> this frame.</summary>
    internal void ShowReflection(WaterSettings settings)
    {
        _uniforms.Reflection = new Vector4(0f, settings.Reflectivity, settings.ReflectionDistort, 0f);
        _gpu.Write(UniformBuffer, _uniforms);
    }

    public void Dispose()
    {
        Release(BedBuffer);
        Release(DepthBuffer);
        Release(PrevDepthBuffer);
        Release(FluxBuffer);
        Release(UniformBuffer);
        BedBuffer = DepthBuffer = PrevDepthBuffer = FluxBuffer = UniformBuffer = null;
    }

    private static void Release(WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
    }
}
