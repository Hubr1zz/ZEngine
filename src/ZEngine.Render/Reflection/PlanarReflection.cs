using System.Numerics;
using System.Runtime.InteropServices;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>What <see cref="PlanarReflection.Prepare"/> takes over from the main view of the frame.</summary>
internal readonly record struct ReflectionFrame(CameraPose Camera, Matrix4x4 View, Matrix4x4 Projection, Vector2 Jitter, int Width, int Height, bool HasFog, bool HasRegionPalettes);

/// <summary>
/// The scene as mirrored in the water of the scene (water.reflection, off by default), in a texture of its own.
/// A second <see cref="RenderGraph"/> holds the G-buffer, lighting and fog of that view and runs the engine's own passes with
/// the camera-dependent buffers exchanged (frame, fog, shadow uniforms, mesh and instance cull). Shared with the main view:
/// shadow maps, lights, materials, probes, instances, grass blades, particle pools (as the last frame left them). Own: culling
/// (the part of the picture the water can cover, no occlusion), levels of detail, clusters, AO, froxel volume. Nothing runs
/// while the water is out of the picture. Not in it: the water itself, the grass sheet, passes of game features. Encoded by
/// <see cref="WaterPass"/> right before the water is drawn.
/// </summary>
internal sealed unsafe class PlanarReflection : IDisposable
{
    /// <summary>The clip plane lies this far (m) below the water, so that no gap shows at the shore.</summary>
    private const float ClipMargin = 0.02f;
    /// <summary>How far (m) waves may leave the level before they show parts that were not drawn.</summary>
    private const float WaveHeight = 0.5f;
    /// <summary>Pixels drawn around the water: filtering, AO and contact shadows read their neighbours.</summary>
    private const float MarginPixels = 16f;

    private readonly GpuDevice _gpu;
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly RenderGraph _graph;
    private readonly GpuDrivenResources _gpuDriven;
    private readonly MeshViewBuffers _meshes = new();
    private readonly InstanceViewBuffers _instances;
    private readonly FroxelResources _froxels;
    private readonly ClusterResources _cluster;
    private readonly AoResources _ao;
    private readonly WaterPatch _water;
    private readonly float _level;
    private WGPUBufferImpl* _frame;
    private WGPUBufferImpl* _fog;
    private WGPUBufferImpl* _shadow;
    private bool _wasEncoded;

    public PlanarReflection(GpuDevice gpu, SceneResources scene, ShadowResources shadows, GpuDrivenResources gpuDriven, RainResources rain, HatchResources hatch, OutlineResources outline, WaterPatch water, Func<ParticlePass> particles, TextWriter log)
    {
        _gpu = gpu;
        _scene = scene;
        _shadows = shadows;
        _gpuDriven = gpuDriven;
        _instances = gpuDriven.CreateView();
        _water = water;
        _level = water.Level;
        _frame = gpu.CreateBuffer("reflection.frame", (ulong)sizeof(FrameUniforms), WGPU.WGPUBufferUsage_Uniform);
        _fog = gpu.CreateBuffer("reflection.fog", (ulong)sizeof(FogUniforms), WGPU.WGPUBufferUsage_Uniform);
        _shadow = gpu.CreateBuffer("reflection.shadow", (ulong)sizeof(ShadowUniforms), WGPU.WGPUBufferUsage_Uniform);
        _froxels = new FroxelResources(gpu, log);
        _cluster = new ClusterResources(gpu);
        _ao = new AoResources(gpu);
        _graph = new RenderGraph(gpu, GBufferLayout.Default) { IsOffscreen = true };
        _graph.DeclareStorage(SsaoPass.Output, _ao.Format);
        _graph.DeclareStorage(ContactShadowPass.Output, _ao.ContactFormat);
        _graph.Declare(LightingPass.Output, LightingPass.OutputFormat);
        _graph.Declare(FogApplyPass.Output, LightingPass.OutputFormat);
        _graph.Import(ShadowResources.CascadeResource);
        _graph.Import(ShadowResources.LocalResource);
        Add(new ReflectionCullPass(scene.Draws, gpuDriven));
        Add(new InstanceCullPass(gpuDriven));
        Add(new GeometryPass(scene, _graph.Layout, hatch));
        Add(new InstancedGeometryPass(gpuDriven, _graph.Layout));
        Add(new GrassPass(gpuDriven, _graph.Layout));
        Add(new DecalPass(scene, shadows, _cluster, _graph.Layout.Colors.First(channel => channel.Name == DecalPass.Channel).Format));
        Add(new ContactShadowPass(scene, shadows, _ao));
        Add(new SsaoPass(scene, shadows, _ao));
        Add(new LightingPass(scene, shadows, _graph.Layout, _ao, rain, _cluster, hatch));
        Add(new FroxelPass(scene, shadows, _froxels, _cluster, _level));
        Add(new FogApplyPass(scene, shadows, _froxels, outline));
        Add(new ReflectionParticlePass(particles));
        // Some passes make their bind groups here.
        Swap();
        _graph.Setup(LightingPass.OutputFormat);
        Swap();

        void Add(IRenderPass pass) => _graph.Place(_graph.Hold(pass), timed: true);
    }

