using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Resident GPU state of the GPU-driven instance path (S5, docs/S5GPU驱动.md): the <see cref="InstanceLayout"/> buffers
/// (instances, cells, workgroups, segments, draws), the cull's scratch (flags, workgroup counts and offsets), the
/// indirect arguments and visible lists, the draw slots, the index templates, and the depth pyramid of the previous
/// frame. <see cref="Prepare"/> fills the per-frame uniforms on the CPU without allocating; nothing is read back except
/// the optional bench statistics (<see cref="CollectStats"/>), which never feed the simulation (D10).
/// </summary>
public sealed unsafe partial class GpuDrivenResources : IDisposable
{
    /// <summary>Span names of <see cref="Spans"/>, in index order.</summary>
    public static readonly string[] SpanNames = ["cull", "cards", "hiz", "grass_sim", "grass", "water_sim", "water", "mesh_cull", "mesh_late"];

    public const int SpanCull = 0;
    public const int SpanCards = 1;
    public const int SpanHiz = 2;
    public const int SpanGrassSim = 3;
    public const int SpanGrass = 4;
    public const int SpanWaterSim = 5;
    public const int SpanWater = 6;
    public const int SpanMeshCull = 7;
    public const int SpanMeshLate = 8;

    /// <summary>Bytes per draw in <see cref="ArgsBuffer"/>: DrawIndexedIndirect (batch indices, batches, first index, base vertex 0, first instance 0).</summary>
    public const int ArgsStride = 20;

    public const WGPUTextureFormat HizFormat = WGPUTextureFormat.R32Float;

    private readonly GpuDevice _gpu;
    private readonly InstanceLayout _layout;
    private readonly GpuCullSegment[] _segments;
    private readonly int[] _visibleCounts;
    private readonly float _maxMaterialWind;
    private GpuTexture? _hiz;
    private nint[] _hizViews = [];
    private bool _hizBuilt;
    private int _hizWidth;
    private int _hizHeight;
    private Matrix4x4 _prevViewProj;
    private Vector3 _prevCamera;
    private CullUniforms _cull;

