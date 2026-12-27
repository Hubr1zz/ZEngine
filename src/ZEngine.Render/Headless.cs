using System.Diagnostics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

public sealed class HeadlessResult
{
    public required int Width { get; init; }

    public required int Height { get; init; }

    /// <summary>Last frame, tightly packed RGBA8, top row first.</summary>
    public required byte[] Pixels { get; init; }

    public required string AdapterName { get; init; }

    public required string Backend { get; init; }

    public required double DeviceMs { get; init; }

    /// <summary>Target, renderer and readback creation plus the probe bake or cache load.</summary>
    public required double SetupMs { get; init; }

    /// <summary>Per frame: queue submit until the readback buffer is mapped.</summary>
    public required double[] SubmitToReadbackMs { get; init; }

    /// <summary>Per frame: whole frame on the CPU (uniforms, encode, submit, readback).</summary>
    public required double[] FrameMs { get; init; }

    /// <summary>Per frame: CPU time of building and uploading the cluster grid (part of <see cref="FrameMs"/>).</summary>
    public required double[] ClusterCpuMs { get; init; }

    /// <summary>Entries of the cluster item list in the last frame (lights and decals over all cells).</summary>
    public required int ClusterItems { get; init; }

    public required int GpuErrors { get; init; }

    /// <summary>Per frame GPU time of all shadow passes (timestamp queries), or null when timing was off/unsupported.</summary>
    public double[]? ShadowGpuMs { get; init; }

    /// <summary>Per frame GPU time from the start of the geometry pass to the end of the present pass, or null.</summary>
    public double[]? MainGpuMs { get; init; }

    /// <summary>Per frame GPU time of the lighting pass, or null.</summary>
    public double[]? LightingGpuMs { get; init; }

    /// <summary>Per frame GPU time of the froxel compute pass (inject dispatches + integrate), or null.</summary>
    public double[]? FroxelGpuMs { get; init; }

    /// <summary>Per frame: the froxel pass converged (history reset, froxel.converge_frames injects), or null.</summary>
    public bool[]? FroxelConverged { get; init; }

    /// <summary>Per frame GPU time of the fog apply pass, or null.</summary>
    public double[]? FogApplyGpuMs { get; init; }

    /// <summary>Per frame GPU time of the bloom pyramid (down level 0 to up level 0), or null.</summary>
    public double[]? BloomGpuMs { get; init; }

    /// <summary>Per frame GPU time of the taa pass (resolve + sharpen, or the pass-through copy when TAA is off), or null.</summary>
    public double[]? TaaGpuMs { get; init; }

    /// <summary>Per frame GPU time of the D22 small-radius AO compute pass, or null.</summary>
    public double[]? SsaoGpuMs { get; init; }

    /// <summary>Per frame GPU time of the contact shadow compute pass (0 while shadow.contact.enabled = 0), or null.</summary>
    public double[]? ContactGpuMs { get; init; }

    /// <summary>Per frame GPU time of the particle pass (simulation + draw; 0 without scene particles), or null.</summary>
    public double[]? ParticleGpuMs { get; init; }

    /// <summary>The simulation part of <see cref="ParticleGpuMs"/>.</summary>
    public double[]? ParticleSimGpuMs { get; init; }

    /// <summary>The draw part of <see cref="ParticleGpuMs"/>.</summary>
    public double[]? ParticleDrawGpuMs { get; init; }

    /// <summary>Per frame GPU time of the game's UI pass (0 without one), or null.</summary>
    public double[]? UiGpuMs { get; init; }

    /// <summary>Per frame GPU time of the present pass (bloom add, vignette, tone map, dither), or null.</summary>
    public double[]? PresentGpuMs { get; init; }

    /// <summary>Per frame GPU time of the decal pass, or null.</summary>
    public double[]? DecalGpuMs { get; init; }

    /// <summary>D23 particle pool slots simulated and drawn per frame (0 = no scene particles).</summary>
    public int ParticleSlots { get; init; }

    /// <summary>TAA resolved the last frame (taa.enabled = 1 and no debug view).</summary>
    public bool TaaActive { get; init; }

    /// <summary>Frames rendered at the first pose before the requested ones so the TAA history converges (taa.converge_frames).</summary>
    public int TaaWarmupFrames { get; init; }

