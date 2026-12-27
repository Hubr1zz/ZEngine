using System.Numerics;
using ZEngine.Render;
using ZEngine.WebGPU;
using Xunit.Abstractions;

namespace ZEngine.Tests;

/// <summary>S5 shallow water: the pond scene, the CPU pipe model, and the GPU simulation against it.</summary>
public sealed class WaterTests
{
    public const string Pond = "testbed/assets/pond/pond.scene";

    public static Scene LoadPond() => TestScenes.Load(Pond);

    [Fact]
    public void PondFillsTheBowlUpToTheLevel()
    {
        var water = Assert.IsType<WaterPatch>(LoadPond().Water);
        Assert.Equal(128, water.Resolution);
        var center = water.Resolution / 2 * water.Resolution + water.Resolution / 2;
        Assert.True(water.Depth[center] > 0.5f, $"centre depth {water.Depth[center]}");
        Assert.Equal(0f, water.Depth[0]);
        for (var k = 0; k < water.Depth.Length; k++)
            Assert.Equal(MathF.Max(water.Level - water.Bed[k], 0f), water.Depth[k]);
    }

    [Fact]
    public void StillWaterStaysStillAndAMoverConservesVolume()
    {
        var water = LoadPond().Water!;
        var depth = (float[])water.Depth.Clone();
        var flux = new Vector4[depth.Length];
        for (var step = 0; step < 20; step++)
            WaterMath.Step(water, depth, flux, 1f / 240f, 1f, []);
        Assert.True(depth.Zip(water.Depth).Max(pair => MathF.Abs(pair.First - pair.Second)) < 1e-5f, "a level surface does not move");

        var initial = depth.Sum(d => (double)d);
        var moved = 0f;
        for (var step = 0; step < 240; step++)
        {
            var t = step / 240f;
            Vector4[] movers = [new Vector4(-3f + 6f * t, -0.1f, 0f, 0.5f)];
            WaterMath.Step(water, depth, flux, 1f / 240f, MathF.Exp(-0.4f / 240f), movers);
        }
        moved = depth.Zip(water.Depth).Max(pair => MathF.Abs(pair.First - pair.Second));
        var final = depth.Sum(d => (double)d);
        Assert.True(moved > 0.01f, $"the mover disturbs the water ({moved} m)");
        Assert.True(Math.Abs(final - initial) / initial < 1e-4, $"volume {initial} -> {final}");
    }
}

