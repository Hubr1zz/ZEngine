using System.Numerics;
using System.Text;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Frame step Particles (D23): an engine render feature at <see cref="RenderStage.Forward"/>, after the water. One timed compute pass runs the generated simulation shader of
/// every particle type over its fixed pool (spawn by a fixed schedule, update, collide with the depth buffer and the
/// scene colliders, then the shared light sampling into the particle color); the first frame after setup first runs
/// <see cref="PrewarmSteps"/> steps so the pools start filled. Then one render pass draws every pool additively into
/// <c>hdr.fog</c> (no sorting; TAA resolves it afterwards, see particle_draw.wgsl for the reactive weight). The clock
/// is the pass's own step counter at 60 Hz (spawn times from the per-emitter double-precision ParticleClock, so long
/// runs stay exact); a frame runs <see cref="RenderClock.Steps"/> steps: one without a host time, so headless reruns
/// with the same seed give the same frames, otherwise as many as the real time asks for. Presentation
/// only (D10): no readback; the simulation state never leaves the GPU. Without scene particles the pass does nothing.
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

    private const string Depth = "depth";

    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly RainResources _rain;
    private readonly List<TypeResources> _types = [];
    private readonly ParticleScene? _particles;
    private readonly RenderClock _clock;
    private SceneBindings? _bindings;
    private WGPUBindGroupLayoutImpl* _simLayout;
    private WGPUBindGroupLayoutImpl* _drawLayout;
    private WGPUPipelineLayoutImpl* _simPipelineLayout;
    private WGPUPipelineLayoutImpl* _drawPipelineLayout;
    private WGPUBufferImpl* _emitterBuffer;
    private WGPUBufferImpl* _stepBuffer;
    private WGPUBufferImpl* _windBuffer;
    private WGPUBufferImpl* _colliderBuffer;
    private ulong _emitterBytes;
    private ulong _windBytes;
    private ulong _colliderBytes;
    /// <summary>The emitter table; its clock fields are set and the table uploaded for every step (no allocation).</summary>
    private GpuParticleEmitter[] _emitters = [];
    /// <summary>Bytes between the per-step copies of the emitter table (dynamic offset alignment).</summary>
    private ulong _emitterStride;
    private int _generation = -1;
    private int _froxelGeneration = -1;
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

    /// <summary>Pool slots of all types (every slot is simulated and drawn each frame, live or not).</summary>
    public int Slots => _types.Sum(t => t.Slots);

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
        for (var i = 0; i < _emitters.Length; i++)
        {
            if (!_particles.Emitters[i].Name.StartsWith(namePrefix, StringComparison.Ordinal))
                continue;
            _emitters[i].Throttle = throttle;
        }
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
        ]);
        _simPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "particle_sim.layout", [(nint)_bindings.Layout, (nint)_simLayout]);
        _drawPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "particle_draw.layout", [(nint)_drawLayout]);
        CreateSceneBuffers(gpu);
        _stepBuffer = gpu.CreateBuffer("particle_steps", (ulong)(MaxSteps * StepBytes), WGPU.WGPUBufferUsage_Uniform);
    }

    /// <summary>Emitter table (one pool per type, emitters of a type consecutive), wind volumes, colliders, then each type's pool and pipelines.</summary>
    private void CreateSceneBuffers(GpuDevice gpu)
    {
        var particles = _particles!;
        var emitters = new GpuParticleEmitter[particles.Emitters.Count];
        var pools = new Dictionary<string, List<GpuParticle>>(StringComparer.Ordinal);
        for (var i = 0; i < particles.Emitters.Count; i++)
        {
            var emitter = particles.Emitters[i];
            var type = particles.Types[emitter.Type];
            if (!pools.TryGetValue(emitter.Type, out var pool))
                pools[emitter.Type] = pool = [];
            var capacity = particles.Capacity(emitter);
            emitters[i] = new GpuParticleEmitter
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
            };
            for (var k = 0; k < capacity; k++)
                pool.Add(new GpuParticle { Emitter = (uint)i });
        }
        _emitters = emitters;
        _emitterBytes = (ulong)(Math.Max(emitters.Length, 1) * sizeof(GpuParticleEmitter));
        _emitterStride = (_emitterBytes + StepBytes - 1) / StepBytes * StepBytes;
        _emitterBuffer = gpu.CreateBuffer("particle_emitters", (ulong)MaxSteps * _emitterStride, WGPU.WGPUBufferUsage_Storage);
        var winds = particles.Winds.Select(w => new GpuWindVolume { Center = w.Center, Shape = (uint)w.Shape, Extent = w.Extent, Falloff = w.Falloff, Velocity = w.Velocity, Turbulence = w.Turbulence }).DefaultIfEmpty(default(GpuWindVolume)).ToArray();
        _windBuffer = gpu.CreateBuffer<GpuWindVolume>("particle_winds", winds, WGPU.WGPUBufferUsage_Storage);
        _windBytes = (ulong)(winds.Length * sizeof(GpuWindVolume));
        var colliders = particles.Colliders.Select(c => new GpuParticleCollider { A = c.A, Kind = (uint)c.Kind, B = c.B }).DefaultIfEmpty(default(GpuParticleCollider)).ToArray();
        _colliderBuffer = gpu.CreateBuffer<GpuParticleCollider>("particle_colliders", colliders, WGPU.WGPUBufferUsage_Storage);
        _colliderBytes = (ulong)(colliders.Length * sizeof(GpuParticleCollider));
        foreach (var (name, pool) in pools.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pool.Count == 0)
                continue;
            _types.Add(CreateType(gpu, particles.Types[name], pool.ToArray()));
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

    private TypeResources CreateType(GpuDevice gpu, ParticleType type, GpuParticle[] pool)
    {
        var simSource = ParticleCodegen.SimulationSource(type);
        var drawSource = ParticleCodegen.DrawSource(type);
        WriteGenerated(type.Name + ".sim.wgsl", simSource);
        WriteGenerated(type.Name + ".draw.wgsl", drawSource);
        var resources = new TypeResources(type, pool.Length)
        {
            Pool = gpu.CreateBuffer<GpuParticle>($"particles.{type.Name}", pool, WGPU.WGPUBufferUsage_Storage),
            SimShader = gpu.CreateShader($"particle {type.Name} sim", simSource),
            DrawShader = gpu.CreateShader($"particle {type.Name} draw", drawSource),
        };
        resources.Sim = GpuHelpers.CreateComputePipeline(gpu, $"particle {type.Name} sim", _simPipelineLayout, resources.SimShader);
        resources.Draw = CreateAdditivePipeline(gpu, $"particle {type.Name} draw", _drawPipelineLayout, resources.DrawShader, LightingPass.OutputFormat);
        return resources;
    }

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
        for (var k = 0; k < steps; k++)
        {
            var step = new GpuParticleStep
            {
                Frame = _frame,
                Time = _frame * StepSeconds,
                Dt = StepSeconds,
                Shade = k == steps - 1 ? 1u : 0u,
                WindCount = (uint)_particles!.Winds.Count,
                ColliderCount = (uint)_particles.Colliders.Count,
            };
            gpu.Write(_stepBuffer, (ulong)(k * StepBytes), new ReadOnlySpan<GpuParticleStep>(ref step));
            for (var i = 0; i < _emitters.Length; i++)
            {
                var clock = ParticleClock.At(_frame, _emitters[i].Rate, _emitters[i].Capacity);
                _emitters[i].Cycles = clock.Cycles;
                _emitters[i].Wraps = clock.Wraps;
            }
            gpu.Write(_emitterBuffer, (ulong)k * _emitterStride, new ReadOnlySpan<GpuParticleEmitter>(_emitters));
            _frame++;
        }

        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.ParticleBegin, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED);
        var compute = GpuHelpers.BeginComputePass(context.Encoder, "particle_sim"u8, timestamps);
        WGPU.ComputePassEncoderSetBindGroup(compute, 0, _bindings!.Group(graph), 0, null);
        // Dynamic offsets in binding order: the step's emitter table copy, then its step uniform.
        var offsets = stackalloc uint[2];
        foreach (var type in _types)
        {
            WGPU.ComputePassEncoderSetPipeline(compute, type.Sim);
            for (var k = 0; k < steps; k++)
            {
                offsets[0] = (uint)((ulong)k * _emitterStride);
                offsets[1] = (uint)(k * StepBytes);
                WGPU.ComputePassEncoderSetBindGroup(compute, 1, (WGPUBindGroupImpl*)type.SimGroup, 2, offsets);
                WGPU.ComputePassEncoderDispatchWorkgroups(compute, GpuHelpers.Groups(type.Slots, WorkgroupSize), 1, 1);
            }
        }
        GpuHelpers.EndComputePass(compute);

        timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, GpuTimer.ParticleEnd);
        var attachment = new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(context.Encoder, "particle_draw"u8, [attachment], null, timestamps);
        foreach (var type in _types)
        {
            WGPU.RenderPassEncoderSetPipeline(pass, type.Draw);
            WGPU.RenderPassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)type.DrawGroup, 0, null);
            WGPU.RenderPassEncoderDraw(pass, 6, (uint)type.Slots, 0, 0);
        }
        GpuHelpers.EndPass(pass);
    }

    private void RebuildGroups(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var depth = graph.Texture(Depth).View;
        var integrated = _froxels.IntegratedView;
        foreach (var type in _types)
        {
            type.ReleaseGroups();
            type.SimGroup = (nint)GpuHelpers.CreateBindGroup(gpu, $"particle {type.Type.Name} sim.bg", _simLayout,
            [
                GpuHelpers.BufferEntry(0, type.Pool, (ulong)(type.Slots * sizeof(GpuParticle))),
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
            type.DrawGroup = (nint)GpuHelpers.CreateBindGroup(gpu, $"particle {type.Type.Name} draw.bg", _drawLayout,
            [
                GpuHelpers.BufferEntry(0, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
                GpuHelpers.BufferEntry(1, type.Pool, (ulong)(type.Slots * sizeof(GpuParticle))),
                GpuHelpers.TextureEntry(2, depth),
            ]);
        }
        _generation = graph.Generation;
        _froxelGeneration = _froxels.Generation;
    }

    /// <summary>Render pipeline vs_main / fs_main, triangle list, no culling, no depth, color += source (one, one) on every channel.</summary>
    private static WGPURenderPipelineImpl* CreateAdditivePipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, WGPUTextureFormat format)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var add = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.One };
        var blend = new WGPUBlendState { color = add, alpha = add };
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
        if (_emitterBuffer != null)
            WGPU.BufferRelease(_emitterBuffer);
        if (_stepBuffer != null)
            WGPU.BufferRelease(_stepBuffer);
        if (_windBuffer != null)
            WGPU.BufferRelease(_windBuffer);
        if (_colliderBuffer != null)
            WGPU.BufferRelease(_colliderBuffer);
        if (_simPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_simPipelineLayout);
        if (_drawPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_drawPipelineLayout);
        if (_simLayout != null)
            WGPU.BindGroupLayoutRelease(_simLayout);
        if (_drawLayout != null)
            WGPU.BindGroupLayoutRelease(_drawLayout);
        _bindings?.Dispose();
        _emitterBuffer = null;
        _stepBuffer = null;
        _windBuffer = null;
        _colliderBuffer = null;
        _simPipelineLayout = null;
        _drawPipelineLayout = null;
        _simLayout = null;
        _drawLayout = null;
        _bindings = null;
    }

    /// <summary>GPU objects of one particle type: its pool, generated shaders, pipelines and bind groups.</summary>
    private sealed class TypeResources(ParticleType type, int slots) : IDisposable
    {
        public ParticleType Type { get; } = type;

        public int Slots { get; } = slots;

        public WGPUBufferImpl* Pool;
        public WGPUShaderModuleImpl* SimShader;
        public WGPUShaderModuleImpl* DrawShader;
        public WGPUComputePipelineImpl* Sim;
        public WGPURenderPipelineImpl* Draw;
        public nint SimGroup;
        public nint DrawGroup;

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
            if (Sim != null)
                WGPU.ComputePipelineRelease(Sim);
            if (Draw != null)
                WGPU.RenderPipelineRelease(Draw);
            if (SimShader != null)
                WGPU.ShaderModuleRelease(SimShader);
            if (DrawShader != null)
                WGPU.ShaderModuleRelease(DrawShader);
            if (Pool != null)
                WGPU.BufferRelease(Pool);
            Sim = null;
            Draw = null;
            SimShader = null;
            DrawShader = null;
            Pool = null;
        }
    }
}