    /// <summary>Shadow-map layers rendered in the last frame (cascades + local).</summary>
    public int ShadowLayers { get; init; }

    /// <summary>
    /// Mesh instances the last frame drew over the main view (both occlusion phases) and all shadow layers, read back
    /// from the GPU cull (<see cref="MeshDrawResources.Drawn"/>); 0 without GPU timing.
    /// </summary>
    public int MeshDraws { get; init; }

    /// <summary>Mesh instances x views minus <see cref="MeshDraws"/> (<see cref="MeshDrawResources.Culled"/>); 0 without GPU timing.</summary>
    public int MeshDrawsCulled { get; init; }

    /// <summary>Of <see cref="MeshDraws"/>, drawn by the second occlusion phase (GeometryLate).</summary>
    public int MeshLateDraws { get; init; }

    /// <summary>What the last frame drew of each level of detail (<see cref="MeshDrawResources.Levels"/>); zeros without GPU timing.</summary>
    public MeshLevelStats[] MeshLevels { get; init; } = [];

    /// <summary>Shadow views of the last frame past the visible-list budget, drawn unculled (0 normally).</summary>
    public int MeshUnculledShadowViews { get; init; }

    /// <summary>Names of the S5 GPU spans (<see cref="GpuDrivenResources.SpanNames"/>), or null when timing was off/unsupported.</summary>
    public IReadOnlyList<string>? SpanNames { get; init; }

    /// <summary>Per span, per frame GPU time of the S5 spans (0 = span not recorded that frame), or null.</summary>
    public double[][]? SpanGpuMs { get; init; }

    /// <summary>Names of the timed feature passes (<see cref="RenderGraph.PassSpans"/>: SMAA, the grass sheet, the game's), or null when timing was off.</summary>
    public IReadOnlyList<string>? PassNames { get; init; }

    /// <summary>Per timed feature pass, per frame GPU time (0 = not recorded that frame), or null.</summary>
    public double[][]? PassGpuMs { get; init; }

    /// <summary>Names of the timed steps of the planar reflection (water.reflection), or null when it or timing was off.</summary>
    public IReadOnlyList<string>? ReflectionNames { get; init; }

    /// <summary>Per step of the planar reflection, per frame GPU time (part of <see cref="MainGpuMs"/>); empty without one.</summary>
    public double[][] ReflectionGpuMs { get; init; } = [];

    /// <summary>What the planar reflection of the last frame drew of each level of detail; empty without one.</summary>
    public MeshLevelStats[] ReflectionLevels { get; init; } = [];

    /// <summary>Names of the GPU-driven draws (<see cref="InstanceLayout.DrawNames"/>).</summary>
    public IReadOnlyList<string> DrawNames { get; init; } = [];

    /// <summary>Instances each GPU-driven draw drew in the last frame (indirect arguments read back), or null when timing was off.</summary>
    public int[]? DrawCounts { get; init; }

    /// <summary>Instances resident in the GPU-driven instance buffer (static ones, without workgroup padding).</summary>
    public int ResidentInstances { get; init; }

    /// <summary>Grass instance slots resident in the ring (chunk slots x candidates per slot; 0 = no grass).</summary>
    public int GrassSlotInstances { get; init; }
}

