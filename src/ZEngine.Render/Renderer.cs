using System.Diagnostics;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Timing of one rendered frame. <see cref="Gpu"/> is set only when GPU timing is enabled and supported.</summary>
public readonly record struct FrameStats(bool Rendered, double CpuMs, double SubmitToReadbackMs, GpuTimings? Gpu = null);

/// <summary>
/// Deferred renderer for one scene through a <see cref="RenderGraph"/>: GrassSim, WaterSim and InstanceCull (S5 compute)
/// -> MeshCull (first mesh cull phase: main view against the previous pyramid, every shadow view) -> Shadow (indirect mesh
/// casters + GPU-driven cards via <see cref="ShadowPass.ExtraCasters"/>) -> Geometry -> InstancedGeometry -> HiZ ->
/// MeshLateCull (second phase against this frame's pyramid) -> GeometryLate -> Grass -> Decal -> Ssao (D22 small-radius GTAO, compute) -> Lighting (palette + probe indirect light + main
/// light PCSS; AO and creature capsules only on the indirect light) -> Froxel (compute: FroxelInject with temporal
/// accumulation, FroxelIntegrate) -> FogApply -> [forward stage, D32: SheetField, SheetBlades, SheetDraw (docs/草浪.md: only with a grass_sheet entity, 4x MSAA inside),
/// Water (S5 shallow water, fogs itself), Particles
/// (D23: compute simulation + additive draw; nothing without scene particles), then the game's forward passes] ->
/// [before-TAA stage] -> Taa (history resolve + sharpen; a copy while TAA is off) -> [after-TAA stage: Smaa, then the game's] -> BloomDown x N
/// -> BloomUp x N -> Present (adds bloom, shoulder tone map, sRGB). The bracketed stages are the only places render
/// features (<see cref="IRenderFeature"/>, given to the constructor) add passes; the engine's passes keep their order. The probe grid is baked on the CPU on first use (or loaded from the bake cache) and
/// re-baked when its bake inputs change (<see cref="ProbeCache.BakeKey"/>). The froxel volume and its history live in
/// <see cref="FroxelResources"/>, the TAA history in <see cref="TaaResources"/>. With TAA the geometry raster (and depth
/// reconstruction) uses a Halton-jittered projection; motion vectors, froxels and shadow cascades use the unjittered one.
/// Fixed and streamed meshes (<see cref="Scene.Streamed"/>, <see cref="StreamedGeometry"/>) share one mesh pool, one
/// slot table and the GPU-driven mesh passes (<see cref="MeshDrawResources"/>).
/// </summary>
public sealed unsafe partial class Renderer : IDisposable
{
    public const float NearPlane = 0.05f;

    private readonly GpuDevice _gpu;
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly GpuDrivenResources _gpuDriven;
    private readonly InstancedShadowCasters _instancedShadows;
    private ParticlePass _particlePass;
    private readonly FroxelResources _froxels;
    private readonly TaaResources _taa;
    private readonly AoResources _ao;
    private readonly RainResources _rain;
    private RainEmitters? _rainEmitters;
    private readonly ClusterResources _cluster;
    private readonly HatchResources _hatch;
    private readonly OutlineResources _outline;
    private readonly StreamedGeometry? _streamed;
    private RainState? _weather;
    private float? _night;
    private Vector4? _atmosphereWeights;
    private Atmosphere _atmosphere;
    private PostZones _postZones;
    private readonly BloomState _bloom = new();
    private readonly SmaaState _smaa = new();
    private readonly StormState _storm = new();
    private readonly GrassSheetResources? _sheet;
    private PlanarReflection? _reflection;
    private readonly RenderGraph _graph;
    private float _farPlane;
    private (Vector3 Min, Vector3 Max) _bounds;
    private readonly TextWriter _log;
    private readonly string? _bakeDirectory;
    private string? _probeKey;
    private readonly ProbeBakeInputs _probeInputs = new();
    private RenderSettings? _probeSettings;
    private RealtimeProbes? _realtimeProbes;
    private readonly StreamedProbes? _streamedProbes;
    private readonly List<Light> _noLights = [];

    /// <summary>The grid whose real-time probes did not fit the GPU: it is baked instead.</summary>
    private (float Spacing, float MaxSpacing, int MaxCount)? _refusedGrid;
    private GpuTimer? _timer;
    private uint _fogRow;
    private uint _sunRow;
    private uint _lampRow;
    private readonly RenderClock _clock = new();
    private readonly List<IDisposable> _featureResources = [];

