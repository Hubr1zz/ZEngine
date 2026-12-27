using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Froxel volume kept across frames: grid gx x gy x gz = ceil(W / tile) x ceil(H / tile) x froxel.slices with tile =
/// <see cref="EffectiveTilePx"/> (froxel.tile_px, raised until the grid fits the texture limits), slices exponentially spaced in camera distance (<see cref="FroxelMath"/>). Two RGBA16Float scatter
/// textures ping-pong as current / history (rgb = in-scattered luminance σ_s·L of the sun, the lamps and the ambient, a = extinction σ_t) and one integrated
/// texture (rgb = per-component in-scatter sun / lamp / ambient from the camera to the end of each slice, a = transmittance;
/// where regions have palettes of their own twice as deep, with the color of the in-scatter behind). Each frame
/// <see cref="Prepare"/> decides how the inject runs: one jittered dispatch blended with the reprojected history, or
/// (history invalid: first frame, resize, grid change, froxel.near / far change, camera cut) froxel.converge_frames dispatches averaging that many
/// jitter samples exactly. Jitter is the fixed Halton(2, 3, 5) sequence (plus a permuted Halton(2, 3) disc point for the
/// soft sun shadow lookup, <see cref="RampMath.Disc"/>), so renders are deterministic.
/// </summary>
public sealed unsafe class FroxelResources : IDisposable
{
    public const WGPUTextureFormat Format = WGPUTextureFormat.RGBA16Float;

    /// <summary>Dynamic-offset slot size of <see cref="DispatchBuffer"/> (minUniformBufferOffsetAlignment).</summary>
    public const int SlotBytes = 256;

    /// <summary>Jitter period of normal frames (Halton indices 1..16).</summary>
    public const int JitterPeriod = 16;

    /// <summary>A yaw or pitch change above this many degrees between frames is a camera cut.</summary>
    public const float CutAngleDegrees = 30f;

    /// <summary>Largest grid width / height (wgpu default maxTextureDimension3D).</summary>
    public const int MaxGridDimension = 2048;

    /// <summary>Most froxels per volume (2^24; three RGBA16Float volumes = 384 MiB).</summary>
    public const long MaxFroxels = 16_777_216;

    private const ulong TextureUsage = WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_TextureBinding;

    private readonly GpuDevice _gpu;
    private readonly TextWriter? _log;
    private readonly GpuTexture?[] _scatter = new GpuTexture?[2];
    private readonly byte[] _slots = new byte[RenderSettings.MaxConvergeFrames * SlotBytes];
    private GpuTexture? _integrated;
    private GpuTexture? _placeholder;
    private bool _historyValid;
    private bool _isColored;
    private bool _isFadingIn;
    private Matrix4x4 _prevViewProj;
    private CameraPose _prevCamera;
    private uint _frameIndex;
    private int _loggedTilePx;