    public GpuDrivenResources(GpuDevice gpu, SceneResources scene)
    {
        _gpu = gpu;
        Scene = scene;
        var source = scene.Scene;
        var grass = source.Grass;
        var grassMaterial = grass == null ? -1 : source.Materials.FindIndex(material => material.Name == FieldScene.GrassMaterial);
        if (grass != null && grassMaterial < 0)
            throw new InvalidOperationException($"grass needs material '{FieldScene.GrassMaterial}'");
        _layout = grass == null ? InstanceLayout.Build(source.DrawInstances, GpuDrivenSettings.CellSize, room: source.DressingRoom) : InstanceLayout.Build(source.DrawInstances, GpuDrivenSettings.CellSize, grass.RingSize * grass.RingSize, grass.SlotCapacity);
        _segments = (GpuCullSegment[])_layout.Segments.Clone();
        _visibleCounts = new int[_layout.Draws.Length];
        foreach (var instance in source.DrawInstances)
            _maxMaterialWind = MathF.Max(_maxMaterialWind, source.Materials[instance.Material].Wind);
        if (grassMaterial >= 0)
            _maxMaterialWind = MathF.Max(_maxMaterialWind, source.Materials[grassMaterial].Wind);
        foreach (var instance in source.DrawInstances)
        {
            if (FoliageAtlas < 0)
                FoliageAtlas = source.Materials[instance.Material].BaseColorTexture;
        }
        if (source.DressingRoom != null)
        {
            // Which cards come is not known yet: all materials they can have.
            foreach (var material in source.Materials.Where(material => material.Foliage && material.BaseColorTexture >= 0))
            {
                _maxMaterialWind = MathF.Max(_maxMaterialWind, material.Wind);
                FoliageAtlas = material.BaseColorTexture;
            }
        }
        if (source.Water != null)
            Water = new WaterSystem(gpu, source.Water, source.Materials.FindIndex(material => material.Name == FieldScene.WaterMaterial));
        HizEnabled = !_layout.IsEmpty || source.Streamed != null || source.Instances.Exists(instance => !source.Materials[instance.MaterialIndex].Foliage);
        if (_layout.IsEmpty)
            return;
        var storage = WGPU.WGPUBufferUsage_Storage;
        // CopySrc on the instances and cells: tests read back the GPU-generated grass and its cells.
        InstanceBufferSize = (ulong)_layout.InstanceCount * (ulong)sizeof(GpuDrawInstance);
        InstanceBuffer = gpu.CreateBuffer("gpu_driven.instances", InstanceBufferSize, storage | WGPU.WGPUBufferUsage_CopySrc);
        gpu.Write<GpuDrawInstance>(InstanceBuffer, 0, _layout.Instances);
        CellBuffer = gpu.CreateBuffer<GpuCullCell>("gpu_driven.cells", _layout.Cells, storage | WGPU.WGPUBufferUsage_CopySrc);
        GroupBuffer = gpu.CreateBuffer<uint>("gpu_driven.groups", _layout.Groups, storage);
        SegmentBuffer = gpu.CreateBuffer<GpuCullSegment>("gpu_driven.segments", _segments, storage);
        DrawInfoBuffer = gpu.CreateBuffer<GpuDrawInfo>("gpu_driven.draw_infos", _layout.Draws, storage);
        FlagBuffer = gpu.CreateBuffer("gpu_driven.flags", (ulong)_layout.InstanceCount * 4, storage);
        GroupCountBuffer = gpu.CreateBuffer("gpu_driven.group_counts", (ulong)_layout.GroupCount * 4, storage);
        GroupOffsetBuffer = gpu.CreateBuffer("gpu_driven.group_offsets", (ulong)_layout.GroupCount * 16, storage);
        ArgsBuffer = gpu.CreateBuffer("gpu_driven.args", (ulong)_layout.Draws.Length * ArgsStride, storage | WGPU.WGPUBufferUsage_Indirect | WGPU.WGPUBufferUsage_CopySrc);
        VisibleBuffer = gpu.CreateBuffer("gpu_driven.visible", (ulong)Math.Max(_layout.VisibleCount, 1) * 4, storage | WGPU.WGPUBufferUsage_CopySrc);
        CullBuffer = gpu.CreateBuffer("gpu_driven.cull", (ulong)sizeof(CullUniforms), WGPU.WGPUBufferUsage_Uniform);
        CountBuffer = gpu.CreateBuffer("gpu_driven.counts", (ulong)_layout.Draws.Length * 4, storage | WGPU.WGPUBufferUsage_CopySrc);
        StatsBuffer = gpu.CreateBuffer("gpu_driven.stats", (ulong)_layout.Draws.Length * 4, WGPU.WGPUBufferUsage_MapRead);
        var (indices, _) = InstanceTemplates.BuildIndices();
        IndexBuffer = gpu.CreateBuffer<uint>("gpu_driven.templates", indices, WGPU.WGPUBufferUsage_Index);
        IndexBufferSize = (ulong)indices.Length * 4;
        var slots = new byte[_layout.Draws.Length * GpuDrawSlot.Stride];
        for (var d = 0; d < _layout.Draws.Length; d++)
        {
            var slot = new GpuDrawSlot { VisibleBase = _layout.Draws[d].VisibleBase, Kind = (uint)_layout.DrawKinds[d], Segments = (uint)InstanceTemplates.Segments(_layout.DrawKinds[d]) };
            System.Runtime.InteropServices.MemoryMarshal.Write(slots.AsSpan(d * GpuDrawSlot.Stride), in slot);
        }
        DrawSlotBuffer = gpu.CreateBuffer<byte>("gpu_driven.draw_slots", slots, WGPU.WGPUBufferUsage_Uniform);
        if (grass != null)
            Grass = new GrassSystem(gpu, grass, _layout, grassMaterial);
    }

    public SceneResources Scene { get; }

    public InstanceLayout Layout => _layout;

    /// <summary>GPU grass of a field scene, or null.</summary>
    public GrassSystem? Grass { get; }

    /// <summary>Shallow-water patch of a field scene, or null (independent of <see cref="Active"/>).</summary>
    public WaterSystem? Water { get; }