    /// <param name="bakeDirectory">Probe bake cache folder (<see cref="ProbeCache"/>); null = bake without caching.</param>
    /// <param name="features">
    /// Render features adding passes at the three <see cref="RenderStage"/> places, in list order after the engine's own
    /// (water, particles); null or empty = none, and the frame is the engine's alone.
    /// </param>
    public Renderer(GpuDevice gpu, Scene scene, WGPUTextureFormat targetFormat, TextWriter? log = null, string? bakeDirectory = null, IReadOnlyList<IRenderFeature>? features = null)
    {
        _gpu = gpu;
        _log = log ?? Console.Out;
        _bakeDirectory = bakeDirectory;
        if (scene.Streamed == null)
            scene.EnsureLight(_log);
        _scene = new SceneResources(gpu, scene);
        _shadows = new ShadowResources(gpu);
        _froxels = new FroxelResources(gpu, _log);
        _taa = new TaaResources(gpu);
        _gpuDriven = new GpuDrivenResources(gpu, _scene);
        _ao = new AoResources(gpu);
        _rain = new RainResources(gpu, scene.Rain, scene.RainWindow);
        _cluster = new ClusterResources(gpu);
        _hatch = new HatchResources(gpu);
        _outline = new OutlineResources(gpu);
        _postZones = PostZones.FromScene(scene.Source);
        if (scene is { GiWindow: { } window, ProbeWindow: { } probes })
            _streamedProbes = new StreamedProbes(gpu, window, probes, _scene.Probes, _log);
        if (scene.Streamed != null)
            _streamed = new StreamedGeometry(gpu, _scene, _gpuDriven, _rain, _streamedProbes, _log);
        _graph = new RenderGraph(gpu, GBufferLayout.Default);
        _graph.DeclareStorage(SsaoPass.Output, _ao.Format);
        _graph.DeclareStorage(ContactShadowPass.Output, _ao.ContactFormat);
        _graph.Declare(LightingPass.Output, LightingPass.OutputFormat);
        _graph.Declare(FogApplyPass.Output, LightingPass.OutputFormat);
        _graph.Declare(TaaPass.Output, TaaPass.OutputFormat);
        for (var level = 0; level < RenderSettings.MaxBloomMips; level++)
        {
            _graph.Declare(BloomPass.DownName(level), BloomPass.Format, BloomPass.Divisor(level));
            _graph.Declare(BloomPass.UpName(level), BloomPass.Format, BloomPass.Divisor(level));
        }
        DeclareShadowMaps(new RenderSettings());
        // Factories, so hot reload can rebuild a pass (RenderGraph.ReloadShaders); loop levels are copied for the closures.
        _instancedShadows = new InstancedShadowCasters(_gpuDriven, _shadows);
        _graph.Add(() => new GrassSimPass(_gpuDriven));
        _graph.Add(() => new WaterSimPass(_gpuDriven));
        _graph.Add(() => new InstanceCullPass(_gpuDriven));
        _graph.Add(() => new MeshCullPass(_scene.Draws, _gpuDriven));
        _graph.Add(() =>
        {
            var shadowPass = new ShadowPass(_scene, _shadows);
            shadowPass.ExtraCasters.Add(_instancedShadows);
            return shadowPass;
        });
        _graph.Add(() => new GeometryPass(_scene, _graph.Layout, _hatch));
        _graph.Add(() => new InstancedGeometryPass(_gpuDriven, _graph.Layout));
        _graph.Add(() => new HiZPass(_gpuDriven, _graph.Layout));
        _graph.Add(() => new MeshLateCullPass(_scene.Draws, _gpuDriven, _graph.Layout));
        _graph.Add(() => new GeometryLatePass(_scene, _graph.Layout, _hatch));
        // After the pyramid: swaying blades are no occluders (last frame's grass would hide this frame's gaps).
        _graph.Add(() => new GrassPass(_gpuDriven, _graph.Layout));
        _graph.Add(() => new DecalPass(_scene, _shadows, _cluster, _graph.Layout.Colors.First(channel => channel.Name == DecalPass.Channel).Format));
        // Before Ssao, which copies the contact shadow into the G channel of ao.small (one sampled texture for lighting).
        _graph.Add(() => new ContactShadowPass(_scene, _shadows, _ao));
        _graph.Add(() => new SsaoPass(_scene, _shadows, _ao));
        _graph.Add(() => new LightingPass(_scene, _shadows, _graph.Layout, _ao, _rain, _cluster, _hatch));
        _graph.Add(() => new FroxelPass(_scene, _shadows, _froxels, _cluster));
        _graph.Add(() => new FogApplyPass(_scene, _shadows, _froxels, _outline));
        var stages = new RenderFeatureContext(_graph, _scene, _shadows, _froxels, _gpuDriven, _rain, _cluster, _clock, _log, _featureResources);
        if (scene.Source?.Single<GrassSheetComponent>() is var (sheetEntity, sheet))
            _sheet = new GrassSheetResources(gpu, sheetEntity.World.Translation, sheet, _log);
        _particlePass = AddFeatures(stages, features);
        _rainEmitters = RainEmitters.Create(scene);
        stages.Place(RenderStage.Forward);
        stages.Place(RenderStage.BeforeTaa);
        _graph.Add(() => new TaaPass(_scene, _taa));
        stages.Place(RenderStage.AfterTaa);
        for (var level = 0; level < RenderSettings.MaxBloomMips; level++)
        {
            var down = level;
            _graph.Add(() => BloomPass.Down(_scene, _shadows, _bloom, down));
        }
        for (var level = RenderSettings.MaxBloomMips - 1; level >= 0; level--)
        {
            var up = level;
            _graph.Add(() => BloomPass.Up(_scene, _shadows, _bloom, up));
        }
        _graph.Add(() => new PresentPass(_scene));
        _graph.Setup(targetFormat);
        ResolveAtmosphereRows();
        UseBounds(scene);
    }

    /// <summary>
    /// The engine's own features, then the given ones. Water and particles are untimed as features: they write the timers
    /// they always had.
    /// </summary>
    private ParticlePass AddFeatures(RenderFeatureContext stages, IReadOnlyList<IRenderFeature>? features)
    {
        if (_sheet != null)
            new GrassSheetFeature(_sheet, _cluster).AddPasses(stages);
        new SmaaFeature(_smaa).AddPasses(stages);
        // Only where rain can fall: the copy of the picture it reads takes memory even in fair weather.
        if (_rain.HasMap)
            new StormFeature(_storm).AddPasses(stages);
        stages.Timed = false;
        new WaterFeature().AddPasses(stages);
        var particles = new ParticleFeature();
        particles.AddPasses(stages);
        stages.Timed = true;
        foreach (var feature in features ?? [])
            feature.AddPasses(stages);
        return particles.Pass!;
    }