    /// <summary>GPU time of each step; null until <see cref="EnableTiming"/>.</summary>
    public GpuSpanTimer? Spans => _graph.PassSpans;

    /// <summary>Instances and triangles of each level of detail in the last frame read with timing on.</summary>
    public MeshLevelStats[] Levels { get; } = new MeshLevelStats[Mesh.MaxLevels];

    /// <summary>Cull output of the GPU-driven instances in this view (tests).</summary>
    internal InstanceViewBuffers Instances => _instances;

    /// <summary>Whether the picture is drawn this frame.</summary>
    public bool Active { get; private set; }

    /// <summary>Counts up when <see cref="View"/> is another texture.</summary>
    public int Generation => _graph.Generation;

    /// <summary>The mirrored scene, linear and fogged from the water on, flipped left to right.</summary>
    public WGPUTextureViewImpl* View => _graph.Texture(FogApplyPass.Output).View;

    public void EnableTiming() => _graph.EnableTiming();

    /// <summary>No reflection this frame.</summary>
    public void Skip()
    {
        Active = false;
        _froxels.Pause();
    }

    /// <summary>Uniforms of the mirrored view, from those of the main view (all of the main view's own work for the frame is done).</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Prepare(RenderSettings settings, in ReflectionFrame main, FrameUniforms frame, FogUniforms fog, RenderGraph mainGraph, AoResources mainAo)
    {
        var water = settings.GpuDriven.Water;
        var camera = main.Camera with { Position = PlanarReflectionMath.Mirror(main.Camera.Position, _level), Pitch = -main.Camera.Pitch };
        var view = PlanarReflectionMath.View(main.View, _level);
        var viewProj = view * main.Projection;
        Matrix4x4.Invert(viewProj, out var inverse);
        // The jitter of the main view, mirrored like the picture: pixel (x, y) of the water reads (1 - x, y) with no offset.
        var jitter = new Vector2(-main.Jitter.X, main.Jitter.Y);
        var raster = viewProj * TaaMath.JitterMatrix(jitter, main.Width, main.Height);
        // The reader moves the point it reads by up to water.reflection_distort along the surface.
        var reach = _water.Size * 0.5f + water.ReflectionDistort;
        var center = new Vector3(_water.Center.X, _level, _water.Center.Y);
        var extent = new Vector3(reach, WaveHeight, reach);
        var margin = new Vector2(2f * MarginPixels * water.ReflectionDivisor) / new Vector2(main.Width, main.Height);
        var isSeen = PlanarReflectionMath.TryCover(center - extent, center + extent, main.View * main.Projection, margin, out var low, out var high);
        Active = isSeen && main.Camera.Position.Y > _level && PlanarReflectionMath.ClipBelow(ref raster, _level - ClipMargin);
        if (!Active)
        {
            Skip();
            return;
        }
        Matrix4x4.Invert(raster, out var rasterInverse);
        var width = (main.Width + water.ReflectionDivisor - 1) / water.ReflectionDivisor;
        var height = (main.Height + water.ReflectionDivisor - 1) / water.ReflectionDivisor;
        _graph.Import(ShadowResources.CascadeResource, mainGraph.Texture(ShadowResources.CascadeResource));
        _graph.Import(ShadowResources.LocalResource, mainGraph.Texture(ShadowResources.LocalResource));
        _graph.Resize(width, height);
        var size = new Vector2(width, height);

        frame.ViewProj = raster;
        frame.InvViewProj = rasterInverse;
        frame.ViewProjNoJitter = viewProj;
        frame.InvViewProjNoJitter = inverse;
        frame.PrevViewProj = viewProj;
        frame.CameraPosition = camera.Position;
        frame.Viewport = size;
        frame.ExtraPixel = water.ReflectionDivisor - 1f;
        frame.Jitter = jitter * size / new Vector2(main.Width, main.Height);
        _gpu.Write(_frame, frame);

        // Cascades are picked by depth along the main camera; the shaders measure it from the camera of the frame uniforms.
        var shadow = _shadows.Frame.Uniforms;
        var shift = Vector3.Dot(main.Camera.Position - camera.Position, shadow.CameraForward);
        shadow.CascadeFar += new Vector4(shift);
        _gpu.Write(_shadow, shadow);

        (fog.PrevViewProj, fog.PrevCameraPosition) = _froxels.Prepare(width, height, settings, camera, viewProj, main.HasFog, main.HasRegionPalettes);
        fog.GridX = (uint)Math.Max(_froxels.GridX, 1);
        fog.GridY = (uint)Math.Max(_froxels.GridY, 1);
        fog.TilePx = _froxels.TilePx;
        _gpu.Write(_fog, fog);

        _cluster.Update(settings, view, main.Projection, size, _shadows.Frame.Lights.AsSpan(0, (int)_shadows.Frame.LightCount), _scene.Scene.Decals, unchecked((int)shadow.MainLight));
        _ao.SetCapsules(CollectionsMarshal.AsSpan((List<OccluderCapsule>)mainAo.Capsules));
        _ao.Upload(settings, view, height, TextWriter.Null);
        // Flipped left to right like the picture.
        var seen = raster * PlanarReflectionMath.Crop(new Vector2(-high.X, low.Y), new Vector2(-low.X, high.Y));
        _scene.Draws.PrepareView(_meshes, camera.Position, seen, water.ReflectionLod);
        _gpuDriven.PrepareView(_instances, camera.Position, seen);
    }