    /// <summary>Presentation movers of the frame (grass and water disturbance).</summary>
    public PresentationMovers Movers { get; } = new();

    /// <summary>False when the scene has no GPU-driven instances: every instanced pass skips.</summary>
    public bool Active => !_layout.IsEmpty;

    /// <summary>
    /// Whether the depth pyramid is built: the scene has GPU-driven instances (<see cref="Active"/>) or mesh instances
    /// (their two-phase occlusion, <see cref="MeshDrawResources"/>), or is a streamed world.
    /// </summary>
    public bool HizEnabled { get; }

    /// <summary>Whether the pyramid of the previous frame can be tested this frame: built, same size, camera moved less than gpu_driven.hiz_reset_distance (set by <see cref="Prepare"/>).</summary>
    public bool HizHistoryValid { get; private set; }

    /// <summary>The view-projection the pyramid of the previous frame was rendered with (set by <see cref="Prepare"/>).</summary>
    public Matrix4x4 HizViewProj { get; private set; }

    /// <summary>Scene texture index of the dressing atlas the cards sample, or -1.</summary>
    public int FoliageAtlas { get; } = -1;

    /// <summary>Per-span GPU times when timing is on (<see cref="SpanNames"/>), else null.</summary>
    public GpuSpanTimer? Spans { get; private set; }

    /// <summary>When true, every frame copies the indirect arguments for <see cref="VisibleCounts"/> (bench only).</summary>
    public bool CollectStats { get; set; }

    /// <summary>Instances drawn per draw (<see cref="InstanceLayout.DrawNames"/>) in the last frame with stats.</summary>
    public ReadOnlySpan<int> VisibleCounts => _visibleCounts;

    /// <summary>Whether the cull of the current frame tests occlusion (set by <see cref="Prepare"/>).</summary>
    public bool OcclusionActive { get; private set; }

    /// <summary>Card G-buffer path of the current frame: prepass + Equal, or single alpha-tested pass.</summary>
    public bool Prepass { get; private set; } = true;

    public WGPUBufferImpl* InstanceBuffer { get; private set; }

    public ulong InstanceBufferSize { get; }

    public WGPUBufferImpl* CellBuffer { get; private set; }

    public WGPUBufferImpl* GroupBuffer { get; private set; }

    public WGPUBufferImpl* SegmentBuffer { get; private set; }

    public WGPUBufferImpl* DrawInfoBuffer { get; private set; }

    public WGPUBufferImpl* FlagBuffer { get; private set; }

    public WGPUBufferImpl* GroupCountBuffer { get; private set; }

    public WGPUBufferImpl* GroupOffsetBuffer { get; private set; }

    public WGPUBufferImpl* ArgsBuffer { get; private set; }

    public WGPUBufferImpl* VisibleBuffer { get; private set; }

    public WGPUBufferImpl* CullBuffer { get; private set; }

    public WGPUBufferImpl* DrawSlotBuffer { get; private set; }

    /// <summary>Batch index templates (<see cref="InstanceTemplates.BuildIndices"/>).</summary>
    public WGPUBufferImpl* IndexBuffer { get; private set; }

    public ulong IndexBufferSize { get; }

    /// <summary>Exact visible count per draw (u32), written by the cull for stats and tests; the draws use <see cref="ArgsBuffer"/>.</summary>
    public WGPUBufferImpl* CountBuffer { get; private set; }

    private WGPUBufferImpl* StatsBuffer { get; set; }

    /// <summary>Depth pyramid (all mips), or null before the first <see cref="Prepare"/>.</summary>
    public GpuTexture? Hiz => _hiz;

    /// <summary>Levels of the pyramid (<see cref="HizLevels.LevelCount"/> of the depth size).</summary>
    public int HizLevelCount { get; private set; }

    /// <summary>Full-resolution depth size the pyramid is built from.</summary>
    public (int Width, int Height) HizDepthSize => (_hizWidth, _hizHeight);

    /// <summary>Incremented when the pyramid is reallocated (bind groups that sample it rebuild).</summary>
    public int HizGeneration { get; private set; }

    public WGPUTextureViewImpl* HizLevelView(int level) => (WGPUTextureViewImpl*)_hizViews[level];