    private void UseBounds(Scene scene)
    {
        _bounds = scene.ComputeBounds();
        _farPlane = MathF.Max(1000f, (_bounds.Max - _bounds.Min).Length() * 10f);
    }

    public RenderGraph Graph => _graph;

#if DEBUG
    /// <summary>GPU copy of the scene (texture hot reload).</summary>
    internal SceneResources Resources => _scene;
#endif

    /// <summary>GPU-driven mesh draws: slots, run table, cull state and (with GPU timing) the last frame's drawn / culled counts.</summary>
    public MeshDrawResources Meshes => _scene.Draws;

    /// <summary>The game's UI, drawn over the picture before the screenshot copy; null = none.</summary>
    public IFrameUi? GameUi { get; set; }

    /// <summary>Drawn over each finished frame, after the screenshot copy (tool UI); null = none.</summary>
    public IFrameOverlay? Overlay { get; set; }

    /// <summary>Froxel volume state (grid size, whether the last frame converged).</summary>
    public FroxelResources Froxels => _froxels;

    /// <summary>TAA state (whether the last frame resolved, its history frame count).</summary>
    public TaaResources Taa => _taa;

    /// <summary>GPU-driven instances (S5): layout, per-span GPU times, visible counts.</summary>
    public GpuDrivenResources GpuDriven => _gpuDriven;
    /// <summary>D23 particle pool slots simulated and drawn each frame (0 = no scene particles).</summary>
    public int ParticleSlots => _particlePass.Slots;

    /// <summary>Shadow data of the last rendered frame.</summary>
    public ShadowFrame Shadows => _shadows.Frame;

    /// <summary>
    /// Measures shadow and main GPU time per frame with timestamp queries (adds a synchronous read per frame).
    /// Returns false when the device has no timestamp support.
    /// </summary>
    public bool EnableGpuTiming()
    {
        if (!_gpu.HasTimestamps)
            return false;
        _timer ??= new GpuTimer(_gpu);
        _gpuDriven.EnableTiming();
        _gpuDriven.CollectStats = true;
        _scene.Draws.CollectStats = true;
        _graph.EnableTiming();
        return true;
    }

    /// <summary>
    /// D22 capsule occlusion: the occluders of the creatures visible this frame (their body chunks as capsules), used from the
    /// next <see cref="Render"/> until replaced. Empty = none.
    /// </summary>
    public void SetOccluders(ReadOnlySpan<OccluderCapsule> capsules) => _ao.SetCapsules(capsules);

    /// <summary>Occluder capsules set for the next frame (<see cref="SetOccluders"/>).</summary>
    public int OccluderCount => _ao.Capsules.Count;

    /// <summary>
    /// Weather shown from the next <see cref="Render"/> (the simulation's <c>Weather</c> as plain numbers; docs/雨淋潮湿.md);
    /// null = the fixed <c>rain.state</c> of the params. Only matters for scenes with a rain map.
    /// </summary>
    public void SetWeather(RainState? weather) => _weather = weather;

    /// <summary>Share of the night (0 by day, 1 at night) from the simulation's clock; null = that of <see cref="RenderSettings.DayHour"/>. Picks the atmosphere profiles.</summary>
    public void SetNight(float? night) => _night = night;

    /// <summary>Shows the atmosphere profiles with these shares (<see cref="AtmosphereSet.Weathers"/>, together 1) whatever the weather and the hour are, for looking at them; null = as they say.</summary>
    public void SetAtmosphereWeights(Vector4? weights) => _atmosphereWeights = weights;

    /// <summary>What the last frame was drawn with.</summary>
    public ref readonly Atmosphere Atmosphere => ref _atmosphere;

    /// <summary>Replaces the post zones (hot reload of the scene text, editor).</summary>
    public void SetPostZones(PostZones zones) => _postZones = zones;

    /// <summary>Post values of the last rendered frame at its camera, and the zone that set them.</summary>
    public PostBlend Post { get; private set; }

    /// <summary>The scene's rain map (docs/雨淋潮湿.md 第 4 节), or null.</summary>
    public RainMap? RainMap => _rain.Map;

    /// <summary>The scene has drops that fall from the sky (rain.fall_type).</summary>
    public bool HasFallingRain => _particlePass.HasEmitter(RainScene.FallName);

    public bool HasWater => _scene.Scene.Water != null;

    /// <summary>The cluster grid of the last frame (lights and decals per cell) and the CPU time of its build.</summary>
    public ClusterResources Cluster => _cluster;

    /// <summary>
    /// Moves scene instance <paramref name="index"/> to <paramref name="world"/> (takes effect from the next <see cref="Render"/>).
    /// The renderer keeps the transform each moved instance was drawn with, so TAA gets its motion; in the frame an
    /// instance first moves, or reappears after being scaled to 0, it has none.
    /// </summary>
    public void SetInstanceTransform(int index, Matrix4x4 world) => _scene.SetInstanceTransform(index, world);

    /// <summary>Like <see cref="SetInstanceTransform"/> for a jump (respawn, cut): the next frame gives the instance no motion of its own.</summary>
    public void TeleportInstance(int index, Matrix4x4 world) => _scene.SetInstanceTransform(index, world, teleport: true);

    /// <summary>
    /// Presentation movers that disturb grass and water (S5; xyz centre, w radius, at most 4, the first is the player the
    /// grass window follows), replacing the scene's scripted movers or, with <paramref name="keepScripted"/>, joining them
    /// (<see cref="PresentationMovers.Set"/>). They stay until set again or <see cref="ClearMovers"/>.
    /// </summary>
    public void SetMovers(ReadOnlySpan<Vector4> movers, bool keepScripted = false) => _gpuDriven.Movers.Set(movers, keepScripted);

