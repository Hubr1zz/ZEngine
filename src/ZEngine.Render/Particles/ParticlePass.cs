using System.Numerics;
using System.Text;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Frame step Particles (D23): an engine render feature at <see cref="RenderStage.Forward"/>, after the water. One timed compute pass runs the generated simulation shader of
/// every particle type over its fixed pool (spawn by a fixed schedule, update, collide with the depth buffer and the
/// scene colliders, then the shared light sampling into the particle color); the first frame after setup first runs
/// <see cref="PrewarmSteps"/> steps so the pools start filled. Its last dispatches list the live, lit particles
/// of every type (particle_live.wgsl). Then one render pass draws those additively, by indirect draws, into
/// <c>hdr.fog</c> (no sorting, so two runs may differ by rounding; TAA resolves it afterwards, see particle_draw.wgsl for the reactive weight). The clock
/// is the pass's own step counter at 60 Hz (spawn times from the per-emitter double-precision ParticleClock, so long
/// runs stay exact); a frame runs <see cref="RenderClock.Steps"/> steps: one without a host time, so headless reruns
/// with the same seed simulate the same, otherwise as many as the real time asks for. Presentation
/// only (D10): no readback; the simulation state never leaves the GPU. Without scene particles the pass does nothing, and
/// the slots of emitters throttled to 0 at the end of a pool sleep once their last particles are gone (<see cref="TypePool"/>).
/// </summary>
public sealed unsafe class ParticlePass : IRenderPass
{
    public const int WorkgroupSize = 64;
    public const int StepBytes = 256;
    public const float StepSeconds = 1f / ParticleClock.StepsPerSecond;
    /// <summary>
    /// Simulation steps run before the first frame (10 s at 60 Hz). Fixed, not derived from the loaded types, so one
    /// type's frames do not change when another type is added, removed or gets a longer lifetime; types living longer
    /// than 10 s start slightly below their steady count.
    /// </summary>
    public const int PrewarmSteps = 600;
    /// <summary>Most steps of one frame: the prewarm plus a frame's own.</summary>
    public const int MaxSteps = PrewarmSteps + RenderClock.MaxStepsPerFrame;
    /// <summary>Slot of the step and emitter buffers behind a frame's own steps: the one a type wakes up with.</summary>
    private const int WakeStep = MaxSteps;

    /// <summary>Slots per 256 bytes, the offset alignment of a storage binding.</summary>
    private const int SlotAlignment = 4;

    private const string Depth = "depth";

    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly RainResources _rain;
    /// <summary>In simulation order: every type, then the types of its hit list.</summary>
    private readonly List<TypeResources> _types = [];
    /// <summary>One buffer per type with emitters, shared with the types of its hit list.</summary>
    private readonly List<TypePool> _pools = [];
    private readonly ParticleScene? _particles;
    private readonly RenderClock _clock;
    private SceneBindings? _bindings;
    private WGPUBindGroupLayoutImpl* _simLayout;
    private WGPUBindGroupLayoutImpl* _drawLayout;
    private WGPUBindGroupLayoutImpl* _liveLayout;
    private WGPUPipelineLayoutImpl* _simPipelineLayout;
    private WGPUPipelineLayoutImpl* _drawPipelineLayout;
    private WGPUPipelineLayoutImpl* _livePipelineLayout;
    private WGPUShaderModuleImpl* _liveShader;
    private WGPUComputePipelineImpl* _live;
    private WGPUBufferImpl* _emitterBuffer;
    private WGPUBufferImpl* _stepBuffer;
    /// <summary>A <see cref="GpuLiveParticles"/> per type, for <see cref="ResetLive"/>.</summary>
    private WGPUBufferImpl* _liveHeads;
    private WGPUBufferImpl* _windBuffer;
    private WGPUBufferImpl* _colliderBuffer;
    private ulong _emitterBytes;
    private ulong _windBytes;
    private ulong _colliderBytes;
    /// <summary>
    /// The emitter table: the scene's emitters, then one entry per type in a hit list. The clock fields of the former are
    /// set and the table uploaded for every step (no allocation).
    /// </summary>
    private GpuParticleEmitter[] _emitters = [];
    /// <summary>The table with every throttle at 0, for <see cref="WakeStep"/>.</summary>
    private GpuParticleEmitter[] _silent = [];
    /// <summary>Bytes between the per-step copies of the emitter table (dynamic offset alignment).</summary>
    private ulong _emitterStride;
    private int _generation = -1;
    private int _froxelGeneration = -1;
    /// <summary>The graph, and its generation, the view groups of the pools read the depth of (<see cref="DrawView"/>).</summary>
    private RenderGraph? _viewGraph;
    private int _viewGeneration;
    private uint _frame;
    private bool _prewarmed;

    public ParticlePass(SceneResources scene, ShadowResources shadows, FroxelResources froxels, RainResources rain, RenderClock clock)
    {
        _clock = clock;
        _scene = scene;
        _shadows = shadows;
        _froxels = froxels;
        _rain = rain;
        _particles = scene.Scene.Particles;
        _frame = _particles?.StartFrame ?? 0;
    }