/// <summary>
/// Renders a scene without a window into an <see cref="OffscreenTarget"/>, reading back every frame. With TAA active
/// (taa.enabled = 1, no debug view) it renders max(frames, taa.converge_frames) frames: the extra ones first, at the first
/// camera pose and without readback, so a single screenshot is the converged history of a fixed jitter sequence starting
/// at 0 (deterministic). Benches (300 frames) are unaffected.
/// </summary>
public static class Headless
{
    /// <param name="gpuTiming">Measure GPU pass times with timestamp queries when the device supports them.</param>
    /// <param name="bakeDirectory">Probe bake cache folder, null = bake without caching.</param>
    /// <param name="log">Renderer log (probe bake, cookies), null = stdout.</param>
    /// <param name="cameraTo">With several frames: the camera moves linearly from <paramref name="camera"/> to this pose (last frame).</param>
    /// <param name="frameSink">Receives (frame index, RGBA8 pixels) after every frame (the array is reused).</param>
    /// <param name="createUi">UI drawn over every frame, for targets of the format given; it belongs to this call, which disposes it.</param>
    public static HeadlessResult Render(Scene scene, int width, int height, RenderSettings? settings = null, CameraPose? camera = null, int frames = 1, bool gpuTiming = false, string? bakeDirectory = null, TextWriter? log = null, CameraPose? cameraTo = null, Action<int, byte[]>? frameSink = null, Func<GpuDevice, WGPUTextureFormat, IFrameUi>? createUi = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        settings ??= new RenderSettings();
        var pose = camera ?? scene.DefaultCamera();
        var start = Stopwatch.GetTimestamp();
        using var gpu = GpuDevice.Create(null);
        var deviceMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var setupStart = Stopwatch.GetTimestamp();
        using var target = new OffscreenTarget(gpu, width, height);
        using var renderer = new Renderer(gpu, scene, target.Format, log, bakeDirectory);
        using var readback = new Readback(gpu, width, height);
        renderer.GameUi = createUi?.Invoke(gpu, target.Format);
        using var ui = renderer.GameUi as IDisposable;
        var timing = gpuTiming && renderer.EnableGpuTiming();
        renderer.PrepareProbes(settings);
        var setupMs = Stopwatch.GetElapsedTime(setupStart).TotalMilliseconds;
        var submitToReadback = new double[frames];
        var frameMs = new double[frames];
        double[]? shadowGpu = timing ? new double[frames] : null;
        double[]? mainGpu = timing ? new double[frames] : null;
        double[]? lightingGpu = timing ? new double[frames] : null;
        double[]? froxelGpu = timing ? new double[frames] : null;
        bool[]? converged = timing ? new bool[frames] : null;
        double[]? fogApplyGpu = timing ? new double[frames] : null;
        var clusterMs = new double[frames];
        double[]? bloomGpu = timing ? new double[frames] : null;
        double[]? taaGpu = timing ? new double[frames] : null;
        var spans = renderer.GpuDriven.Spans;
        double[][]? spanGpu = spans == null ? null : [.. spans.Names.Select(_ => new double[frames])];
        var passes = renderer.Graph.PassSpans;
        double[][]? passGpu = passes == null ? null : [.. passes.Names.Select(_ => new double[frames])];
        GpuSpanTimer? mirrored = null;
        double[][] mirroredGpu = [];
        double[]? ssaoGpu = timing ? new double[frames] : null;
        double[]? contactGpu = timing ? new double[frames] : null;
        double[]? particleGpu = timing ? new double[frames] : null;
        double[]? particleSimGpu = timing ? new double[frames] : null;
        double[]? particleDrawGpu = timing ? new double[frames] : null;
        double[]? uiGpu = timing ? new double[frames] : null;
        double[]? presentGpu = timing ? new double[frames] : null;
        double[]? decalGpu = timing ? new double[frames] : null;
        var warmup = 0;
        if (settings.TaaEnabled && settings.TaaAllowedInView)
            warmup = Math.Max(settings.TaaConvergeFrames - frames, 0);
        for (var i = 0; i < warmup; i++)
            renderer.Render(target, PoseAt(pose, cameraTo, 0, frames), settings, null);
        for (var i = 0; i < frames; i++)
        {
            var stats = renderer.Render(target, PoseAt(pose, cameraTo, i, frames), settings, readback);
            submitToReadback[i] = stats.SubmitToReadbackMs;
            frameMs[i] = stats.CpuMs;
            clusterMs[i] = renderer.Cluster.LastBuildMs;
            frameSink?.Invoke(i, readback.Pixels);
            if (stats.Gpu is not { } gpuTimes)
                continue;
            shadowGpu![i] = gpuTimes.ShadowMs;
            mainGpu![i] = gpuTimes.MainMs;
            lightingGpu![i] = gpuTimes.LightingMs;
            froxelGpu![i] = gpuTimes.FroxelMs;
            converged![i] = gpuTimes.FroxelConverged;
            fogApplyGpu![i] = gpuTimes.FogApplyMs;
            bloomGpu![i] = gpuTimes.BloomMs;
            taaGpu![i] = gpuTimes.TaaMs;
            for (var k = 0; k < spanGpu?.Length; k++)
                spanGpu[k][i] = spans!.Milliseconds[k];
            for (var k = 0; k < passGpu?.Length; k++)
                passGpu[k][i] = passes!.Milliseconds[k];
            if (mirrored == null && renderer.Reflection?.Spans is { } made)
            {
                mirrored = made;
                mirroredGpu = [.. made.Names.Select(_ => new double[frames])];
            }
            for (var k = 0; k < mirroredGpu.Length; k++)
                mirroredGpu[k][i] = mirrored!.Milliseconds[k];
            ssaoGpu![i] = gpuTimes.SsaoMs;
            contactGpu![i] = gpuTimes.ContactMs;
            particleGpu![i] = gpuTimes.ParticleMs;
            particleSimGpu![i] = gpuTimes.ParticleSimMs;
            particleDrawGpu![i] = gpuTimes.ParticleDrawMs;
            uiGpu![i] = gpuTimes.UiMs;
            presentGpu![i] = gpuTimes.PresentMs;
            decalGpu![i] = gpuTimes.DecalMs;
        }
        return new HeadlessResult
        {
            Width = width,
            Height = height,
            Pixels = (byte[])readback.Pixels.Clone(),
            AdapterName = gpu.AdapterName,
            Backend = gpu.BackendName,
            DeviceMs = deviceMs,
            SetupMs = setupMs,
            SubmitToReadbackMs = submitToReadback,
            FrameMs = frameMs,
            ClusterCpuMs = clusterMs,
            ClusterItems = renderer.Cluster.Grid.ItemCount,
            GpuErrors = gpu.ErrorCount,
            ShadowGpuMs = shadowGpu,
            MainGpuMs = mainGpu,
            LightingGpuMs = lightingGpu,
            FroxelGpuMs = froxelGpu,
            FroxelConverged = converged,
            FogApplyGpuMs = fogApplyGpu,
            BloomGpuMs = bloomGpu,
            TaaGpuMs = taaGpu,
            SsaoGpuMs = ssaoGpu,
            ContactGpuMs = contactGpu,
            ParticleGpuMs = particleGpu,
            ParticleSimGpuMs = particleSimGpu,
            ParticleDrawGpuMs = particleDrawGpu,
            UiGpuMs = uiGpu,
            PresentGpuMs = presentGpu,
            DecalGpuMs = decalGpu,
            ParticleSlots = renderer.ParticleSlots,
            TaaActive = renderer.Taa.Active,
            TaaWarmupFrames = warmup,
            ShadowLayers = renderer.Shadows.Views.Count,
            MeshDraws = renderer.Meshes.Drawn,
            MeshDrawsCulled = renderer.Meshes.Culled,
            MeshLateDraws = renderer.Meshes.LateDrawn,
            MeshLevels = [.. renderer.Meshes.Levels],
            MeshUnculledShadowViews = renderer.Meshes.UnculledShadowViews,
            SpanNames = spans?.Names,
            SpanGpuMs = spanGpu,
            PassNames = passes?.Names,
            PassGpuMs = passGpu,
            ReflectionNames = mirrored?.Names,
            ReflectionGpuMs = mirroredGpu,
            ReflectionLevels = [.. renderer.Reflection?.Levels ?? []],
            DrawNames = renderer.GpuDriven.Layout.DrawNames,
            DrawCounts = timing ? renderer.GpuDriven.VisibleCounts.ToArray() : null,
            ResidentInstances = renderer.GpuDriven.Layout.StaticCount,
            GrassSlotInstances = renderer.GpuDriven.Layout.GrassSlots * renderer.GpuDriven.Layout.GrassSlotCapacity,
        };
    }

    /// <summary>Camera of frame <paramref name="index"/> of <paramref name="frames"/>: linear from <paramref name="from"/> to <paramref name="to"/> (position, yaw, pitch).</summary>
    public static CameraPose PoseAt(CameraPose from, CameraPose? to, int index, int frames)
    {
        if (to is not { } end || frames < 2)
            return from;
        var t = index / (float)(frames - 1);
        return new CameraPose(System.Numerics.Vector3.Lerp(from.Position, end.Position, t), from.Yaw + (end.Yaw - from.Yaw) * t, from.Pitch + (end.Pitch - from.Pitch) * t);
    }
}