    /// <summary>
    /// How much of what its rate schedules the scene's particle emitter <paramref name="emitter"/> (name of its entity) spawns
    /// from the next frame on: 0..1, 0 = off (<see cref="ParticlePass.SetShare"/>). False when the scene has no such emitter.
    /// </summary>
    public bool SetEmitterShare(string emitter, float share) => _particlePass.SetShare(emitter, share);

    /// <summary>Every particle emitter spawns as the scene text says again (the game that switched them has ended).</summary>
    public void ResetEmitterShares() => _particlePass.ResetShares();

    /// <summary>Back to the scene's scripted movers alone (the game that set others has ended).</summary>
    public void ClearMovers() => _gpuDriven.Movers.Clear();

    /// <summary>
    /// Re-bakes and uploads the palette texture (palette hot reload); material rows stay as loaded. The probe bake key
    /// holds each light's resolved bounce-row index, so it is re-evaluated with the settings of the last
    /// <see cref="PrepareProbes"/>: the probes re-bake (or load from the cache) only when one of those indices changed.
    /// </summary>
    public void SetPalettes(PaletteSet palettes)
    {
        var (open, closed, regions) = palettes;
        _scene.Scene.PaletteOpen = open;
        _scene.Scene.PaletteClosed = closed;
        _scene.Scene.RegionPalettes = regions;
        _scene.Palette.Upload(open, closed, regions);
        ResolveAtmosphereRows();
        if (_probeSettings != null)
            PrepareProbes(_probeSettings);
    }

    /// <summary>Replaces the scene's lights (hot reload of the scene text); the probes re-bake, or load from the cache, when that changes what they hold.</summary>
    public void SetLights(IEnumerable<Light> lights)
    {
        var current = _scene.Scene.Lights;
        var before = ProbeCache.LightKey(current);
        Light[] replacement = [.. lights];
        current.Clear();
        current.AddRange(replacement);
        if (ProbeCache.LightKey(current) == before)
            return;
        // Real-time probes follow by themselves.
        if (!_scene.Probes.IsWritable)
            _probeKey = null;
        if (_probeSettings != null)
            PrepareProbes(_probeSettings);
    }

    /// <summary>
    /// Real seconds since the previous frame, set by the host before each <see cref="Render"/>: wind, particles, water and
    /// grass then run at the same speed at any frame rate. Null (headless, tests, scripted runs) = every frame is 1/60 s
    /// and reruns give the same frames (<see cref="RenderClock"/>).
    /// </summary>
    public double? FrameSeconds { get; set; }

    /// <summary>The uploaded probe grid, or null (probe.enabled = 0, built-in triangle scene, nothing baked yet).</summary>
    public ProbeVolume? Probes => _scene.Probes.Volume;

    /// <summary>
    /// Bakes or loads the probe grid when probe.enabled = 1 and its bake inputs changed since the last upload (also called
    /// by <see cref="Render"/>; call it ahead to keep the bake out of the first frame's time). The built-in triangle scene
    /// has no probes, and those of a streamed world come in tiles (<see cref="Scene.ProbeWindow"/>).
    /// </summary>
    public void PrepareProbes(RenderSettings settings)
    {
        var scene = _scene.Scene;
        if (!settings.ProbeEnabled || scene.Streamed != null || (scene.SourcePath == null && scene.Name == BuiltinScenes.TriangleName))
            return;
        _probeSettings = settings;
#if DEBUG
        if (ProbesFromHost)
            return;
#endif
        var isRealtime = settings.ProbeRealtime && _refusedGrid != (settings.ProbeSpacing, settings.ProbeMaxSpacing, settings.ProbeMaxCount);
        if (isRealtime != _scene.Probes.IsWritable || (isRealtime && LacksClosedState(settings)))
            _probeKey = null;
        // Real-time probes need a new bake for geometry and settings only, not for lights.
        var lights = isRealtime ? _noLights : scene.Lights;
        // Called every frame: the key is text, built again only when what it is made from changed.
        if (_probeKey == null || !_probeInputs.Matches(settings, lights, scene.PaletteOpen))
        {
            var key = ProbeCache.BakeKey(settings, lights, scene.PaletteOpen);
            _probeInputs.Take(settings, lights, scene.PaletteOpen);
            if (key != _probeKey)
            {
                _probeKey = key;
                DropRealtimeProbes();
                _scene.Probes.Upload(LoadOrBakeProbes(settings), isRealtime);
            }
        }
        if (isRealtime && _realtimeProbes?.Fits(_scene.Probes.Volume!, settings) != true)
            StartRealtimeProbes(settings);
    }

    /// <summary>The probes that follow the lights (probe.realtime = 1), or null.</summary>
    public RealtimeProbes? RealtimeProbes => _realtimeProbes;

    /// <summary>The same around the camera of a streamed world (<see cref="Scene.GiWindow"/>), or null.</summary>
    public StreamedProbes? StreamedProbes => _streamedProbes;

    /// <summary>A main light that can be shut out came after the bake, whose grid has no place for its closed state.</summary>
    private bool LacksClosedState(RenderSettings settings)
    {
        var lights = _scene.Scene.Lights;
        return settings.ProbeSunApart && _scene.Probes.Volume is { HasTwoStates: false } && ShadowSetup.FindMainLight(lights, Math.Min(lights.Count, Scene.MaxLights)) >= 0;
    }

