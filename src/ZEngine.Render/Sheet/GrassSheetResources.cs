using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>What the grass sheet needs to know about the frame.</summary>
/// <param name="Sun">Strength of the main light now, 1 = as the look was made (sun.intensity of the atmosphere profiles).</param>
/// <param name="Sky">The same for the light of the sky (probe.sky_intensity).</param>
public readonly record struct GrassSheetFrame(Vector3 Camera, Matrix4x4 Projection, Matrix4x4 ViewProj, int Width, int Height, float Time, Vector3 ToLight, Palette Palette, RainState Weather, float Sun, float Sky);

/// <summary>
/// GPU data of the scene's grass sheet (docs/草浪.md), shared by its three passes: the field textures around the camera,
/// the blade buffer with its two indirect draws, the grid meshes of the floor and the ground, the color ramps and the
/// uniform. Works in the sheet's space (x, y, -z). <see cref="Prepare"/> runs every frame before the graph;
/// <see cref="Generation"/> changes when something was replaced and bind groups must be rebuilt.
/// </summary>
public sealed unsafe class GrassSheetResources : IDisposable
{
    // Near and far blades, DrawStride bytes each: every frame starts without instances, SheetBlades counts them.
    private static readonly uint[] _emptyDraws = [NearSegments * 6, 0, 0, 0, 0, FarSegments * 6, 0, NearSegments * 6, 0, 0];

    public const int WindSize = 256;
    /// <summary>Bytes of one <c>Blade</c> (sheet_blade.wgsl).</summary>
    public const int BladeStride = 64;
    public const int DrawStride = 20;
    public const int NearSegments = 7;
    public const int FarSegments = 3;
    /// <summary>Cell of the floor and relief meshes (m; GRID_SPACING in sheet_draw.wgsl).</summary>
    public const float GridSpacing = 0.5f;
    private const float ReliefRadius = 80f;
    // How far (m) blades may swing out of the place of their root when they are culled against the view.
    private const float CullMargin = 1f;

    private readonly GpuDevice _gpu;
    private readonly TextWriter _log;
    private readonly Vector3 _center;
    private readonly float _size;
    private readonly float _groundSize;
    private GrassSheetStep[]? _bakedLit;
    private GrassSheetStep[]? _bakedShadow;
    private float _bakedHardness;
    private Palette? _bakedPalette;
    private (GrassSheetRow Lit, GrassSheetRow Shadow, GrassSheetRow Sunlit) _bakedRows;
    private Vector3? _rowSunlit;
    private bool _loggedCapacity;