    /// <summary>Byte offset of draw <paramref name="draw"/>'s indirect arguments.</summary>
    public static ulong ArgsOffset(int draw) => (ulong)draw * ArgsStride;

    /// <summary>Byte offset of draw <paramref name="draw"/>'s slot uniform.</summary>
    public static uint SlotOffset(int draw) => (uint)(draw * GpuDrawSlot.Stride);

    /// <summary>Starts span timing (null-safe when the device has no timestamps).</summary>
    public void EnableTiming()
    {
        if (!_gpu.HasTimestamps || Spans != null)
            return;
        Spans = new GpuSpanTimer(_gpu, SpanNames);
    }

    /// <summary>(Re)allocates the pyramid for a <paramref name="width"/> x <paramref name="height"/> depth image.</summary>
    private void EnsureHiz(int width, int height)
    {
        if (_hiz != null && _hizWidth == width && _hizHeight == height)
            return;
        ReleaseHiz();
        var levels = HizLevels.LevelCount(width, height);
        // Mips are floor-sized, the levels ceil-sized: pad level 0 to a multiple of 2^(levels - 1) so every mip holds its level.
        var pad = 1 << (levels - 1);
        var paddedWidth = ((width + 1) / 2 + pad - 1) / pad * pad;
        var paddedHeight = ((height + 1) / 2 + pad - 1) / pad * pad;
        _hiz = new GpuTexture(_gpu, "gpu_driven.hiz", paddedWidth, paddedHeight, HizFormat, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc, 1, levels);
        HizLevelCount = levels;
        _hizViews = new nint[levels];
        for (var level = 0; level < levels; level++)
            _hizViews[level] = (nint)GpuDrivenPipelines.MipView(_hiz, level);
        _hizWidth = width;
        _hizHeight = height;
        _hizBuilt = false;
        HizGeneration++;
    }

    /// <summary>Writes whole workgroups of cards into the <see cref="Scene.DressingRoom"/>, from workgroup <paramref name="group"/> on.</summary>
    internal void WriteCards(int group, ReadOnlySpan<GpuDrawInstance> cards) => _gpu.Write(InstanceBuffer, (ulong)group * InstanceLayout.GroupSize * (ulong)sizeof(GpuDrawInstance), cards);

    /// <summary>Writes the cull cells of the same workgroups, one each.</summary>
    internal void WriteCells(int group, ReadOnlySpan<GpuCullCell> cells) => _gpu.Write(CellBuffer, (ulong)group * (ulong)sizeof(GpuCullCell), cells);

    /// <summary>Called by the pyramid pass after encoding a full pyramid of this frame's depth.</summary>
    public void MarkHizBuilt() => _hizBuilt = true;

    /// <summary>
    /// Per-frame CPU work: frustum planes of <paramref name="viewProj"/> (the jittered raster matrix), distances, the
    /// occlusion history decision, the segment draw distances and the grass ring at the time of
    /// <paramref name="clock"/>. Allocation-free.
    /// </summary>
    public void Prepare(RenderSettings settings, Vector3 camera, Matrix4x4 viewProj, int width, int height, RenderClock clock)
    {
        Movers.Update(Scene, clock.Time);
        Water?.Prepare(settings.GpuDriven.Water, Movers, settings.DebugView == DebugView.None, clock.Steps);
        if (!HizEnabled)
            return;
        var gpuDriven = settings.GpuDriven;
        // Reallocated here, before anything of this frame is encoded, so no recorded pass references a destroyed pyramid.
        EnsureHiz(width, height);
        HizHistoryValid = _hizBuilt && _hizWidth == width && _hizHeight == height && Vector3.Distance(camera, _prevCamera) < gpuDriven.HizResetDistance;
        HizViewProj = _prevViewProj;
        _prevViewProj = viewProj;
        _prevCamera = camera;
        if (!Active)
            return;
        Prepass = gpuDriven.Prepass;
        _cull.SetFrustum(viewProj);
        _cull.Camera = camera;
        // Wind sway, plus the grass interaction push (blade tips move up to grass.push sideways).
        var push = Grass != null && gpuDriven.Grass.Interaction ? gpuDriven.Grass.Push : 0f;
        _cull.SwayMargin = 1.8f * settings.WindStrength * _maxMaterialWind + 0.02f + push;
        OcclusionActive = gpuDriven.Occlusion && HizHistoryValid;
        _cull.HizValid = OcclusionActive ? 1u : 0u;
        _cull.PrevViewProj = HizViewProj;
        _cull.HizSize = new Vector2(_hizWidth, _hizHeight);
        _cull.HizLevels = (uint)Math.Max(HizLevelCount, 1);
        _cull.ShadowDistance = settings.ShadowMaxDistance;
        _cull.SegmentCount = (uint)_segments.Length;
        var grassDistance = Grass?.MaxDistance(gpuDriven.Grass) ?? 0f;
        _cull.ThinStart = MathF.Min(gpuDriven.Grass.ThinStart, grassDistance);
        _cull.FadeWidth = gpuDriven.Grass.FadeWidth;
        for (var s = 0; s < _segments.Length; s++)
        {
            var blade = _segments[s].Kind == (uint)InstanceKind.Blade;
            _segments[s].MaxDistance = blade ? grassDistance : gpuDriven.CardDistance;
        }
        Grass?.Prepare(gpuDriven.Grass, Movers, CellBuffer, camera, clock.FrameSeconds);
        _gpu.Write(CullBuffer, _cull);
        _gpu.Write<GpuCullSegment>(SegmentBuffer, 0, _segments);
    }