    private void StartRealtimeProbes(RenderSettings settings)
    {
        DropRealtimeProbes();
        try
        {
            _realtimeProbes = new RealtimeProbes(_gpu, _scene.Scene, settings, _scene.Probes.Volume!, _scene.Probes, _timer != null, _log);
        }
        catch (ArgumentException e)
        {
            _refusedGrid = (settings.ProbeSpacing, settings.ProbeMaxSpacing, settings.ProbeMaxCount);
            _log.WriteLine($"{e.Message}; the probes are baked, not real-time");
            PrepareProbes(settings);
        }
    }

    private void DropRealtimeProbes()
    {
        _realtimeProbes?.Dispose();
        _realtimeProbes = null;
    }

    private ProbeVolume LoadOrBakeProbes(RenderSettings settings)
    {
        var scene = _scene.Scene;
        if (scene.SourcePath == null || _bakeDirectory == null)
            return ProbeBaker.Bake(scene, settings, _log);
        var start = Stopwatch.GetTimestamp();
        var hash = ProbeCache.ComputeHash(scene.SourceHash, ProbeCache.BakeKey(settings, scene.Lights, scene.PaletteOpen) + ProbeCache.LightKey(scene.Lights));
        var path = ProbeCache.PathFor(_bakeDirectory, scene.Name);
        if (ProbeCache.TryLoad(path, hash, out var cached))
        {
            _log.WriteLine($"probes: cache hit → {path} ({cached!.DimX}x{cached.DimY}x{cached.DimZ}, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms)");
            return cached;
        }
        var volume = ProbeBaker.Bake(scene, settings, _log);
        try
        {
            ProbeCache.Save(path, hash, volume);
            _log.WriteLine($"probes: baked → {path}");
        }
        catch (IOException e)
        {
            _log.WriteLine($"probes: baked, cache not written ({e.Message})");
        }
        catch (UnauthorizedAccessException e)
        {
            _log.WriteLine($"probes: baked, cache not written ({e.Message})");
        }
        return volume;
    }

    private void ResolveAtmosphereRows()
    {
        _fogRow = RowIndex("fog");
        _sunRow = RowIndex("vol_sun");
        _lampRow = RowIndex("vol_lamp");
    }

    /// <summary>Index of an atmosphere row (fog, vol_sun, vol_lamp) in the open palette, or <see cref="FogUniforms.NoRow"/>.</summary>
    private uint RowIndex(string name)
    {
        var row = _scene.Scene.PaletteOpen.FindRow(name);
        if (row == null)
            return FogUniforms.NoRow;
        return (uint)row.Index;
    }

    /// <summary>A glow stands for the light of a beam only as far as the real-time probes do not have it.</summary>
    private void DimGlows(ShadowFrame frame)
    {
        var lights = _scene.Scene.Lights;
        for (var i = 0; i < frame.LightCount; i++)
        {
            if (!lights[i].IsGlow)
                continue;
            if (_realtimeProbes != null)
                frame.Lights[i].Intensity *= _realtimeProbes.HasBeam(lights[i].Name) ? 0f : 1f;
            else if (_streamedProbes != null)
                frame.Lights[i].Intensity *= 1f - _streamedProbes.BeamShare(lights[i].Name);
        }
    }

    private void DeclareShadowMaps(RenderSettings settings)
    {
        _graph.DeclareArray(ShadowResources.CascadeResource, ShadowResources.DepthFormat, settings.ShadowSize, settings.ShadowSize, settings.ShadowCascades);
        _graph.DeclareArray(ShadowResources.LocalResource, ShadowResources.DepthFormat, settings.ShadowLocalSize, settings.ShadowLocalSize, settings.ShadowLocalMaxLayers);
    }

    /// <summary>
    /// Renders one frame into <paramref name="target"/>. With a <paramref name="readback"/> the final image is copied
    /// and read synchronously into <see cref="Readback.Pixels"/>.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public FrameStats Render(RenderTarget target, CameraPose camera, RenderSettings settings, Readback? readback)
    {
        var start = Stopwatch.GetTimestamp();
        if (!target.Acquire())
            return new FrameStats(false, 0, 0);
        _streamed?.Update(camera);
        _scene.UploadMoistureWindow();
        _scene.Draws.PrepareRuns(_streamed);
        _graph.Resize(target.Width, target.Height);
        DeclareShadowMaps(settings);
        _graph.Find<ShadowPass>().Configure(settings.ShadowBiasConst, settings.ShadowBiasSlope);
        PrepareProbes(settings);
        var weather = _weather ?? settings.Rain.State;
        _atmosphere = _atmosphereWeights is { } weights ? AtmosphereSet.Blend(settings.Atmosphere, settings, weights) : AtmosphereSet.Blend(settings.Atmosphere, settings, weather.Rain, _night ?? settings.DayTimes.Night(settings.DayHour));
        ref readonly var atmosphere = ref _atmosphere;
        _scene.Probes.WriteUniforms(settings, settings.ProbeSkyRadiance * atmosphere[AtmosphereField.ProbeSkyIntensity], atmosphere[AtmosphereField.SunIntensity]);
        if (settings.ProbeEnabled)
        {
            var giFog = GiFog.From(atmosphere, settings);
            _realtimeProbes?.Update(_scene.Scene, settings, giFog, isWhole: FrameSeconds == null);
            _streamedProbes?.Update(_scene.Scene, settings, giFog, camera.Position, FrameSeconds == null, _timer != null);
        }
        if (_shadows.UpdateCookies(settings))
            LogCookieRegenerated(settings);

        var aspect = target.Width / (float)target.Height;
        var view = FlyCamera.View(camera);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * Core.MathUtil.DegToRad, aspect, NearPlane, _farPlane);
        var viewProj = view * projection;
        Matrix4x4.Invert(viewProj, out var inverse);
        var taa = _taa.Prepare(target.Width, target.Height, settings, camera, viewProj);
        var jitteredViewProj = viewProj;
        var jitteredInverse = inverse;
        if (taa.Active)
        {
            jitteredViewProj = viewProj * TaaMath.JitterMatrix(taa.Jitter, target.Width, target.Height);
            Matrix4x4.Invert(jitteredViewProj, out jitteredInverse);
        }

