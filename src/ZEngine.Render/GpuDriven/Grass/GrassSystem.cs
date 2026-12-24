using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>GrassUniforms</c> (208 bytes) of grass_common.wgsl.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GrassUniforms
{
    public Vector2 FieldMin;
    public float FieldSize;
    public float ChunkSize;
    public uint GroundWidth;
    public uint GroundHeight;
    public uint DensityWidth;
    public uint DensityHeight;
    public uint Grid;
    public float HeightMin;
    public float HeightMax;
    public float Width;
    public float Bend;
    public uint Material;
    public uint FirstInstance;
    public uint SlotCapacity;
    public uint GroupsPerSlot;
    public uint FirstCell;
    public float ThinStart;
    public float MaxDistance;
    public float FadeWidth;
    public uint Interaction;
    public Vector2 WindowOrigin;
    public Vector2 WindowPrev;
    public float Texel;
    public float Decay;
    public float Push;
    public float Flatten;
    public int ShiftX;
    public int ShiftZ;
    public uint MoverCount;
    public float Stamp;
    public uint Pad1;
    public uint Pad2;
    public Vector4 Mover0;
    public Vector4 Mover1;
    public Vector4 Mover2;
    public Vector4 Mover3;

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

/// <summary>WGSL <c>Job</c> of grass_gen.wgsl: regenerate slot <see cref="Slot"/> with chunk (cx, cz).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GrassJob
{
    public uint Slot;
    public int ChunkX;
    public int ChunkZ;
    public uint Valid;
}

/// <summary>
/// GPU grass of a field scene (S5, docs/S5GPU驱动.md 4). A ring of <see cref="GrassField.RingSize"/>² chunk slots follows
/// the camera; chunk (cx, cz) lives in slot (cx mod R, cz mod R), so moving one chunk re-generates one row of slots and
/// nothing else. Per frame <see cref="Prepare"/> (CPU, allocation-free) assigns entering chunks to their slots, writes
/// their cull cells and a job list, and fills the uniforms; grass_gen.wgsl fills the jobs' blades, grass_interact.wgsl
/// advances the displacement window around mover 0 (the player), the shared cull (<see cref="InstanceCullPass"/>) thins
/// and culls the blades into the blade.main / blade.alt draws, and grass.wgsl draws them. Presentation only (D10).
/// </summary>
public sealed unsafe class GrassSystem : IDisposable
{
    /// <summary>Displacement window texels per side.</summary>
    public const int WindowTexels = 64;

    public const WGPUTextureFormat WindowFormat = WGPUTextureFormat.RGBA16Float;

    private readonly GpuDevice _gpu;
    private readonly GrassField _field;
    private readonly InstanceLayout _layout;
    private readonly (int X, int Z)[] _slotChunks;
    private readonly bool[] _slotAssigned;
    private readonly GrassJob[] _jobs;
    private readonly GpuCullCell[] _cell = new GpuCullCell[1];
    private readonly GpuTexture[] _windows = new GpuTexture[2];
    private GrassUniforms _uniforms;
    private bool _windowStarted;

    public GrassSystem(GpuDevice gpu, GrassField field, InstanceLayout layout, int materialIndex)
    {
        _gpu = gpu;
        _field = field;
        _layout = layout;
        var slots = layout.GrassSlots;
        _slotChunks = new (int, int)[slots];
        _slotAssigned = new bool[slots];
        _jobs = new GrassJob[slots];
        var ground = field.Ground;
        var density = field.Density;
        GroundTexture = new GpuTexture(gpu, "grass.ground", ground.Width, ground.Height, WGPUTextureFormat.R32Float, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        GroundTexture.Upload(gpu, 0, 0, MemoryMarshal.AsBytes(ground.Values.AsSpan()), ground.Width, ground.Height);
        var rgba = new byte[density.Width * density.Height * 4];
        for (var i = 0; i < density.Values.Length; i++)
        {
            rgba[i * 4] = (byte)MathF.Round(Math.Clamp(density.Values[i], 0f, 1f) * 255f);
            rgba[i * 4 + 1] = (byte)MathF.Round(Math.Clamp(field.Dryness.Values[i], 0f, 1f) * 255f);
        }
        DensityTexture = new GpuTexture(gpu, "grass.density", density.Width, density.Height, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        DensityTexture.Upload(gpu, 0, 0, rgba, density.Width, density.Height);
        for (var i = 0; i < 2; i++)
            _windows[i] = new GpuTexture(gpu, $"grass.window{i}", WindowTexels, WindowTexels, WindowFormat, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc);
        UniformBuffer = gpu.CreateBuffer("grass.uniforms", (ulong)sizeof(GrassUniforms), WGPU.WGPUBufferUsage_Uniform);
        JobBuffer = gpu.CreateBuffer("grass.jobs", (ulong)(slots * sizeof(GrassJob)), WGPU.WGPUBufferUsage_Storage);
        var blades = field.Blades;
        _uniforms = new GrassUniforms
        {
            FieldMin = ground.Min,
            FieldSize = ground.Size,
            ChunkSize = GpuDrivenSettings.CellSize,
            GroundWidth = (uint)ground.Width,
            GroundHeight = (uint)ground.Height,
            DensityWidth = (uint)density.Width,
            DensityHeight = (uint)density.Height,
            Grid = (uint)blades.Grid,
            HeightMin = blades.HeightMin,
            HeightMax = blades.HeightMax,
            Width = blades.Width,
            Bend = blades.Bend,
            Material = (uint)materialIndex,
            FirstInstance = (uint)layout.GrassFirstInstance,
            SlotCapacity = (uint)layout.GrassSlotCapacity,
            GroupsPerSlot = (uint)(layout.GrassSlotCapacity / InstanceLayout.GroupSize),
            FirstCell = (uint)layout.GrassFirstCell,
        };
    }

    public GrassField Field => _field;

    public GpuTexture GroundTexture { get; }

    public GpuTexture DensityTexture { get; }

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    public WGPUBufferImpl* JobBuffer { get; private set; }

    /// <summary>Jobs written by the last <see cref="Prepare"/> (slots to generate this frame).</summary>
    public int JobCount { get; private set; }

    /// <summary>Workgroups of this frame's generation dispatch.</summary>
    public uint GenerationGroups => (uint)JobCount * _uniforms.GroupsPerSlot;

    /// <summary>Whether this frame advances the displacement window.</summary>
    public bool InteractionActive => _uniforms.Interaction != 0;

    /// <summary>Ping-pong index of the window written this frame (the other one holds the previous frame).</summary>
    public int WindowIndex { get; private set; }

    public GpuTexture Window(int index) => _windows[index];

    /// <summary>The uniforms of the current frame (tests).</summary>
    public GrassUniforms CurrentUniforms => _uniforms;

    /// <summary>Chunk held by each slot after the last <see cref="Prepare"/>, and whether it holds one (tests).</summary>
    public ReadOnlySpan<(int X, int Z)> SlotChunks => _slotChunks;

    public ReadOnlySpan<bool> SlotAssigned => _slotAssigned;

    /// <summary>
    /// Per-frame CPU work: slot assignment and cells for the ring around <paramref name="camera"/>, the generation jobs,
    /// the displacement window around mover 0 and the uniforms. Allocation-free.
    /// </summary>
    /// <param name="frameSeconds">Length of this frame: how far bent grass recovers and how far the movers push it aside.</param>
    public void Prepare(GrassSettings settings, PresentationMovers movers, WGPUBufferImpl* cellBuffer, Vector3 camera, float frameSeconds = RenderClock.StepSeconds)
    {
        var moverCount = movers.Count;
        UpdateRing(cellBuffer, camera);
        _uniforms.ThinStart = MathF.Min(settings.ThinStart, MaxDistance(settings));
        _uniforms.MaxDistance = MaxDistance(settings);
        _uniforms.FadeWidth = settings.FadeWidth;
        _uniforms.Push = settings.Push;
        _uniforms.Flatten = settings.Flatten;
        _uniforms.Decay = MathF.Exp(-frameSeconds / settings.RecoverSeconds);
        _uniforms.Stamp = frameSeconds * RenderClock.StepsPerSecond;
        _uniforms.MoverCount = (uint)moverCount;
        for (var i = 0; i < PresentationMovers.Max; i++)
            _uniforms.SetMover(i, i < moverCount ? movers[i] : Vector4.Zero);
        UpdateWindow(settings, movers);
        _gpu.Write(UniformBuffer, _uniforms);
    }

    /// <summary>Draw distance of the blades: grass.max_distance, at most the distance the resident ring always covers.</summary>
    public float MaxDistance(GrassSettings settings) => MathF.Min(settings.MaxDistance, _field.RingSize / 2 * GpuDrivenSettings.CellSize);

    private void UpdateRing(WGPUBufferImpl* cellBuffer, Vector3 camera)
    {
        var size = GpuDrivenSettings.CellSize;
        var ring = _field.RingSize;
        var half = ring / 2;
        var centerX = (int)MathF.Floor(camera.X / size);
        var centerZ = (int)MathF.Floor(camera.Z / size);
        JobCount = 0;
        for (var dz = -half; dz <= half; dz++)
        {
            for (var dx = -half; dx <= half; dx++)
            {
                var cx = centerX + dx;
                var cz = centerZ + dz;
                var slot = Mod(cz, ring) * ring + Mod(cx, ring);
                if (_slotAssigned[slot] && _slotChunks[slot] == (cx, cz))
                    continue;
                _slotAssigned[slot] = true;
                _slotChunks[slot] = (cx, cz);
                var inField = _field.ChunkInField(cx, cz);
                var first = (uint)(_layout.GrassFirstInstance + slot * _layout.GrassSlotCapacity);
                if (inField)
                {
                    var (min, max) = _field.ChunkBounds(cx, cz);
                    _cell[0] = new GpuCullCell { Min = min, Max = max, First = first, Count = (uint)_layout.GrassSlotCapacity };
                    _jobs[JobCount++] = new GrassJob { Slot = (uint)slot, ChunkX = cx, ChunkZ = cz, Valid = 1 };
                }
                else
                {
                    _cell[0] = new GpuCullCell { First = first, Count = 0 };
                }
                _gpu.Write<GpuCullCell>(cellBuffer, (ulong)((_layout.GrassFirstCell + slot) * sizeof(GpuCullCell)), _cell);
            }
        }
        if (JobCount > 0)
            _gpu.Write<GrassJob>(JobBuffer, 0, _jobs.AsSpan(0, JobCount));
    }

    private void UpdateWindow(GrassSettings settings, PresentationMovers movers)
    {
        if (!settings.Interaction || movers.Count == 0)
        {
            _uniforms.Interaction = 0;
            _windowStarted = false;
            return;
        }
        var texel = settings.InteractionExtent / WindowTexels;
        var focus = new Vector2(movers[0].X, movers[0].Z);
        var origin = new Vector2(MathF.Floor(focus.X / texel) - WindowTexels / 2, MathF.Floor(focus.Y / texel) - WindowTexels / 2) * texel;
        var previous = _uniforms.WindowOrigin;
        var shiftX = 0;
        var shiftZ = 0;
        if (_windowStarted && texel == _uniforms.Texel)
        {
            shiftX = (int)MathF.Round((origin.X - previous.X) / texel);
            shiftZ = (int)MathF.Round((origin.Y - previous.Y) / texel);
        }
        else
        {
            // No usable history (first frame, toggled, resized): an empty window that also reads as empty last frame.
            previous = origin;
            shiftX = WindowTexels;
        }
        _uniforms.Interaction = 1;
        _uniforms.Texel = texel;
        _uniforms.WindowPrev = previous;
        _uniforms.WindowOrigin = origin;
        _uniforms.ShiftX = shiftX;
        _uniforms.ShiftZ = shiftZ;
        WindowIndex ^= 1;
        _windowStarted = true;
    }

    private static int Mod(int value, int modulus) => ((value % modulus) + modulus) % modulus;

    public void Dispose()
    {
        GroundTexture.Dispose();
        DensityTexture.Dispose();
        foreach (var window in _windows)
            window.Dispose();
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        if (JobBuffer != null)
            WGPU.BufferRelease(JobBuffer);
        UniformBuffer = JobBuffer = null;
    }
}