    public GrassSheetResources(GpuDevice gpu, Vector3 center, GrassSheetComponent component, TextWriter log)
    {
        _gpu = gpu;
        _log = log;
        _center = center with { Z = -center.Z };
        _size = component.Size;
        _groundSize = component.GroundSize;
        var sampled = WGPU.WGPUTextureUsage_TextureBinding;
        var storage = sampled | WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc;
        UniformBuffer = gpu.CreateBuffer("sheet.uniform", (ulong)sizeof(GrassSheetUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        DrawBuffer = gpu.CreateBuffer("sheet.draws", 2 * DrawStride, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_Indirect | WGPU.WGPUBufferUsage_CopyDst | WGPU.WGPUBufferUsage_CopySrc);
        BladeIndexBuffer = gpu.CreateBuffer<ushort>("sheet.blade_indices", BladeIndices(), WGPU.WGPUBufferUsage_Index);
        Wind = new GpuTexture(gpu, "sheet.wind", WindSize, WindSize, WGPUTextureFormat.R32Float, storage);
        Ramp = new GpuTexture(gpu, "sheet.ramp", GrassSheetRamp.Width, 2, WGPUTextureFormat.RGBA16Float, sampled | WGPU.WGPUTextureUsage_CopyDst);
        Sampler = GpuHelpers.CreateSampler(gpu, "sheet.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
    }

    /// <summary>The sheet is drawn this frame.</summary>
    public bool Active { get; private set; }

    /// <summary>Samples per pixel of the draws (sheet.msaa).</summary>
    public int Samples { get; private set; } = 1;

    public int Generation { get; private set; }

    public int Resolution { get; private set; }

    /// <summary>Grid cells per side that <c>sheet_generate.wgsl</c> looks at.</summary>
    public int CellsPerSide { get; private set; }

    public int NearCapacity { get; private set; }

    public int FarCapacity { get; private set; }

    /// <summary>The terrain is not flat, so the relief mesh is drawn.</summary>
    public bool HasRelief { get; private set; }

    public WGPUBufferImpl* UniformBuffer { get; private set; }
    public WGPUBufferImpl* DrawBuffer { get; private set; }
    public WGPUBufferImpl* BladeBuffer { get; private set; }
    public WGPUBufferImpl* BladeIndexBuffer { get; private set; }
    public WGPUBufferImpl* GridIndexBuffer { get; private set; }
    public WGPUSamplerImpl* Sampler { get; private set; }

    /// <summary>Indices of the floor at the start of <see cref="GridIndexBuffer"/>, those of the relief mesh behind them.</summary>
    public uint FloorIndexCount { get; private set; }

    public uint ReliefIndexCount { get; private set; }

    public ulong BladeBytes => (ulong)(NearCapacity + FarCapacity) * BladeStride;

    public ulong GridIndexBytes => (ulong)(FloorIndexCount + ReliefIndexCount) * sizeof(uint);

    /// <summary>The grass's answer to the wind.</summary>
    public GpuTexture Wind { get; }
    /// <summary>Height, lean and squeeze before smoothing.</summary>
    public GpuTexture State { get; private set; } = null!;
    /// <summary>Height with terrain, lean, thickness toward the sun, tone offset.</summary>
    public GpuTexture Field { get; private set; } = null!;
    public GpuTexture Tuft { get; private set; } = null!;
    public GpuTexture Shape { get; private set; } = null!;
    public GpuTexture Mask { get; private set; } = null!;
    public GpuTexture Land { get; private set; } = null!;
    public GpuTexture Ramp { get; }

    /// <summary>Takes this frame's settings and camera; <paramref name="visible"/> false = the sheet sits the frame out.</summary>
    public void Prepare(GrassSheetSettings settings, in GrassSheetFrame frame, bool visible)
    {
        Active = visible && settings.Enabled;
        if (!Active)
            return;
        var parameters = settings.Params;
        var rain = settings.Rain * frame.Weather.Rain;
        var wet = settings.Rain * frame.Weather.Surface;
        parameters.CloudCoverage = float.Lerp(parameters.CloudCoverage, settings.RainCloudCoverage, rain);
        parameters.CloudStrength = float.Lerp(parameters.CloudStrength, settings.RainCloudStrength, rain);
        parameters.BaseTone -= wet * settings.RainTone;
        Samples = settings.Msaa;
        HasRelief = parameters.TerrainHeight > 0f;
        var floorRings = Rings(MathF.Max(settings.Radius - 1f - GridSpacing, GridSpacing));
        EnsureTextures(settings.Resolution);
        EnsureBlades(parameters);
        EnsureGrids(floorRings);
        EnsureRamp(settings, frame.Palette);
        CellsPerSide = (int)MathF.Ceiling(2f * parameters.BladeRadius / parameters.BladeSpacing) + 1;

        var camera = frame.Camera with { Z = -frame.Camera.Z };
        var cameraXz = new Vector2(camera.X, camera.Z);
        var texel = 2f * settings.Radius / Resolution;
        var origin = (Floor(cameraXz / texel) - new Vector2(Resolution / 2)) * texel;
        var snapped = Floor(cameraXz / GridSpacing) * GridSpacing;
        var minCell = Floor((cameraXz - new Vector2(parameters.BladeRadius)) / parameters.BladeSpacing);
        var uniforms = new GrassSheetUniforms
        {
            ViewProj = Matrix4x4.CreateScale(1f, 1f, -1f) * frame.ViewProj,
            Camera = camera,
            GroundY = _center.Y,
            ToLight = frame.ToLight with { Z = -frame.ToLight.Z },
            Time = frame.Time,
            Bounds = new Vector4(_center.X, _center.Z, _size * 0.5f, _size * 0.5f),
            Field = new Vector4(origin, 1f / (Resolution * texel), texel),
            Sunlit = new Vector4(_rowSunlit ?? settings.Sunlit, wet * settings.RainSheen),
            Gold = new Vector4(settings.Gold, 1f - rain),
            SkyHorizon = new Vector4(settings.SkyHorizon, settings.SkyFalloff),
            SkyZenith = new Vector4(settings.SkyZenith, settings.SkySunDegrees > 0f ? MathF.Cos(settings.SkySunDegrees * Core.MathUtil.DegToRad) : 2f),
            SkyGround = new Vector4(settings.SkyGround, 1f),
            Daylight = new Vector4(frame.Sun, frame.Sky, 0f, 0f),
            Relief = new Vector4(snapped, HasRelief ? ReliefRadius : 0f, _groundSize * 0.5f),
            FloorCenter = snapped,
            CullMargin = new Vector2(MathF.Sqrt(frame.Projection.M11 * frame.Projection.M11 + 1f), MathF.Sqrt(frame.Projection.M22 * frame.Projection.M22 + 1f)) * CullMargin,
            CloudOffset = new Vector2(parameters.WindX, parameters.WindZ) * (settings.CloudSpeed * frame.Time),
            MinCellX = (int)minCell.X,
            MinCellZ = (int)minCell.Y,
            Resolution = (uint)Resolution,
            GustCount = (uint)settings.GustCount,
            NearCapacity = (uint)NearCapacity,
            FarCapacity = (uint)FarCapacity,
            PixelScale = 2f / (MathF.Abs(frame.Projection.M22) * Math.Max(frame.Height, 1)),
            DebugView = (uint)settings.Debug,
            FloorRings = (uint)floorRings,
            ReliefRings = (uint)Rings(ReliefRadius),
            Params = parameters,
        };
        GrassSheetGusts.Evaluate(cameraXz, frame.Time, settings, ref uniforms.GustShapes, ref uniforms.GustMotions);
        _gpu.Write(UniformBuffer, uniforms);
        _gpu.Write<uint>(DrawBuffer, 0, _emptyDraws);
    }

    private static Vector2 Floor(Vector2 v) => new(MathF.Floor(v.X), MathF.Floor(v.Y));

    private static int Rings(float radius) => (int)MathF.Ceiling(radius / GridSpacing);

    private void EnsureTextures(int resolution)
    {
        if (Resolution == resolution)
            return;
        ReleaseTextures();
        Resolution = resolution;
        State = FieldTexture("sheet.state", WGPUTextureFormat.RGBA32Float);
        Field = FieldTexture("sheet.field", WGPUTextureFormat.RGBA32Float);
        Tuft = FieldTexture("sheet.tuft", WGPUTextureFormat.RGBA16Float);
        Land = FieldTexture("sheet.land", WGPUTextureFormat.RGBA16Float);
        Shape = FieldTexture("sheet.shape", WGPUTextureFormat.RGBA8Unorm);
        Mask = FieldTexture("sheet.mask", WGPUTextureFormat.RGBA8Unorm);
        Generation++;
    }

    private GpuTexture FieldTexture(string label, WGPUTextureFormat format) => new(_gpu, label, Resolution, Resolution, format, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc);

    private void EnsureBlades(in GrassSheetParams parameters)
    {
        var full = parameters.BladeFullRadius;
        var spacing = parameters.BladeSpacing;
        // One blade per cell at most near the camera; beyond, the density falls with 1 / distance, so this is an average
        // plus some headroom.
        var reach = full / spacing + 1.5f;
        var near = (long)MathF.Ceiling(MathF.PI * reach * reach * 1.1f);
        var far = (long)MathF.Ceiling(2f * MathF.PI * full * (parameters.BladeRadius - full) / (spacing * spacing) * 1.1f) + 256;
        var limit = (long)(Math.Min(_gpu.MaxStorageBindingSize, _gpu.MaxBufferSize) / BladeStride);
        if (near + far > limit)
        {
            if (!_loggedCapacity)
                _log.WriteLine($"sheet: {near + far} blades do not fit the GPU buffer limit of {limit}; the farthest ones are left out (raise sheet.blade_spacing or lower sheet.blade_radius)");
            _loggedCapacity = true;
            near = Math.Min(near, limit * 3 / 4);
            far = Math.Min(far, limit - near);
        }
        if (near == NearCapacity && far == FarCapacity)
            return;
        ReleaseBuffer(BladeBuffer);
        NearCapacity = (int)near;
        FarCapacity = (int)far;
        BladeBuffer = _gpu.CreateBuffer("sheet.blades", BladeBytes, WGPU.WGPUBufferUsage_Storage);
        Generation++;
    }

    private void EnsureGrids(int floorRings)
    {
        var floorIndexCount = GridIndexCount(floorRings);
        if (floorIndexCount == FloorIndexCount)
            return;
        ReleaseBuffer(GridIndexBuffer);
        FloorIndexCount = floorIndexCount;
        ReliefIndexCount = GridIndexCount(Rings(ReliefRadius));
        var indices = new uint[FloorIndexCount + ReliefIndexCount];
        WriteGrid(indices.AsSpan(0, (int)FloorIndexCount), floorRings);
        WriteGrid(indices.AsSpan((int)FloorIndexCount), Rings(ReliefRadius));
        GridIndexBuffer = _gpu.CreateBuffer<uint>("sheet.grid_indices", indices, WGPU.WGPUBufferUsage_Index);
    }

    private static uint GridIndexCount(int rings) => (uint)(4 * rings * rings * 6);

    /// <summary>Two triangles per cell, ring by ring from the center: the near ones first, so they hide the far ones.</summary>
    internal static void WriteGrid(Span<uint> indices, int rings)
    {
        var side = 2 * rings + 1;
        var next = 0;
        for (var ring = 0; ring < rings; ring++)
        {
            for (var i = -ring - 1; i <= ring; i++)
            {
                AddCell(indices, i, -ring - 1);
                AddCell(indices, i, ring);
                if (i == -ring - 1 || i == ring)
                    continue;
                AddCell(indices, -ring - 1, i);
                AddCell(indices, ring, i);
            }
        }

        void AddCell(Span<uint> target, int x, int z)
        {
            var origin = (uint)((z + rings) * side + x + rings);
            var above = origin + (uint)side;
            target[next++] = origin;
            target[next++] = above;
            target[next++] = above + 1;
            target[next++] = origin;
            target[next++] = above + 1;
            target[next++] = origin + 1;
        }
    }

    // Vertex = row x 2 + side; the near blade's strip, then the far one's with its vertices numbered from 16 on, which is
    // how the shader knows it is a far one.
    private static ushort[] BladeIndices()
    {
        var indices = new List<ushort>();
        foreach (var (segments, first) in new[] { (NearSegments, 0), (FarSegments, 2 * NearSegments + 2) })
        {
            for (var triangle = 0; triangle < segments * 2; triangle++)
                indices.AddRange([(ushort)(first + triangle), (ushort)(first + triangle + 1), (ushort)(first + triangle + 2)]);
        }
        return [.. indices];
    }

    private void EnsureRamp(GrassSheetSettings settings, Palette palette)
    {
        var rows = (settings.LitRow, settings.ShadowRow, settings.SunlitRow);
        if (_bakedPalette == palette && _bakedRows == rows && _bakedHardness == settings.Hardness && _bakedLit != null && _bakedLit.AsSpan().SequenceEqual(settings.Lit) && _bakedShadow.AsSpan().SequenceEqual(settings.Shadow))
            return;
        Ramp.Upload(_gpu, 0, 0, GrassSheetRamp.Bake(settings, palette), GrassSheetRamp.Width, 2, 8);
        _bakedLit = settings.Lit;
        _bakedShadow = settings.Shadow;
        _bakedHardness = settings.Hardness;
        _bakedPalette = palette;
        _bakedRows = rows;
        _rowSunlit = GrassSheetRamp.RowSunlit(settings, palette);
        LogMissing("lit_row", settings.LitRow, palette);
        LogMissing("shadow_row", settings.ShadowRow, palette);
        LogMissing("sunlit_row", settings.SunlitRow, palette);
    }

    private void LogMissing(string key, GrassSheetRow row, Palette palette)
    {
        if (row.Name.Length > 0 && palette.FindRow(row.Name) == null)
            _log.WriteLine($"sheet: palette '{palette.Name}' has no row '{row.Name}' (sheet.{key}); using the sheet's own colors");
    }

    private static void ReleaseBuffer(WGPUBufferImpl* buffer)
    {
        if (buffer == null)
            return;
        WGPU.BufferDestroy(buffer);
        WGPU.BufferRelease(buffer);
    }

    private void ReleaseTextures()
    {
        State?.Dispose();
        Field?.Dispose();
        Tuft?.Dispose();
        Land?.Dispose();
        Shape?.Dispose();
        Mask?.Dispose();
    }

    public void Dispose()
    {
        ReleaseTextures();
        Wind.Dispose();
        Ramp.Dispose();
        ReleaseBuffer(UniformBuffer);
        ReleaseBuffer(DrawBuffer);
        ReleaseBuffer(BladeBuffer);
        ReleaseBuffer(BladeIndexBuffer);
        ReleaseBuffer(GridIndexBuffer);
        UniformBuffer = DrawBuffer = BladeBuffer = BladeIndexBuffer = GridIndexBuffer = null;
        if (Sampler != null)
            WGPU.SamplerRelease(Sampler);
        Sampler = null;
    }
}