        _clock.Advance(FrameSeconds);
        _gpuDriven.Prepare(settings, camera.Position, jitteredViewProj, target.Width, target.Height, _clock);

        var bloomOn = settings.BloomEnabled && settings.DebugView == DebugView.None;
        // Debug views show their values untouched: no vignette and no dither, except the vignette view itself.
        Post = _postZones.Blend(camera.Position, atmosphere[AtmosphereField.Vignette]);
        var postOn = settings.DebugView is DebugView.None or DebugView.Vignette;
        var shadowFrame = _shadows.Frame;
        ShadowSetup.Compute(shadowFrame, _scene.Scene.Lights, _bounds, settings, new ShadowCamera(camera, settings.FovDegrees, aspect, NearPlane));
        ApplySun(shadowFrame, atmosphere, settings, _scene.Scene.Lights);
        if (settings.ProbeEnabled)
            DimGlows(shadowFrame);
        _shadows.Upload();
        PrepareSheet(settings, weather, atmosphere, camera, projection, jitteredViewProj, target);
        _scene.Draws.Prepare(settings, camera.Position, jitteredViewProj, shadowFrame, _gpuDriven);
        _scene.UploadLights(shadowFrame.Lights);
        _cluster.Update(settings, view, projection, new Vector2(target.Width, target.Height), shadowFrame.Lights.AsSpan(0, (int)shadowFrame.LightCount), _scene.Scene.Decals, unchecked((int)shadowFrame.Uniforms.MainLight));
        var frame = new FrameUniforms
        {
            ViewProj = jitteredViewProj,
            InvViewProj = jitteredInverse,
            CameraPosition = camera.Position,
            LightCount = shadowFrame.LightCount,
            // Without probes the flat ambient is the light of the sky.
            Ambient = _scene.Probes.IsUsed(settings) ? settings.Ambient : settings.Ambient * atmosphere[AtmosphereField.ProbeSkyIntensity],
            Exposure = settings.Exposure,
            ClearColor = settings.ClearColor,
            PaletteBlend = Math.Clamp(settings.PaletteBlend, 0f, 1f),
            Viewport = new Vector2(target.Width, target.Height),
            LightScale = settings.PaletteLightScale,
            TextureLumaWeight = settings.PaletteTextureLumaWeight,
            EdgeStrength = settings.PaletteEdgeStrength,
            Tonemap = (uint)settings.Tonemap,
            Shoulder = settings.Shoulder,
            BloomIntensity = bloomOn ? atmosphere[AtmosphereField.BloomIntensity] : 0f,
            ViewProjNoJitter = viewProj,
            InvViewProjNoJitter = inverse,
            PrevViewProj = taa.PrevViewProj,
            Jitter = taa.Jitter,
            FrameIndex = taa.FrameIndex,
            PaletteStepping = settings.PaletteStepping,
            PaletteSteps = (uint)settings.PaletteSteps,
            // Foliage wind runs on the render clock: the host's time, or 1/60 s a frame so headless reruns give the same frames.
            Time = _clock.Time,
            PrevTime = _clock.PrevTime,
            AmbientRow = RowIndex(settings.AmbientRow),
            SkyIntensity = atmosphere[AtmosphereField.SkyIntensity],
            SkyFog = atmosphere[AtmosphereField.SkyFog],
            SkyFogBias = atmosphere[AtmosphereField.SkyFogBias],
            AtmosphereCount = (uint)atmosphere.ShareCount,
            Wind = new Vector4(MathF.Cos(settings.WindDirectionDegrees * Core.MathUtil.DegToRad), MathF.Sin(settings.WindDirectionDegrees * Core.MathUtil.DegToRad), settings.WindStrength, settings.WindSpeed),
            DecalRowR = RowIndex(settings.DecalRowR),
            DecalRowG = RowIndex(settings.DecalRowG),
            DecalRowB = RowIndex(settings.DecalRowB),
            DecalParams = new Vector4(settings.DecalDarkStrength, settings.FoliageTranslucency, settings.WetDarken, settings.WetSheen),
            PostDebug = settings.DebugView == DebugView.Vignette ? 1u : 0u,
            Post = new Vector4(postOn ? Post.Vignette : 0f, settings.PostVignetteInner, settings.PostVignetteOuter, settings.DebugView == DebugView.None ? atmosphere[AtmosphereField.Dither] : 0f),
        };
        for (var i = 0; i < atmosphere.ShareCount; i++)
        {
            var share = atmosphere.Shares[i];
            frame.Atmospheres[i] = new GpuAtmosphere { SkyRow = RowIndex(share.SkyRow ?? MaterialEntry.NoRow), AmbientRow = RowIndex(share.AmbientRow ?? settings.AmbientRow), Weight = share.Weight };
        }
        var regionPalettes = _scene.Scene.RegionPalettes;
        regionPalettes.Write(ref frame, camera.Position);
        _gpu.Write(_scene.FrameBuffer, frame);
        _ao.Upload(settings, view, target.Height, _log);
        _hatch.Upload(settings.Hatch);
        _outline.Upload(settings.Outline);
        _rain.Upload(settings.Rain, weather);
        if (_rain.Map != null)
        {
            _particlePass.SetThrottle(RainScene.DripPrefix, weather.Surface);
            _particlePass.SetThrottle(RainScene.FallName, settings.Rain.FallShare(weather.Rain));
            _particlePass.SetThrottle(RainScene.StormName, settings.Rain.StormShare(weather.Rain));
        }
        SetSplashes(settings.Rain);
        _rainEmitters?.Update(_particlePass, camera.Position, weather, settings.Rain, _clock.Steps * RenderClock.StepSeconds);
        _storm.Values = Storm(settings, weather, atmosphere[AtmosphereField.ProbeSkyIntensity]);
        _bloom.Enabled = bloomOn;
        _smaa.Enabled = settings.SmaaEnabled && settings.DebugView == DebugView.None;
        _bloom.Mips = settings.BloomMips;
        var (prevViewProj, prevCameraPosition) = _froxels.Prepare(target.Width, target.Height, settings, camera, viewProj, atmosphere.HasFog, regionPalettes.Regions.Count > 0);
        var near = _froxels.Near;
        var far = _froxels.Far;
        var fog = new FogUniforms
        {
            PrevViewProj = prevViewProj,
            PrevCameraPosition = prevCameraPosition,
            Enabled = _froxels.Active ? 1u : 0u,
            Density = atmosphere[AtmosphereField.FogDensity],
            HeightDensity = atmosphere[AtmosphereField.FogHeightDensity],
            HeightBase = atmosphere[AtmosphereField.FogHeightBase],
            HeightFalloff = atmosphere[AtmosphereField.FogHeightFalloff],
            MaxFog = atmosphere[AtmosphereField.FogMax],
            Albedo = atmosphere[AtmosphereField.FogAlbedo],
            InscatterScale = atmosphere[AtmosphereField.FogInscatterScale],
            AmbientScale = atmosphere[AtmosphereField.FogAmbientScale],
            PaletteScale = atmosphere[AtmosphereField.FogPaletteScale],
            PhaseForward = atmosphere[AtmosphereField.FogPhaseForward],
            PhaseBack = atmosphere[AtmosphereField.FogPhaseBack],
            PhaseMix = atmosphere[AtmosphereField.FogPhaseMix],
            FogRow = _fogRow,
            SunRow = _sunRow,
            LampRow = _lampRow,
            Slices = (uint)settings.FroxelSlices,
            GridX = (uint)Math.Max(_froxels.GridX, 1),
            GridY = (uint)Math.Max(_froxels.GridY, 1),
            TilePx = _froxels.TilePx,
            Near = near,
            Far = far,
            LogRatio = MathF.Log(far / near),
            CookiePeriod = settings.CookieLouverPeriod,
            CookieOpen = Math.Clamp(settings.LouverOpenness, 0f, 1f) * settings.CookieLouverPeriod,
            BloomThreshold = atmosphere[AtmosphereField.BloomThreshold],
            BloomKnee = atmosphere[AtmosphereField.BloomThreshold] * atmosphere[AtmosphereField.BloomKnee],
            BloomEmissiveGain = atmosphere[AtmosphereField.BloomEmissiveGain],
            BloomMips = (uint)settings.BloomMips,
            VolSunTan = RampMath.PenumbraTan(atmosphere[AtmosphereField.SunAngle], settings.VolEdgeSoftness),
            SunStepping = settings.VolSunStepping,
            SunSteps = (uint)settings.VolSunSteps,
            LampStepping = settings.VolLampStepping,
            LampSteps = (uint)settings.VolLampSteps,
            BloomTint = settings.BloomTint,
            BloomScatter = settings.BloomScatter,
        };
        _gpu.Write(_scene.FogBuffer, fog);
        PrepareReflection(settings, new ReflectionFrame(camera, view, projection, taa.Active ? taa.Jitter : Vector2.Zero, target.Width, target.Height, atmosphere.HasFog, regionPalettes.Regions.Count > 0), frame, fog);

        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        _hatch.Bake(encoder);
        var converging = _froxels.Active && _froxels.Converging;
        _graph.Execute(encoder, target.CurrentView, _timer);
        if (GameUi is { IsVisible: true } ui)
            ui.Encode(encoder, target, _timer == null ? null : _timer.Writes(GpuTimer.UiBegin, GpuTimer.UiEnd));
        if (readback != null)
            readback.EncodeCopy(encoder, target.CurrentTexture);
        Overlay?.Encode(encoder, target);
        // Resolved after the readback copy: with wgpu-native a texture copy recorded after the resolve read zeros.
        _timer?.Resolve(encoder);
        _gpuDriven.Spans?.Resolve(encoder);
        _graph.PassSpans?.Resolve(encoder);
        _reflection?.EncodeStats(encoder);
        _gpuDriven.EncodeStats(encoder);
        _scene.Draws.EncodeStats(encoder);
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);

        var submit = Stopwatch.GetTimestamp();
        WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
        var isBgra = target.IsBgra;
        target.EndFrame();
        readback?.Read(isBgra);
        var end = Stopwatch.GetTimestamp();
        // Read after taking the end time so the extra timestamp map does not count toward the CPU frame time.
        var gpuTimings = _timer?.Read(converging, taa.Active);
        _gpuDriven.Spans?.Read();
        _graph.PassSpans?.Read();
        _reflection?.ReadStats();
        _gpuDriven.ReadStats();
        _scene.Draws.ReadStats();
        return new FrameStats(true, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds, Stopwatch.GetElapsedTime(submit, end).TotalMilliseconds, gpuTimings);
    }

    /// <summary>The planar reflection of the last frame it was on, or null (water.reflection).</summary>
    internal PlanarReflection? Reflection => _reflection;

    /// <summary>Hot reload: the reflection holds passes of its own, so it is made anew with the current shaders and code.</summary>
    internal void DropReflection()
    {
        if (_gpuDriven.Water != null)
            _gpuDriven.Water.Reflection = null;
        _reflection?.Dispose();
        _reflection = null;
    }

    /// <summary>Planar reflection of the water: made the first time it is on, so that without it nothing is allocated or run.</summary>
    private void PrepareReflection(RenderSettings settings, in ReflectionFrame main, in FrameUniforms frame, in FogUniforms fog)
    {
        var water = _gpuDriven.Water;
        if (water == null || !settings.GpuDriven.Water.Reflection || !water.Visible)
        {
            _reflection?.Skip();
            return;
        }
        if (_reflection == null)
        {
            _reflection = new PlanarReflection(_gpu, _scene, _shadows, _gpuDriven, _rain, _hatch, _outline, water.Patch, () => _particlePass, _log);
            water.Reflection = _reflection;
        }
        if (_timer != null)
            _reflection.EnableTiming();
        _reflection.Prepare(settings, main, frame, fog, _graph, _ao);
        if (_reflection.Active)
            water.ShowReflection(settings.GpuDriven.Water);
    }

    /// <summary>The storm over the finished picture (<see cref="StormPass"/>); <paramref name="sky"/> = light of the sky in the current atmosphere.</summary>
    /// <summary>rain.splash_ground and rain.splash_water for the falling rain. How many splashes there are of a storm on the water is up to its emitter (<see cref="RainEmitters"/>).</summary>
    private void SetSplashes(RainSettings rain)
    {
        var size = new Vector2(rain.SplashGround.Y, rain.SplashWater.Y);
        var count = new Vector2(rain.SplashGround.X, rain.SplashWater.X);
        _particlePass.SetHitScale(RainScene.FallName, count, size);
        _particlePass.SetHitScale(RainScene.StormName, count, size);
        _particlePass.SetHitScale(RainScene.StormWaterName, Vector2.One, size);
    }

    private StormUniforms Storm(RenderSettings settings, RainState weather, float sky)
    {
        if (!_rain.HasMap || !settings.Rain.Enabled || settings.DebugView != DebugView.None)
            return default;
        var storm = settings.Rain.Storm;
        return new StormUniforms { Amount = settings.Rain.StormShare(weather.Rain), Smear = storm.Smear, Haze = storm.Haze, Spray = storm.Spray, Darken = storm.Darken, Color = settings.Rain.StormColor * sky, Time = _clock.Time % StormPass.TimePeriod };
    }

    /// <summary>The grass sheet covers what it stands on, so it sits out the debug views of the deferred passes (it has its own, sheet.debug).</summary>
    private void PrepareSheet(RenderSettings settings, RainState weather, in Atmosphere atmosphere, CameraPose camera, Matrix4x4 projection, Matrix4x4 viewProj, RenderTarget target)
    {
        if (_sheet == null)
            return;
        var toLight = Vector3.UnitY;
        var main = unchecked((int)_shadows.Frame.Uniforms.MainLight);
        if (main >= 0)
            toLight = -Vector3.Normalize(_scene.Scene.Lights[main].Direction);
        if (!settings.Rain.Enabled)
            weather = RainState.Dry;
        _sheet.Prepare(settings.Sheet, new GrassSheetFrame(camera.Position, projection, viewProj, target.Width, target.Height, _clock.Time, toLight, _scene.Scene.PaletteOpen, weather, atmosphere[AtmosphereField.SunIntensity], atmosphere[AtmosphereField.ProbeSkyIntensity]), settings.DebugView is DebugView.None or DebugView.Vignette);
    }

    /// <summary>
    /// The main light as the weather lets it through: factor and softness, the same for surfaces, fog and particles; and the
    /// lights that stand for the sky (<see cref="Light.FollowsSky"/>), as the sky in the probes.
    /// </summary>
    private static void ApplySun(ShadowFrame frame, in Atmosphere atmosphere, RenderSettings settings, List<Light> lights)
    {
        if (atmosphere.ShareCount == 0)
            return;
        frame.Uniforms.SunTan = RampMath.PenumbraTan(atmosphere[AtmosphereField.SunAngle], settings.ShadowEdgeSoftness);
        if (frame.Uniforms.MainLight != ShadowUniforms.NoLight)
            frame.Lights[frame.Uniforms.MainLight].Intensity *= atmosphere[AtmosphereField.SunIntensity];
        for (var i = 0; i < frame.LightCount; i++)
        {
            if (lights[i].FollowsSky && i != frame.Uniforms.MainLight)
                frame.Lights[i].Intensity *= atmosphere[AtmosphereField.ProbeSkyIntensity];
        }
    }

    // Rare (louver settings changed): kept out of Render so the per-frame path has no allocation site.
    private void LogCookieRegenerated(RenderSettings settings) => _log.WriteLine($"cookie: louver regenerated (period {settings.CookieLouverPeriod} px, openness {settings.LouverOpenness})");

    public void Dispose()
    {
        _graph.Dispose();
        _reflection?.Dispose();
        DropRealtimeProbes();
        foreach (var resource in _featureResources)
            resource.Dispose();
        _featureResources.Clear();
        _timer?.Dispose();
        _froxels.Dispose();
        _taa.Dispose();
        _instancedShadows.Dispose();
        _streamed?.Dispose();
        _streamedProbes?.Dispose();
        _gpuDriven.Dispose();
        _ao.Dispose();
        _rain.Dispose();
        _cluster.Dispose();
        _hatch.Dispose();
        _outline.Dispose();
        _shadows.Dispose();
        _scene.Dispose();
    }
}