    /// <summary>The cull uniforms of the current frame (tests compare against <see cref="InstanceCullMath"/>).</summary>
    public CullUniforms CurrentCull => _cull;

    /// <summary>Segments with this frame's draw distances.</summary>
    public ReadOnlySpan<GpuCullSegment> CurrentSegments => _segments;

    /// <summary>Copies the indirect arguments for <see cref="ReadStats"/> (after the frame's passes).</summary>
    public void EncodeStats(WGPUCommandEncoderImpl* encoder)
    {
        if (!Active || !CollectStats)
            return;
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, CountBuffer, 0, StatsBuffer, 0, (ulong)_layout.Draws.Length * 4);
    }

    /// <summary>Blocks until the copied arguments are readable and fills <see cref="VisibleCounts"/>.</summary>
    public void ReadStats()
    {
        if (!Active || !CollectStats)
            return;
        var bytes = (nuint)(_layout.Draws.Length * 4);
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, StatsBuffer, 0, bytes, out var message))
            throw new InvalidOperationException($"gpu_driven stats map failed: {message}");
        try
        {
            var args = (uint*)WGPU.BufferGetConstMappedRange(StatsBuffer, 0, bytes);
            for (var d = 0; d < _visibleCounts.Length; d++)
                _visibleCounts[d] = (int)args[d];
        }
        finally
        {
            WGPU.BufferUnmap(StatsBuffer);
        }
    }

    private void ReleaseHiz()
    {
        foreach (var view in _hizViews)
            WGPU.TextureViewRelease((WGPUTextureViewImpl*)view);
        _hizViews = [];
        _hiz?.Dispose();
        _hiz = null;
    }

    public void Dispose()
    {
        ReleaseHiz();
        Grass?.Dispose();
        Water?.Dispose();
        Spans?.Dispose();
        Spans = null;
        Release(InstanceBuffer);
        Release(CellBuffer);
        Release(GroupBuffer);
        Release(SegmentBuffer);
        Release(DrawInfoBuffer);
        Release(FlagBuffer);
        Release(GroupCountBuffer);
        Release(GroupOffsetBuffer);
        Release(ArgsBuffer);
        Release(VisibleBuffer);
        Release(CullBuffer);
        Release(DrawSlotBuffer);
        Release(StatsBuffer);
        Release(IndexBuffer);
        Release(CountBuffer);
        InstanceBuffer = CellBuffer = GroupBuffer = SegmentBuffer = DrawInfoBuffer = FlagBuffer = null;
        GroupCountBuffer = GroupOffsetBuffer = ArgsBuffer = VisibleBuffer = CullBuffer = DrawSlotBuffer = StatsBuffer = IndexBuffer = CountBuffer = null;
    }

    private static void Release(WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
    }
}