    public FroxelResources(GpuDevice gpu, TextWriter? log = null)
    {
        _gpu = gpu;
        _log = log;
        DispatchBuffer = gpu.CreateBuffer("froxel.dispatch", (ulong)_slots.Length, WGPU.WGPUBufferUsage_Uniform);
        Sampler = GpuHelpers.CreateSampler(gpu, "froxel.sampler"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
    }

    /// <summary>Per-dispatch <see cref="FroxelDispatch"/> slots, bound with a dynamic offset of k x <see cref="SlotBytes"/>.</summary>
    public WGPUBufferImpl* DispatchBuffer { get; private set; }

    /// <summary>Linear clamp sampler for the history and integrated volumes.</summary>
    public WGPUSamplerImpl* Sampler { get; private set; }

    public int GridX { get; private set; }

    public int GridY { get; private set; }

    public int Slices { get; private set; }

    /// <summary>Tile edge in pixels the grid was sized with (<see cref="EffectiveTilePx"/>).</summary>
    public int TilePx { get; private set; } = 8;

    /// <summary>Distance of the first slice (froxel.near) the volume was rendered with.</summary>
    public float Near { get; private set; } = 0.3f;

    /// <summary>Distance of the last slice (froxel.far, at least 1.01 x near) the volume was rendered with.</summary>
    public float Far { get; private set; } = 80f;

    /// <summary>Increments whenever the textures are replaced (bind groups that hold them must be rebuilt).</summary>
    public int Generation { get; private set; }

    /// <summary>False when fog is off this frame (the froxel passes do nothing).</summary>
    public bool Active { get; private set; }

    /// <summary>This frame averages froxel.converge_frames jittered injects (history invalid).</summary>
    public bool Converging { get; private set; }

    /// <summary>Inject dispatches this frame (1, or froxel.converge_frames while converging).</summary>
    public int Dispatches { get; private set; }

    /// <summary>Scatter texture index written last; dispatch k reads <c>Current</c> and writes 1 - <c>Current</c>, then flips.</summary>
    public int Current { get; set; }

    public GpuTexture Scatter(int index) => _scatter[index]!;

    public GpuTexture Integrated => _integrated!;

    /// <summary>
    /// The integrated volume for a bind group, or a 1x1x1 stand-in while fog has never been on (shaders check
    /// fog.enabled before sampling). Rebuild the bind group when <see cref="Generation"/> changes.
    /// </summary>
    public WGPUTextureViewImpl* IntegratedView
    {
        get
        {
            if (_integrated != null)
                return _integrated.View;
            _placeholder ??= GpuTexture.Create3D(_gpu, "froxel.placeholder", 1, 1, 1, Format, WGPU.WGPUTextureUsage_TextureBinding);
            return _placeholder.View;
        }
    }

    /// <summary>
    /// Sets up this frame: (re)allocates the volume for the target size and grid settings, detects camera cuts, writes the
    /// dispatch slots and returns the view-projection and camera position the history was rendered with (the current
    /// ones when there is no usable history).
    /// </summary>
    /// <param name="hasFog">False while the weather has no fog (<see cref="Atmosphere.HasFog"/>): nothing runs. When it comes it starts near zero, so its first frame needs no converging.</param>
    /// <param name="isColored">The regions have palettes of their own.</param>
    public (Matrix4x4 PrevViewProj, Vector3 PrevCameraPosition) Prepare(int width, int height, RenderSettings settings, CameraPose camera, Matrix4x4 viewProj, bool hasFog, bool isColored)
    {
        Active = settings.FogEnabled && hasFog;
        if (!Active)
        {
            _isFadingIn = settings.FogEnabled;
            _historyValid = false;
            return (viewProj, camera.Position);
        }
        TilePx = EffectiveTilePx(width, height, settings.FroxelTilePx, settings.FroxelSlices);
        if (TilePx != settings.FroxelTilePx && TilePx != _loggedTilePx)
            _log?.WriteLine($"froxel: tile_px {settings.FroxelTilePx} exceeds the volume limits at {width}x{height} x {settings.FroxelSlices} slices; using {TilePx}");
        _loggedTilePx = TilePx;
        var gridX = GridSize(width, TilePx);
        var gridY = GridSize(height, TilePx);
        if (gridX != GridX || gridY != GridY || settings.FroxelSlices != Slices || isColored != _isColored || _integrated == null)
            Allocate(gridX, gridY, settings.FroxelSlices, isColored);
        var near = settings.FroxelNear;
        var far = MathF.Max(settings.FroxelFar, near * 1.01f);
        if (near != Near || far != Far)
            _historyValid = false;
        Near = near;
        Far = far;
        if (_historyValid && IsCut(_prevCamera, camera, settings.FroxelCutDistance))
            _historyValid = false;

        var previous = (_prevViewProj, _prevCamera.Position);
        Converging = !_historyValid;
        if (Converging)
        {
            previous = (viewProj, camera.Position);
            Dispatches = _isFadingIn ? 1 : Math.Clamp(settings.FroxelConvergeFrames, 1, RenderSettings.MaxConvergeFrames);
            _isFadingIn = false;
            for (var k = 0; k < Dispatches; k++)
            {
                var mode = k == 0 ? FroxelDispatch.HistoryNone : FroxelDispatch.HistorySame;
                WriteSlot(k, new FroxelDispatch { Jitter = Jitter(k + 1), HistoryWeight = k / (k + 1f), HistoryMode = mode, Disc = RampMath.Disc(k + 1) });
            }
        }
        else
        {
            Dispatches = 1;
            var index = (int)(_frameIndex % JitterPeriod) + 1;
            WriteSlot(0, new FroxelDispatch { Jitter = Jitter(index), HistoryWeight = settings.FroxelTemporal, HistoryMode = FroxelDispatch.HistoryReproject, Disc = RampMath.Disc(index) });
        }
        _gpu.Write(DispatchBuffer, 0, (ReadOnlySpan<byte>)_slots.AsSpan(0, Dispatches * SlotBytes));
        _prevViewProj = viewProj;
        _prevCamera = camera;
        _historyValid = true;
        _frameIndex++;
        return previous;
    }

    /// <summary>
    /// Smallest tile edge >= <paramref name="tilePx"/> for which the grid fits: both sides at most
    /// <see cref="MaxGridDimension"/> and gx x gy x <paramref name="slices"/> at most <see cref="MaxFroxels"/>.
    /// </summary>
    public static int EffectiveTilePx(int width, int height, int tilePx, int slices)
    {
        var tile = Math.Max(tilePx, 1);
        while (GridSize(width, tile) > MaxGridDimension || GridSize(height, tile) > MaxGridDimension || (long)GridSize(width, tile) * GridSize(height, tile) * slices > MaxFroxels)
            tile++;
        return tile;
    }

    private static int GridSize(int pixels, int tile) => (pixels + tile - 1) / tile;

    /// <summary>Drops the history: the next frame converges again.</summary>
    public void InvalidateHistory() => _historyValid = false;

    /// <summary>Drops the history of a volume that is not drawn now: when it is again, it starts from one noisy frame, not from the cost of converging.</summary>
    internal void Pause()
    {
        _historyValid = false;
        _isFadingIn = true;
    }

    /// <summary>Halton(2, 3, 5) point <paramref name="index"/> (1-based) moved to [-0.5, 0.5)³.</summary>
    public static Vector3 Jitter(int index) => new(Halton(index, 2) - 0.5f, Halton(index, 3) - 0.5f, Halton(index, 5) - 0.5f);

    public static float Halton(int index, int radix)
    {
        var result = 0f;
        var fraction = 1f / radix;
        for (var i = index; i > 0; i /= radix)
        {
            result += i % radix * fraction;
            fraction /= radix;
        }
        return result;
    }

    /// <summary>Camera moved more than <paramref name="cutDistance"/> meters or turned more than 30° in yaw or pitch.</summary>
    public static bool IsCut(CameraPose previous, CameraPose current, float cutDistance)
    {
        if (Vector3.Distance(previous.Position, current.Position) > cutDistance)
            return true;
        var limit = CutAngleDegrees * Core.MathUtil.DegToRad;
        return MathF.Abs(AngleDifference(previous.Yaw, current.Yaw)) > limit || MathF.Abs(AngleDifference(previous.Pitch, current.Pitch)) > limit;
    }

    private static float AngleDifference(float a, float b)
    {
        var d = (b - a) % (2f * MathF.PI);
        if (d > MathF.PI)
            d -= 2f * MathF.PI;
        if (d < -MathF.PI)
            d += 2f * MathF.PI;
        return d;
    }

    private void WriteSlot(int slot, FroxelDispatch value)
    {
        System.Runtime.InteropServices.MemoryMarshal.Write(_slots.AsSpan(slot * SlotBytes), in value);
    }

    private void Allocate(int gridX, int gridY, int slices, bool isColored)
    {
        ReleaseTextures();
        GridX = gridX;
        GridY = gridY;
        Slices = slices;
        _isColored = isColored;
        _scatter[0] = GpuTexture.Create3D(_gpu, "froxel.scatter0", gridX, gridY, slices, Format, TextureUsage);
        _scatter[1] = GpuTexture.Create3D(_gpu, "froxel.scatter1", gridX, gridY, slices, Format, TextureUsage);
        _integrated = GpuTexture.Create3D(_gpu, "froxel.integrated", gridX, gridY, isColored ? slices * 2 : slices, Format, TextureUsage);
        Current = 0;
        _historyValid = false;
        Generation++;
    }

    private void ReleaseTextures()
    {
        _scatter[0]?.Dispose();
        _scatter[1]?.Dispose();
        _integrated?.Dispose();
        _scatter[0] = null;
        _scatter[1] = null;
        _integrated = null;
    }

    public void Dispose()
    {
        ReleaseTextures();
        _placeholder?.Dispose();
        _placeholder = null;
        if (Sampler != null)
            WGPU.SamplerRelease(Sampler);
        if (DispatchBuffer != null)
            WGPU.BufferRelease(DispatchBuffer);
        Sampler = null;
        DispatchBuffer = null;
    }
}