/// <summary>S5 shallow water on the GPU: simulation against the CPU reference, steady-state allocation.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class WaterGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    [Fact]
    public void GpuWaterMatchesTheCpuPipeModel()
    {
        var scene = WaterTests.LoadPond();
        var settings = new RenderSettings { TaaEnabled = false, BloomEnabled = false, FogEnabled = false };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        const int frames = 30;
        for (var i = 0; i < frames; i++)
            renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        var system = renderer.GpuDriven.Water!;
        var patch = system.Patch;
        var gpuDepth = ReadBuffer<float>(gpu, system.DepthBuffer, patch.Depth.Length);

        var water = settings.GpuDriven.Water;
        var depth = (float[])patch.Depth.Clone();
        var flux = new Vector4[depth.Length];
        var dt = 1f / 60f / water.Substeps;
        var damping = MathF.Exp(-water.Damping * dt);
        var mover = scene.Movers[0];
        for (var frame = 0; frame < frames; frame++)
        {
            Vector4[] movers = [new Vector4(mover.PositionAt(frame / 60f, scene.Field), mover.Radius)];
            for (var step = 0; step < water.Substeps; step++)
                WaterMath.Step(patch, depth, flux, dt, damping, movers);
        }
        var maxError = 0f;
        var maxMotion = 0f;
        for (var k = 0; k < depth.Length; k++)
        {
            maxError = MathF.Max(maxError, MathF.Abs(depth[k] - gpuDepth[k]));
            maxMotion = MathF.Max(maxMotion, MathF.Abs(depth[k] - patch.Depth[k]));
        }
        var initial = patch.Depth.Sum(d => (double)d);
        var gpuVolume = gpuDepth.Sum(d => (double)d);
        output.WriteLine($"after {frames} frames ({frames * water.Substeps} steps): largest depth change {maxMotion:F4} m, GPU vs CPU max {maxError:E2} m, volume {initial:F3} -> {gpuVolume:F3}");
        Assert.True(maxMotion > 0.01f, $"the mover disturbs the water ({maxMotion} m)");
        Assert.True(maxError < 1e-3f, $"GPU vs CPU {maxError} m");
        Assert.True(Math.Abs(gpuVolume - initial) / initial < 1e-4, $"volume {initial} -> {gpuVolume}");
    }

    /// <summary>A window at 240 frames per second: most frames simulate nothing, and a second is still 60 steps (<see cref="RenderClock"/>).</summary>
    [Fact]
    public void OnAFastDisplayTheWaterStillRunsSixtyStepsASecond()
    {
        var scene = WaterTests.LoadPond();
        var settings = new RenderSettings { TaaEnabled = false, BloomEnabled = false, FogEnabled = false };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        var system = renderer.GpuDriven.Water!;
        var patch = system.Patch;
        var water = settings.GpuDriven.Water;
        var depth = (float[])patch.Depth.Clone();
        var flux = new Vector4[depth.Length];
        var dt = 1f / 60f / water.Substeps;
        var damping = MathF.Exp(-water.Damping * dt);
        var mover = scene.Movers[0];
        var clock = new RenderClock();
        var steps = 0;
        const double frameSeconds = 1.0 / 240.0;
        for (var frame = 0; frame < 240; frame++)
        {
            renderer.FrameSeconds = frameSeconds;
            renderer.Render(target, camera, settings, null);
            clock.Advance(frameSeconds);
            Vector4[] movers = [new Vector4(mover.PositionAt(clock.Time, scene.Field), mover.Radius)];
            for (var step = 0; step < clock.Steps * water.Substeps; step++)
                WaterMath.Step(patch, depth, flux, dt, damping, movers);
            steps += clock.Steps;
        }
        Assert.Equal(0, gpu.ErrorCount);
        Assert.InRange(steps, 59, 60);
        var gpuDepth = ReadBuffer<float>(gpu, system.DepthBuffer, patch.Depth.Length);
        var maxError = 0f;
        var maxMotion = 0f;
        for (var k = 0; k < depth.Length; k++)
        {
            maxError = MathF.Max(maxError, MathF.Abs(depth[k] - gpuDepth[k]));
            maxMotion = MathF.Max(maxMotion, MathF.Abs(depth[k] - patch.Depth[k]));
        }
        output.WriteLine($"240 frames, {steps} steps: largest depth change {maxMotion:F4} m, GPU vs CPU max {maxError:E2} m");
        Assert.True(maxMotion > 0.01f, $"the mover disturbs the water ({maxMotion} m)");
        Assert.True(maxError < 1e-3f, $"GPU vs CPU {maxError} m");
    }

    /// <summary>
    /// The water body takes the lights of its cluster cell with their shadows (shade_light.wgsl), seen straight down on
    /// water too murky to show the bed: a roof between the sun and the water darkens it, a lamp over it brightens it, a
    /// box between that lamp and the water takes the light away again, and the grid changes nothing.
    /// </summary>
    [Fact]
    public void WaterTakesTheSunsShadowAndLampsWithTheirs()
    {
        var open = Murky(sun: true, roof: false, lamp: false, screen: false);
        var shaded = Murky(sun: true, roof: true, lamp: false, screen: false);
        output.WriteLine($"sun {open}, under a roof {shaded}");
        Assert.True(shaded < open * 0.8f, $"the roof's shadow darkens the water: {open} -> {shaded}");

        var dark = Murky(sun: false, roof: false, lamp: false, screen: false);
        var lit = Murky(sun: false, roof: false, lamp: true, screen: false);
        var screened = Murky(sun: false, roof: false, lamp: true, screen: true);
        output.WriteLine($"no light {dark}, lamp {lit}, lamp behind a box {screened}");
        Assert.True(lit > dark + 20f, $"the lamp lights the water: {dark} -> {lit}");
        Assert.True(screened < lit - 10f, $"the box's shadow takes the lamp's light away: {lit} -> {screened}");
        Assert.Equal(lit, Murky(sun: false, roof: false, lamp: true, screen: false, clustered: false));
    }

    /// <summary>Brightness (r + g + b, 0..765) of the water in the middle of the pond from straight above.</summary>
    private static float Murky(bool sun, bool roof, bool lamp, bool screen, bool clustered = true)
    {
        var scene = WaterTests.LoadPond();
        var level = scene.Water!.Level;
        var material = scene.DefaultMaterialIndex();
        var sunIndex = scene.Lights.FindIndex(light => light.Type == LightType.Directional);
        var toSun = -Vector3.Normalize(scene.Lights[sunIndex].Direction);
        if (!sun)
            scene.Lights[sunIndex] = scene.Lights[sunIndex] with { Intensity = 0f };
        if (roof)
            AddBox(new Vector3(0f, level, 0f) + toSun * (10f / toSun.Y), new Vector3(3f, 0.1f, 3f));
        var lampAt = new Vector3(2f, level + 2f, 0f);
        if (lamp)
            scene.Lights.Add(new Light(LightType.Point, lampAt, -Vector3.UnitY, Vector3.One, 60f, 8f, 0f, 0f));
        if (screen)
            AddBox(Vector3.Lerp(lampAt, new Vector3(0f, level, 0f), 0.5f), new Vector3(0.4f, 0.4f, 0.4f));
        var settings = new RenderSettings { TaaEnabled = false, BloomEnabled = false, FogEnabled = false, ClusterEnabled = clustered };
        settings.GpuDriven.Water.Absorb = 60f;
        settings.GpuDriven.Water.Simulate = false;
        var result = Headless.Render(scene, Width, Height, settings, new CameraPose(new Vector3(0f, level + 5f, 0f), 0f, -1.57f), frames: 2);
        Assert.Equal(0, result.GpuErrors);
        var i = (Height / 2 * Width + Width / 2) * 4;
        return result.Pixels[i] + result.Pixels[i + 1] + result.Pixels[i + 2];

        void AddBox(Vector3 center, Vector3 half)
        {
            scene.Meshes.Add(BuiltinScenes.Box("occluder", center - half, center + half));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, new Vector4(0.5f, 0.5f, 0.5f, 1f), material));
        }
    }

    /// <summary>Pond runtime path (grass, water, mover): managed bytes per frame after warm-up over 120 frames.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PondFramesAllocateNoManagedMemory(bool isReflecting)
    {
        var scene = WaterTests.LoadPond();
        var settings = new RenderSettings();
        settings.GpuDriven.Water.Reflection = isReflecting;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        const int frames = 120;
        var perFrame = ManagedAllocation.PerFrame(frames, i =>
        {
            renderer.Render(target, camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
    }

    /// <summary>water.reflection while the camera moves, looks away, dives, the settings change and the passes are made anew (hot reload).</summary>
    [Fact]
    public void ReflectionRunsOnlyWhileTheWaterIsSeen()
    {
        var scene = WaterTests.LoadPond();
        var settings = new RenderSettings();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        var water = settings.GpuDriven.Water;
        Render(camera);
        Assert.Null(renderer.Reflection);
        water.Reflection = true;
        Assert.True(Render(camera));
        Assert.True(Render(camera with { Position = camera.Position + new Vector3(0.5f, 0f, 0f) }));
        Assert.False(Render(camera with { Yaw = camera.Yaw + MathF.PI }));
        Assert.True(Render(camera));
        Assert.False(Render(camera with { Position = camera.Position with { Y = renderer.GpuDriven.Water!.Patch.Level - 0.1f } }));
        water.ReflectionDivisor = 1;
        Assert.True(Render(camera));
        renderer.DropReflection();
        Assert.True(Render(camera));
        water.Reflection = false;
        Assert.False(Render(camera));
        Assert.Equal(0, gpu.ErrorCount);

        bool Render(CameraPose pose)
        {
            renderer.Render(target, pose, settings, null);
            return renderer.Reflection is { Active: true };
        }
    }

    /// <summary>The reflected grass lies in its own cull output: it draws blades while the main view's counts stay what they are without it.</summary>
    [Fact]
    public void ReflectionLeavesTheMainCullAlone()
    {
        var with = MainCounts(true, out var mirrored);
        Assert.Equal(MainCounts(false, out _), with);
        output.WriteLine($"main {string.Join(' ', with)}, mirrored {string.Join(' ', mirrored)}");
        Assert.True(mirrored.Sum(count => (long)count) > 100, "no blades in the reflection");
    }

    private static uint[] MainCounts(bool isReflecting, out uint[] mirrored)
    {
        var scene = WaterTests.LoadPond();
        var settings = new RenderSettings();
        settings.GpuDriven.Water.Reflection = isReflecting;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        for (var i = 0; i < 4; i++)
            renderer.Render(target, scene.DefaultCamera(), settings, null);
        var driven = renderer.GpuDriven;
        mirrored = renderer.Reflection == null ? [] : ReadBuffer<uint>(gpu, renderer.Reflection.Instances.Counts, driven.Layout.Draws.Length);
        Assert.Equal(0, gpu.ErrorCount);
        return ReadBuffer<uint>(gpu, driven.CountBuffer, driven.Layout.Draws.Length);
    }

    private static T[] ReadBuffer<T>(GpuDevice gpu, WGPUBufferImpl* source, int count) where T : unmanaged
    {
        var bytes = (ulong)(count * sizeof(T));
        var buffer = gpu.CreateBuffer("test.read", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, source, 0, buffer, 0, bytes);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, (nuint)bytes, out var message), message);
            var data = new ReadOnlySpan<T>(WGPU.BufferGetConstMappedRange(buffer, 0, (nuint)bytes), count).ToArray();
            WGPU.BufferUnmap(buffer);
            return data;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }
}