    public string Name => "Particles";

    public IReadOnlyList<string> Reads => [.. SceneBindings.Reads, Depth, FogApplyPass.Output];

    public IReadOnlyList<string> Writes => [FogApplyPass.Output];

    /// <summary>Pool slots of all types (every slot of a type that is awake is simulated each frame, live or not).</summary>
    public int Slots => _types.Sum(t => t.Slots);

    /// <summary>Slots simulated in the last frame that had a step.</summary>
    internal int UsedSlots => _types.Sum(type => type.UsedSlots);

    /// <summary>Simulates and draws every type always; the pictures are the same up to rounding (for the test of that).</summary>
    internal bool KeepAwake { get; set; }

    /// <summary>Types whose simulation was left out in the last frame that had a step.</summary>
    internal int Sleeping => _types.Count(type => type.Pool.Asleep);

    /// <summary>
    /// Sets the spawn throttle (0..1, the share of scheduled spawns that happen) of every emitter whose name starts with
    /// <paramref name="namePrefix"/>; uploaded with the next frame. The schedule stays fixed, so the result depends only on
    /// the frame and the throttle sequence (docs/雨淋潮湿.md 8.2).
    /// </summary>
    public void SetThrottle(string namePrefix, float throttle)
    {
        if (_particles == null)
            return;
        throttle = Math.Clamp(throttle, 0f, 1f);
        for (var i = 0; i < Math.Min(_emitters.Length, _particles.Emitters.Count); i++)
        {
            if (!_particles.Emitters[i].Name.StartsWith(namePrefix, StringComparison.Ordinal))
                continue;
            _emitters[i].Throttle = throttle;
        }
    }

    /// <summary>
    /// The same for the one emitter called <paramref name="name"/> (the name of its entity), for a game switching its own
    /// emitters; false when the scene has none of that name. Allocates nothing.
    /// </summary>
    public bool SetShare(string name, float share)
    {
        if (_particles == null)
            return false;
        for (var i = 0; i < Math.Min(_emitters.Length, _particles.Emitters.Count); i++)
        {
            if (!string.Equals(_particles.Emitters[i].Name, name, StringComparison.Ordinal))
                continue;
            _emitters[i].Throttle = Math.Clamp(share, 0f, 1f);
            return true;
        }
        return false;
    }

    /// <summary>Every emitter spawns as its text says again (the rain sets its own with every frame).</summary>
    public void ResetShares()
    {
        if (_particles == null)
            return;
        // the entries after the scene's emitters are the hit types', which spawn by their parents and have no share
        for (var i = 0; i < Math.Min(_emitters.Length, _particles.Emitters.Count); i++)
            _emitters[i].Throttle = 1f;
    }

    /// <summary>
    /// Sets how many particles, as a multiple of the counts in its hit list, the type of the emitter <paramref name="name"/>
    /// spawns where it hits the ground and water, and how large they are there; from the next frame on. At most
    /// <see cref="ParticleEmitter.HitBlocks"/> times as many. Emitters of the same type share it.
    /// </summary>
    public void SetHitScale(string name, Vector2 count, Vector2 size)
    {
        foreach (var pool in _pools)
        {
            if (!HasEmitter(pool, name))
                continue;
            foreach (ref var hit in _emitters.AsSpan(pool.FirstHit, pool.Hits))
                hit.HitScale = new Vector4(count, size.X, size.Y);
            pool.HitBlocks = MathF.Max(count.X, count.Y) > 1f ? pool.MaxHitBlocks : 1;
        }
    }

    public bool HasEmitter(string name)
    {
        foreach (var pool in _pools)
        {
            if (HasEmitter(pool, name))
                return true;
        }
        return false;
    }