    /// <summary>Draws the mirrored view. The passes make their bind groups for the buffers in place, so they must only ever be set up and run with them exchanged.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(WGPUCommandEncoderImpl* encoder)
    {
        if (!Active)
            return;
        Swap();
        _graph.Execute(encoder, null);
        Swap();
        _wasEncoded = true;
    }

    private void Swap()
    {
        _scene.SwapView(ref _frame, ref _fog);
        _shadows.SwapUniforms(ref _shadow);
        _scene.Draws.SwapView(_meshes);
        _gpuDriven.SwapView(_instances);
    }

    /// <summary>After the frame's passes, with timing on.</summary>
    public void EncodeStats(WGPUCommandEncoderImpl* encoder)
    {
        if (Spans == null || !_wasEncoded)
            return;
        Spans.Resolve(encoder);
        _scene.Draws.EncodeViewStats(encoder, _meshes);
    }

    public void ReadStats()
    {
        if (Spans == null || !_wasEncoded)
            return;
        _wasEncoded = false;
        Spans.Read();
        _scene.Draws.ReadViewStats(_meshes, Levels);
    }

    public void Dispose()
    {
        _graph.Dispose();
        _meshes.Dispose();
        _instances.Dispose();
        _froxels.Dispose();
        _cluster.Dispose();
        _ao.Dispose();
        Release(ref _frame);
        Release(ref _fog);
        Release(ref _shadow);
    }

    private static void Release(ref WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
        buffer = null;
    }
}

/// <summary>First cull phase of the mirrored view: frustum and levels of detail (<see cref="MeshDrawResources.PrepareView"/>).</summary>
internal sealed unsafe class ReflectionCullPass(MeshDrawResources meshes, GpuDrivenResources gpuDriven) : IRenderPass
{
    private readonly MeshCullKernels _kernels = new(meshes, gpuDriven);

    public string Name => "MeshCull";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph) => _kernels.Setup(graph.Gpu, late: false);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (meshes.MainRunCount > 0)
            _kernels.Encode(context.Graph.Gpu, context.Encoder, "reflection.mesh_cull"u8, context.SpanWrites(), 1);
    }

    public void Dispose() => _kernels.Dispose();
}

/// <summary>The particles in the mirrored view (<see cref="ParticlePass.DrawView"/>); the renderer can replace the pass that owns the pools.</summary>
internal sealed class ReflectionParticlePass(Func<ParticlePass> particles) : IRenderPass
{
    public string Name => "Particles";

    public IReadOnlyList<string> Reads => [FogApplyPass.Output];

    public IReadOnlyList<string> Writes => [FogApplyPass.Output];

    public void Setup(RenderGraph graph)
    {
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context) => particles().DrawView(context);

    public void Dispose()
    {
    }
}