    private bool HasEmitter(TypePool pool, string name)
    {
        foreach (var i in pool.Emitters)
        {
            if (_particles!.Emitters[i].Name == name)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Moves emitter <paramref name="index"/> of the scene particles from the next frame on; its rate stays, so
    /// <paramref name="throttle"/> is also how to spawn less. Particles in the air keep falling where they are, but end at
    /// the new <paramref name="floor"/>.
    /// </summary>
    public void Place(int index, Vector3 a, Vector3 b, float floor, float throttle)
    {
        if (index >= _emitters.Length)
            return;
        ref var emitter = ref _emitters[index];
        emitter.ShapeA = a;
        emitter.ShapeB = b;
        emitter.Floor = floor;
        emitter.Throttle = Math.Clamp(throttle, 0f, 1f);
    }

    public void Setup(RenderGraph graph)
    {
        if (_particles == null || _particles.Emitters.All(e => _particles.Capacity(e) == 0))
            return;
        var gpu = graph.Gpu;
        var compute = WGPU.WGPUShaderStage_Compute;
        _bindings = new SceneBindings(graph, _scene, _shadows, "particles");
        _simLayout = GpuHelpers.CreateBindGroupLayout(gpu, "particle_sim.bgl",
        [
            GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.Storage),
            GpuHelpers.BufferLayout(1, compute, WGPUBufferBindingType.ReadOnlyStorage, true),
            GpuHelpers.BufferLayout(2, compute, WGPUBufferBindingType.Uniform, true),
            GpuHelpers.BufferLayout(3, compute, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, compute, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureLayout(5, compute, WGPUTextureSampleType.Depth),
            GpuHelpers.Texture3DLayout(6, compute),
            GpuHelpers.SamplerLayout(7, compute),
            GpuHelpers.BufferLayout(8, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureArrayLayout(9, compute, WGPUTextureSampleType.UnfilterableFloat),
        ]);
        var vertexFragment = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _drawLayout = GpuHelpers.CreateBindGroupLayout(gpu, "particle_draw.bgl",
        [
            GpuHelpers.BufferLayout(0, vertexFragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureLayout(2, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Depth),
            GpuHelpers.BufferLayout(3, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
        ]);
        _liveLayout = GpuHelpers.CreateBindGroupLayout(gpu, "particle_live.bgl", [GpuHelpers.BufferLayout(0, compute, WGPUBufferBindingType.ReadOnlyStorage), GpuHelpers.BufferLayout(1, compute, WGPUBufferBindingType.Storage)]);
        _simPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "particle_sim.layout", [(nint)_bindings.Layout, (nint)_simLayout]);
        _drawPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "particle_draw.layout", [(nint)_drawLayout]);
        _livePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "particle_live.layout", [(nint)_liveLayout]);
        _liveShader = gpu.CreateShader("particle live", ParticleCodegen.LiveSource());
        _live = GpuHelpers.CreateComputePipeline(gpu, "particle live", _livePipelineLayout, _liveShader);
        CreateSceneBuffers(gpu);
        _stepBuffer = gpu.CreateBuffer("particle_steps", (ulong)((MaxSteps + 1) * StepBytes), WGPU.WGPUBufferUsage_Uniform);
    }

    /// <summary>Emitter table (one pool per type, emitters of a type consecutive), wind volumes, colliders, then each type's pool and pipelines.</summary>
    private void CreateSceneBuffers(GpuDevice gpu)
    {
        var particles = _particles!;
        var emitters = new List<GpuParticleEmitter>(particles.Emitters.Count);
        var pools = new Dictionary<string, List<GpuParticle>>(StringComparer.Ordinal);
        for (var i = 0; i < particles.Emitters.Count; i++)
        {
            var emitter = particles.Emitters[i];
            var type = particles.Types[emitter.Type];
            if (!pools.TryGetValue(emitter.Type, out var pool))
                pools[emitter.Type] = pool = [];
            var capacity = particles.Capacity(emitter);
            emitters.Add(new GpuParticleEmitter
            {
                ShapeA = emitter.A,
                Shape = (uint)emitter.Shape,
                ShapeB = emitter.B,
                First = (uint)pool.Count,
                Rate = emitter.Rate,
                Capacity = (uint)capacity,
                Seed = particles.EmitterSeed(emitter),
                Row = ResolveRow(type),
                Brightness = emitter.Brightness,
                Enabled = capacity > 0 ? 1u : 0u,
                Period = (float)ParticleClock.Period((uint)capacity),
                Generations = ParticleClock.Generations((uint)capacity),
                Throttle = 1f,
                Floor = emitter.Floor,
            });
            for (var k = 0; k < capacity; k++)
                pool.Add(new GpuParticle { Emitter = (uint)i });
        }
        foreach (var (name, pool) in pools.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pool.Count > 0)
                CreateTypes(gpu, particles.Types[name], pool, emitters, [.. Enumerable.Range(0, particles.Emitters.Count).Where(i => particles.Emitters[i].Type == name)]);
        }
        _liveHeads = gpu.CreateBuffer("particle_live_heads", (ulong)(Math.Max(_types.Count, 1) * sizeof(GpuLiveParticles)), WGPU.WGPUBufferUsage_CopySrc);
        _emitters = [.. emitters];
        _silent = [.. emitters];
        _emitterBytes = (ulong)(_emitters.Length * sizeof(GpuParticleEmitter));
        _emitterStride = (_emitterBytes + StepBytes - 1) / StepBytes * StepBytes;
        _emitterBuffer = gpu.CreateBuffer("particle_emitters", (ulong)(MaxSteps + 1) * _emitterStride, WGPU.WGPUBufferUsage_Storage);
        var winds = particles.Winds.Select(w => new GpuWindVolume { Center = w.Center, Shape = (uint)w.Shape, Extent = w.Extent, Falloff = w.Falloff, Velocity = w.Velocity, Turbulence = w.Turbulence }).DefaultIfEmpty(default(GpuWindVolume)).ToArray();
        _windBuffer = gpu.CreateBuffer<GpuWindVolume>("particle_winds", winds, WGPU.WGPUBufferUsage_Storage);
        _windBytes = (ulong)(winds.Length * sizeof(GpuWindVolume));
        var colliders = particles.Colliders.Select(c => new GpuParticleCollider { A = c.A, Kind = (uint)c.Kind, B = c.B }).DefaultIfEmpty(default(GpuParticleCollider)).ToArray();
        _colliderBuffer = gpu.CreateBuffer<GpuParticleCollider>("particle_colliders", colliders, WGPU.WGPUBufferUsage_Storage);
        _colliderBytes = (ulong)(colliders.Length * sizeof(GpuParticleCollider));
    }

    /// <summary>
    /// The pool and pipelines of <paramref name="type"/>, then those of the types in its hit list, whose slots follow in the
    /// same buffer (the storage buffers of the simulation are at the device limit): the type's slots, one hit record per
    /// slot, then the slots of each listed type.
    /// </summary>
    private void CreateTypes(GpuDevice gpu, ParticleType type, List<GpuParticle> pool, List<GpuParticleEmitter> emitters, int[] own)
    {
        var slots = pool.Count;
        var hits = type.Hits;
        if (hits.Count > 0)
            pool.AddRange(new GpuParticle[slots]);
        var firsts = new int[hits.Count];
        var firstHit = emitters.Count;
        var blocks = own.Max(i => _particles!.Emitters[i].HitBlocks);
        for (var h = 0; h < hits.Count; h++)
        {
            // Bound on its own for drawing, so it starts at a storage buffer offset.
            firsts[h] = (pool.Count + SlotAlignment - 1) / SlotAlignment * SlotAlignment;
            pool.AddRange(new GpuParticle[firsts[h] - pool.Count]);
            pool.AddRange(Enumerable.Repeat(new GpuParticle { Emitter = (uint)emitters.Count }, slots * hits[h].Count * blocks));
            emitters.Add(new GpuParticleEmitter { Seed = _particles!.HitSeed(type, hits[h]), Row = ResolveRow(hits[h].Type), Brightness = 1f, Floor = ParticleEmitter.NoFloor, HitScale = Vector4.One });
        }
        var buffer = gpu.CreateBuffer<GpuParticle>($"particles.{type.Name}", pool.ToArray(), WGPU.WGPUBufferUsage_Storage);
        // Steps until the last particle and what it hit are gone, with some to spare for rounding.
        var life = type.MaxLifetime + hits.Select(hit => hit.Type.MaxLifetime).DefaultIfEmpty(0f).Max();
        var shared = new TypePool(buffer, own, slots, (int)MathF.Ceiling(life * ParticleClock.StepsPerSecond) + 8, firstHit, hits.Count, blocks);
        _pools.Add(shared);
        // The parent first: its hits of a step are spawned in the same frame.
        _types.Add(CreateType(gpu, type, type.Name, ParticleCodegen.SimulationSource(type, hits.Count > 0 ? slots : 0), shared, pool.Count, 0, slots));
        for (var h = 0; h < hits.Count; h++)
        {
            var (hit, count, on) = hits[h];
            _types.Add(CreateType(gpu, hit, $"{type.Name}.{hit.Name}", ParticleCodegen.HitSimulationSource(hit, slots, firsts[h], slots * count * blocks, count, on), shared, pool.Count, firsts[h], slots * count * blocks, count));
        }
    }

    private uint ResolveRow(ParticleType type)
    {
        var row = type.LightRow;
        if (row == ParticleType.AtmosphereRow)
            return GpuParticleEmitter.AtmosphereRow;
        var palette = _scene.Scene.PaletteOpen;
        var found = palette.FindRow(row) ?? throw new FormatException($"{type.Source}: render.light.row: palette '{palette.Name}' has no row '{row}'");
        return (uint)found.Index;
    }

    private TypeResources CreateType(GpuDevice gpu, ParticleType type, string name, string simSource, TypePool pool, int poolSlots, int first, int slots, int hitCount = 0)
    {
        var drawSource = ParticleCodegen.DrawSource(type);
        WriteGenerated(name + ".sim.wgsl", simSource);
        WriteGenerated(name + ".draw.wgsl", drawSource);
        var resources = new TypeResources(name, pool, poolSlots, first, slots, hitCount, type.IsWave)
        {
            SimShader = gpu.CreateShader($"particle {name} sim", simSource),
            DrawShader = gpu.CreateShader($"particle {name} draw", drawSource),
            Live = gpu.CreateBuffer($"particles.{name}.live", LiveBytes(slots), WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_Indirect),
        };
        resources.LiveGroup = (nint)GpuHelpers.CreateBindGroup(gpu, $"particle {name} live.bg", _liveLayout,
        [
            GpuHelpers.BufferEntry(0, pool.Buffer, (ulong)(slots * sizeof(GpuParticle)), (ulong)(first * sizeof(GpuParticle))),
            GpuHelpers.BufferEntry(1, resources.Live, LiveBytes(slots)),
        ]);
        resources.Sim = GpuHelpers.CreateComputePipeline(gpu, $"particle {name} sim", _simPipelineLayout, resources.SimShader);
        resources.Draw = CreateDrawPipeline(gpu, $"particle {name} draw", _drawPipelineLayout, resources.DrawShader, LightingPass.OutputFormat, type.IsWave);
        return resources;
    }

    private static ulong LiveBytes(int slots) => (ulong)(sizeof(GpuLiveParticles) + slots * sizeof(uint));

    /// <summary>Writes a generated shader to <see cref="ParticleScene.GeneratedDirectory"/> when its content changed.</summary>
    private void WriteGenerated(string fileName, string source)
    {
        var directory = _particles!.GeneratedDirectory;
        if (directory == null)
            return;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        var bytes = Encoding.UTF8.GetBytes(source);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            return;
        File.WriteAllBytes(path, bytes);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (_types.Count == 0)
            return;
        var graph = context.Graph;
        var gpu = graph.Gpu;
        if (_generation != graph.Generation || _froxelGeneration != _froxels.Generation)
            RebuildGroups(graph);
        // No step on a frame that came early: the pools are drawn as the last step left them.
        var steps = _clock.Steps;
        if (!_prewarmed)
        {
            steps += PrewarmSteps;
            _prewarmed = true;
        }
        if (steps > 0 && PutToSleepOrWake(steps))
            WriteWakeStep(gpu);
        for (var k = 0; k < steps; k++)
        {
            WriteStep(gpu, k, _frame, k == steps - 1, _emitters);
            _frame++;
        }

        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.ParticleBegin, GpuTimer.ParticleSimEnd);
        if (steps > 0)
            ResetLive(gpu, context.Encoder);
        var compute = GpuHelpers.BeginComputePass(context.Encoder, "particle_sim"u8, timestamps);
        WGPU.ComputePassEncoderSetBindGroup(compute, 0, _bindings!.Group(graph), 0, null);
        // Dynamic offsets in binding order: the step's emitter table copy, then its step uniform.
        var offsets = stackalloc uint[2];
        foreach (var type in _types)
        {
            if (type.Pool.Asleep)
                continue;
            WGPU.ComputePassEncoderSetPipeline(compute, type.Sim);
            if (type.Pool.Wakes && steps > 0 && !type.IsHit)
            {
                offsets[0] = (uint)(WakeStep * _emitterStride);
                offsets[1] = WakeStep * StepBytes;
                WGPU.ComputePassEncoderSetBindGroup(compute, 1, (WGPUBindGroupImpl*)type.SimGroup, 2, offsets);
                WGPU.ComputePassEncoderDispatchWorkgroups(compute, GpuHelpers.Groups(type.UsedSlots, WorkgroupSize), 1, 1);
            }
            for (var k = 0; k < steps; k++)
            {
                offsets[0] = (uint)((ulong)k * _emitterStride);
                offsets[1] = (uint)(k * StepBytes);
                WGPU.ComputePassEncoderSetBindGroup(compute, 1, (WGPUBindGroupImpl*)type.SimGroup, 2, offsets);
                WGPU.ComputePassEncoderDispatchWorkgroups(compute, GpuHelpers.Groups(type.UsedSlots, WorkgroupSize), 1, 1);
            }
        }
        if (steps > 0)
            ListLive(compute);
        GpuHelpers.EndComputePass(compute);

        timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, GpuTimer.ParticleEnd);
        var attachment = new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(context.Encoder, "particle_draw"u8, [attachment], null, timestamps);
        foreach (var type in _types)
        {
            if (!type.Pool.Asleep)
                Draw(pass, type, type.DrawGroup);
        }
        GpuHelpers.EndPass(pass);
    }

    /// <summary>
    /// Empties the lists. By a copy among the commands of the frame: a write to them would come before all of these, and
    /// <see cref="DrawView"/>, which is encoded earlier, still draws the lists of the last frame.
    /// </summary>
    private void ResetLive(GpuDevice gpu, WGPUCommandEncoderImpl* encoder)
    {
        for (var i = 0; i < _types.Count; i++)
        {
            var type = _types[i];
            if (type.Pool.Asleep)
                continue;
            var head = new GpuLiveParticles { VertexCount = 6, Used = (uint)type.UsedSlots };
            var offset = (ulong)(i * sizeof(GpuLiveParticles));
            gpu.Write(_liveHeads, offset, new ReadOnlySpan<GpuLiveParticles>(ref head));
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, _liveHeads, offset, type.Live, 0, (ulong)sizeof(GpuLiveParticles));
        }
    }

    /// <summary>
    /// Lists what the draws of this frame, and of those without a step after it, show. After all simulations, because the
    /// types of a hit list lie in the buffer of their parent.
    /// </summary>
    private void ListLive(WGPUComputePassEncoderImpl* compute)
    {
        WGPU.ComputePassEncoderSetPipeline(compute, _live);
        foreach (var type in _types)
        {
            if (type.Pool.Asleep)
                continue;
            WGPU.ComputePassEncoderSetBindGroup(compute, 0, (WGPUBindGroupImpl*)type.LiveGroup, 0, null);
            WGPU.ComputePassEncoderDispatchWorkgroups(compute, GpuHelpers.Groups(type.UsedSlots, WorkgroupSize), 1, 1);
        }
    }

    /// <summary>Writes step <paramref name="slot"/> of the frame and its copy of the emitter table, the spawn clocks set to <paramref name="frame"/>.</summary>
    private void WriteStep(GpuDevice gpu, int slot, uint frame, bool shade, GpuParticleEmitter[] emitters)
    {
        var step = new GpuParticleStep
        {
            Frame = frame,
            Time = frame * StepSeconds,
            Dt = StepSeconds,
            Shade = shade ? 1u : 0u,
            WindCount = (uint)_particles!.Winds.Count,
            ColliderCount = (uint)_particles.Colliders.Count,
        };
        if (_scene.Scene.Water is { } water)
            step.Water = new Vector4(water.Center, water.Size * 0.5f, water.Level);
        gpu.Write(_stepBuffer, (ulong)(slot * StepBytes), new ReadOnlySpan<GpuParticleStep>(ref step));
        for (var i = 0; i < _particles.Emitters.Count; i++)
        {
            var clock = ParticleClock.At(frame, emitters[i].Rate, emitters[i].Capacity);
            emitters[i].Cycles = clock.Cycles;
            emitters[i].Wraps = clock.Wraps;
        }
        gpu.Write(_emitterBuffer, (ulong)slot * _emitterStride, new ReadOnlySpan<GpuParticleEmitter>(emitters));
    }

    /// <summary>
    /// The step before this frame's, with nothing spawning: it brings the slots of the emitters that slept to the generation
    /// they would have passed over awake, so that waking up changes nothing. It leaves out the emitters that were awake.
    /// </summary>
    private void WriteWakeStep(GpuDevice gpu)
    {
        _emitters.CopyTo(_silent, 0);
        foreach (ref var emitter in _silent.AsSpan())
        {
            emitter.Throttle = 0f;
            emitter.Enabled = GpuParticleEmitter.LeftOut;
        }
        foreach (var pool in _pools)
        {
            for (var k = pool.AwakeBefore; k < pool.Awake; k++)
                _silent[pool.Emitters[k]].Enabled = _emitters[pool.Emitters[k]].Enabled;
        }
        WriteStep(gpu, WakeStep, _frame - 1, true, _silent);
    }

    /// <summary>Decides for a frame of <paramref name="steps"/> steps which emitters run. True when one wakes up that missed steps.</summary>
    private bool PutToSleepOrWake(int steps)
    {
        var wakes = false;
        foreach (var pool in _pools)
        {
            var awake = 0;
            for (var k = 0; k < pool.Emitters.Length; k++)
            {
                var spawns = KeepAwake || _emitters[pool.Emitters[k]].Throttle > 0f;
                if (spawns || pool.QuietSteps[k] < pool.LastingSteps)
                    awake = k + 1;
                pool.QuietSteps[k] = spawns ? 0 : Math.Min(pool.QuietSteps[k], pool.LastingSteps) + steps;
            }
            pool.AwakeBefore = pool.Awake;
            pool.Awake = awake;
            pool.UsedSlots = 0;
            if (awake > 0)
                pool.UsedSlots = (int)(_emitters[pool.Emitters[awake - 1]].First + _emitters[pool.Emitters[awake - 1]].Capacity);
            wakes |= pool.Wakes;
        }
        return wakes;
    }

    /// <summary>
    /// Draws the pools, as the last simulated frame left them, over the fogged picture of an extra view
    /// (<see cref="PlanarReflection"/>) with the frame uniforms that are in place now.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    internal void DrawView(in PassContext context)
    {
        if (_types.Count == 0)
            return;
        var graph = context.Graph;
        if (_viewGraph != graph || _viewGeneration != graph.Generation)
        {
            foreach (var type in _types)
            {
                type.ReleaseViewGroup();
                type.ViewGroup = CreateDrawGroup(graph, type);
            }
            _viewGraph = graph;
            _viewGeneration = graph.Generation;
        }
        var attachment = new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(context.Encoder, "particle_draw.view"u8, [attachment], null, context.SpanWrites());
        foreach (var type in _types)
        {
            // Waves shade the water itself, which the view does not have.
            if (!type.Pool.Asleep && !type.IsWave)
                Draw(pass, type, type.ViewGroup);
        }
        GpuHelpers.EndPass(pass);
    }

    private static void Draw(WGPURenderPassEncoderImpl* pass, TypeResources type, nint group)
    {
        WGPU.RenderPassEncoderSetPipeline(pass, type.Draw);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)group, 0, null);
        WGPU.RenderPassEncoderDrawIndirect(pass, type.Live, 0);
    }

    private nint CreateDrawGroup(RenderGraph graph, TypeResources type) => (nint)GpuHelpers.CreateBindGroup(graph.Gpu, $"particle {type.Name} draw.bg", _drawLayout,
    [
        GpuHelpers.BufferEntry(0, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
        GpuHelpers.BufferEntry(1, type.Pool.Buffer, (ulong)(type.Slots * sizeof(GpuParticle)), (ulong)(type.First * sizeof(GpuParticle))),
        GpuHelpers.TextureEntry(2, graph.Texture(Depth).View),
        GpuHelpers.BufferEntry(3, type.Live, LiveBytes(type.Slots)),
    ]);

    private void RebuildGroups(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var depth = graph.Texture(Depth).View;
        var integrated = _froxels.IntegratedView;
        foreach (var type in _types)
        {
            type.ReleaseGroups();
            type.SimGroup = (nint)GpuHelpers.CreateBindGroup(gpu, $"particle {type.Name} sim.bg", _simLayout,
            [
                GpuHelpers.BufferEntry(0, type.Pool.Buffer, (ulong)(type.PoolSlots * sizeof(GpuParticle))),
                GpuHelpers.BufferEntry(1, _emitterBuffer, _emitterBytes),
                GpuHelpers.BufferEntry(2, _stepBuffer, (ulong)sizeof(GpuParticleStep)),
                GpuHelpers.BufferEntry(3, _windBuffer, _windBytes),
                GpuHelpers.BufferEntry(4, _colliderBuffer, _colliderBytes),
                GpuHelpers.TextureEntry(5, depth),
                GpuHelpers.TextureEntry(6, integrated),
                GpuHelpers.SamplerEntry(7, _froxels.Sampler),
                GpuHelpers.BufferEntry(8, _rain.UniformBuffer, (ulong)sizeof(RainUniforms)),
                GpuHelpers.TextureEntry(9, _rain.Texture.View),
            ]);
            type.DrawGroup = CreateDrawGroup(graph, type);
        }
        _generation = graph.Generation;
        _froxelGeneration = _froxels.Generation;
    }

    /// <summary>
    /// Render pipeline vs_main / fs_main, triangle list, no culling, no depth, alpha += source and color += source, or color
    /// *= 1 + source for <paramref name="shades"/>.
    /// </summary>
    private static WGPURenderPipelineImpl* CreateDrawPipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, WGPUTextureFormat format, bool shades)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var add = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.One };
        var blend = new WGPUBlendState { color = add, alpha = add };
        if (shades)
            blend.color.srcFactor = WGPUBlendFactor.Dst;
        var target = new WGPUColorTargetState { format = format, writeMask = WGPU.WGPUColorWriteMask_All, blend = &blend };
        fixed (byte* labelPtr = labelBytes)
        {
            var fragment = new WGPUFragmentState { module = shader, entryPoint = WgpuUtil.Str("fs_main"u8), targetCount = 1, targets = &target };
            var descriptor = new WGPURenderPipelineDescriptor
            {
                label = new WGPUStringView { data = (sbyte*)labelPtr, length = (nuint)labelBytes.Length },
                layout = layout,
                vertex = new WGPUVertexState { module = shader, entryPoint = WgpuUtil.Str("vs_main"u8) },
                primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
                multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
                fragment = &fragment,
            };
            var errors = gpu.ErrorCount;
            var pipeline = WGPU.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            gpu.ThrowIfNewErrors(errors, $"pipeline '{label}'");
            return pipeline;
        }
    }

    public void Dispose()
    {
        foreach (var type in _types)
            type.Dispose();
        _types.Clear();
        foreach (var pool in _pools)
            WGPU.BufferRelease(pool.Buffer);
        _pools.Clear();
        if (_emitterBuffer != null)
            WGPU.BufferRelease(_emitterBuffer);
        if (_stepBuffer != null)
            WGPU.BufferRelease(_stepBuffer);
        if (_liveHeads != null)
            WGPU.BufferRelease(_liveHeads);
        if (_windBuffer != null)
            WGPU.BufferRelease(_windBuffer);
        if (_colliderBuffer != null)
            WGPU.BufferRelease(_colliderBuffer);
        if (_simPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_simPipelineLayout);
        if (_drawPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_drawPipelineLayout);
        if (_live != null)
            WGPU.ComputePipelineRelease(_live);
        if (_liveShader != null)
            WGPU.ShaderModuleRelease(_liveShader);
        if (_livePipelineLayout != null)
            WGPU.PipelineLayoutRelease(_livePipelineLayout);
        if (_liveLayout != null)
            WGPU.BindGroupLayoutRelease(_liveLayout);
        if (_simLayout != null)
            WGPU.BindGroupLayoutRelease(_simLayout);
        if (_drawLayout != null)
            WGPU.BindGroupLayoutRelease(_drawLayout);
        _bindings?.Dispose();
        _emitterBuffer = null;
        _stepBuffer = null;
        _liveHeads = null;
        _windBuffer = null;
        _colliderBuffer = null;
        _simPipelineLayout = null;
        _drawPipelineLayout = null;
        _simLayout = null;
        _drawLayout = null;
        _live = null;
        _liveShader = null;
        _livePipelineLayout = null;
        _liveLayout = null;
        _bindings = null;
    }

    /// <summary>
    /// The buffer of a type with emitters and the types of its hit list, which sleep and wake together: where no emitter
    /// has spawned for as long as the last particles last, there is nothing to simulate or draw. The slots of the emitters
    /// follow each other, and so do those of what they hit: the ones after the last emitter awake are left out.
    /// </summary>
    private sealed class TypePool(WGPUBufferImpl* buffer, int[] emitters, int slots, int lastingSteps, int firstHit, int hits, int maxHitBlocks)
    {
        public WGPUBufferImpl* Buffer { get; } = buffer;

        /// <summary>Indices of its emitters in the emitter table, in the order of their slots.</summary>
        public int[] Emitters { get; } = emitters;

        /// <summary>First index in the emitter table of the types of its hit list, and their number.</summary>
        public int FirstHit { get; } = firstHit;
        public int Hits { get; } = hits;
        public int MaxHitBlocks { get; } = maxHitBlocks;
        /// <summary>Blocks of slots of those types in use (<see cref="SetHitScale"/>).</summary>
        public int HitBlocks = 1;

        /// <summary>Steps after the last spawn in which something may still live.</summary>
        public int LastingSteps { get; } = lastingSteps;

        /// <summary>Per emitter the steps since the last one that could spawn. An untouched pool is empty.</summary>
        public int[] QuietSteps { get; } = [.. emitters.Select(_ => lastingSteps)];

        /// <summary>The emitters that run now, up to the last one that spawns or has particles, and those of the frame before.</summary>
        public int Awake = emitters.Length;
        public int AwakeBefore = emitters.Length;

        /// <summary>Slots of the <see cref="Awake"/> emitters.</summary>
        public int UsedSlots = slots;

        public bool Asleep => Awake == 0;

        /// <summary>Emitters run again this frame after steps they left out.</summary>
        public bool Wakes => Awake > AwakeBefore;
    }

    /// <summary>GPU objects of one particle type: its slots in a pool, generated shaders, pipelines and bind groups.</summary>
    private sealed class TypeResources(string name, TypePool pool, int poolSlots, int first, int slots, int hitCount, bool isWave) : IDisposable
    {
        public string Name { get; } = name;

        /// <summary>Slots of the whole buffer, which the simulation binds.</summary>
        public int PoolSlots { get; } = poolSlots;

        /// <summary>First of its own slots, which the drawing binds.</summary>
        public int First { get; } = first;

        public int Slots { get; } = slots;

        /// <summary>In the hit list of the type that owns the pool.</summary>
        public bool IsHit => hitCount > 0;

        /// <summary>The slots to simulate and draw now.</summary>
        public int UsedSlots
        {
            get
            {
                if (!IsHit)
                    return Pool.UsedSlots;
                // The blocks follow each other whole.
                return Pool.HitBlocks > 1 ? Slots : Pool.UsedSlots * hitCount;
            }
        }

        public bool IsWave { get; } = isWave;

        /// <summary>Owned by the pass (<see cref="_pools"/>).</summary>
        public TypePool Pool { get; } = pool;

        public WGPUShaderModuleImpl* SimShader;
        public WGPUShaderModuleImpl* DrawShader;
        public WGPUComputePipelineImpl* Sim;
        public WGPURenderPipelineImpl* Draw;
        /// <summary>The slots to draw: a <see cref="GpuLiveParticles"/>, then the list.</summary>
        public WGPUBufferImpl* Live;
        public nint LiveGroup;
        public nint SimGroup;
        public nint DrawGroup;
        public nint ViewGroup;

        public void ReleaseViewGroup()
        {
            if (ViewGroup != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)ViewGroup);
            ViewGroup = 0;
        }

        public void ReleaseGroups()
        {
            if (SimGroup != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)SimGroup);
            if (DrawGroup != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)DrawGroup);
            SimGroup = 0;
            DrawGroup = 0;
        }

        public void Dispose()
        {
            ReleaseGroups();
            ReleaseViewGroup();
            if (LiveGroup != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)LiveGroup);
            if (Live != null)
                WGPU.BufferRelease(Live);
            LiveGroup = 0;
            Live = null;
            if (Sim != null)
                WGPU.ComputePipelineRelease(Sim);
            if (Draw != null)
                WGPU.RenderPipelineRelease(Draw);
            if (SimShader != null)
                WGPU.ShaderModuleRelease(SimShader);
            if (DrawShader != null)
                WGPU.ShaderModuleRelease(DrawShader);
            Sim = null;
            Draw = null;
            SimShader = null;
            DrawShader = null;
        }
    }
}
