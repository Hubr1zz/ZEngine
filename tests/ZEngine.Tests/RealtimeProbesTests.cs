using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The probes that follow the lights in the renderer (probe.realtime = 1, <see cref="RealtimeProbes"/>; needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class RealtimeProbesTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;
    private static readonly CameraPose InRoom = new(new Vector3(9.5f, 1.6f, 6.6f), 0.7f, -0.1f);

    private static Scene Room() => ProbeWallTests.Room(new Vector3(0.4f, 0.3f, 0.35f), 0.2f, Matrix4x4.Identity);

    private static RenderSettings Settings(bool isRealtime)
    {
        var settings = ProbeWallTests.Settings(ProbeWallTests.Sky);
        settings.ProbeRealtime = isRealtime;
        return settings;
    }

    /// <summary>The lamp of the room elsewhere, and brighter.</summary>
    private static Light Moved(Light lamp) => lamp with { Position = lamp.Position + new Vector3(1.5f, -1.5f, -2f), Intensity = lamp.Intensity * 2f };

    /// <summary>A lamp that moves while the window runs: no new bake, the update takes the frames it may, and then the probes and the picture are those of a bake for the new place.</summary>
    [Fact]
    public void AMovedLampReachesThePictureWithoutABake()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var readback = new Readback(gpu, Width, Height);
        var (scene, settings) = (Room(), Settings(true));
        var moved = Moved(scene.Lights[0]);
        using var renderer = new Renderer(gpu, scene, target.Format, new VoxelGiTests.OutputWriter(output)) { FrameSeconds = 1.0 / 60.0 };
        renderer.Render(target, InRoom, settings, readback);
        var before = (byte[])readback.Pixels.Clone();
        var (volume, probes) = (renderer.Probes, renderer.RealtimeProbes!);
        Assert.False(probes.IsBusy);

        renderer.SetLights([moved]);
        var frames = 0;
        do
        {
            renderer.Render(target, InRoom, settings, readback);
            frames++;
        }
        while (probes.IsBusy && frames < 100);
        output.WriteLine($"{frames} frames");
        Assert.InRange(frames, settings.ProbeRealtimeFrames * 2 - 1, settings.ProbeRealtimeFrames * 2 + 2);
        Assert.Same(volume, renderer.Probes);
        Assert.Same(probes, renderer.RealtimeProbes);

        scene = Room();
        scene.Lights[0] = moved;
        settings = Settings(false);
        var baked = ProbeBaker.Bake(scene, settings);
        var difference = VoxelGiTests.Compare(baked, probes.Read(), settings.ProbeSkyRadiance, output);
        Assert.True(difference.Median < 0.01f, $"median difference {difference.Median:P1}");
        var after = (byte[])readback.Pixels.Clone();
        using var fresh = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        fresh.Render(target, InRoom, settings, readback);
        var (toBake, toBefore) = (MeanDifference(after, readback.Pixels), MeanDifference(after, before));
        output.WriteLine($"picture: {toBake:F3} from the bake, {toBefore:F3} from before the move (of 255)");
        Assert.True(toBake < 0.5 && toBefore > toBake * 10, $"{toBake:F3} from the bake, {toBefore:F3} from before the move");
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>Without a clock (headless) the frame after a change shows all of it, whatever was drawn before.</summary>
    [Fact]
    public void WithoutAClockAChangeIsThereAtOnce()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var readback = new Readback(gpu, Width, Height);
        var (scene, settings) = (Room(), Settings(true));
        var lamp = scene.Lights[0];
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        renderer.Render(target, InRoom, settings, readback);
        var first = (byte[])readback.Pixels.Clone();
        renderer.SetLights([Moved(lamp)]);
        renderer.Render(target, InRoom, settings, readback);
        var second = (byte[])readback.Pixels.Clone();
        Assert.False(renderer.RealtimeProbes!.IsBusy);
        renderer.Render(target, InRoom, settings, readback);
        Assert.Equal(second, readback.Pixels);
        renderer.SetLights([lamp]);
        renderer.Render(target, InRoom, settings, readback);
        Assert.Equal(first, readback.Pixels);
        Assert.NotEqual(first, second);
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>Switching probe.realtime, and a sun that comes after the bake, need another grid.</summary>
    [Fact]
    public void ASwitchOrALateSunBakesAgain()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        var (scene, settings) = (Room(), Settings(true));
        settings.MainCookie = true;
        var lamp = scene.Lights[0];
        using var renderer = new Renderer(gpu, scene, target.Format, new VoxelGiTests.OutputWriter(output));
        renderer.Render(target, InRoom, settings, null);
        Assert.False(renderer.Probes!.HasTwoStates);
        renderer.SetLights([lamp, Scene.DefaultLight]);
        renderer.Render(target, InRoom, settings, null);
        Assert.True(renderer.Probes.HasTwoStates);
        Assert.NotNull(renderer.RealtimeProbes);
        renderer.SetLights([lamp]);
        renderer.Render(target, InRoom, settings, null);
        settings.ProbeRealtime = false;
        renderer.Render(target, InRoom, settings, null);
        Assert.Null(renderer.RealtimeProbes);
        Assert.False(renderer.Probes.HasTwoStates);
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>A grid that the GPU cannot bind in one buffer is baked, also for changed lights, and does not try again in every frame.</summary>
    [Fact]
    public void AGridThatDoesNotFitIsBaked()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        var (scene, settings) = (Room(), Settings(true));
        (settings.ProbeSpacing, settings.ProbeMaxSpacing, settings.ProbeMaxCount) = (0.075f, 0.3f, 4_000_000);
        (settings.ProbeRays, settings.ProbeBounces) = (16, 1);
        using var renderer = new Renderer(gpu, scene, target.Format, new VoxelGiTests.OutputWriter(output));
        renderer.Render(target, InRoom, settings, null);
        Assert.Null(renderer.RealtimeProbes);
        var volume = renderer.Probes;
        renderer.Render(target, InRoom, settings, null);
        Assert.Same(volume, renderer.Probes);
        renderer.SetLights([Moved(scene.Lights[0])]);
        renderer.Render(target, InRoom, settings, null);
        Assert.NotSame(volume, renderer.Probes);
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>GPU time per frame of a lamp that changes in every frame, for docs/预研规划.md D22: set ZENGINE_GI_BENCH=1.</summary>
    [Theory]
    [InlineData("a2_shaft")]
    [InlineData("light_shafts")]
    public void MeasureFrames(string name)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_BENCH") != "1")
            return;
        var (scene, settings) = VoxelGiTests.LoadTestScene(name);
        settings.ProbeRealtime = true;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 1920, 1080);
        using var renderer = new Renderer(gpu, scene, target.Format, new VoxelGiTests.OutputWriter(output), Path.Combine(TestRepo.Root, "bin", "gi-bench")) { FrameSeconds = 1.0 / 60.0 };
        renderer.EnableGpuTiming();
        var camera = scene.DefaultCamera();
        renderer.Render(target, camera, settings, null);
        var brightest = scene.Lights.FindIndex(light => light == scene.Lights.Where(other => !other.IsGlow).MaxBy(other => other.Intensity));
        var lamp = scene.Lights[brightest];
        var times = new List<double>();
        for (var i = 0; i < 160; i++)
        {
            scene.Lights[brightest] = lamp with { Intensity = lamp.Intensity * (1f + 0.5f * MathF.Sin(i * 0.1f)) };
            renderer.Render(target, camera, settings, null);
            if (i >= 32)
                times.Add(renderer.RealtimeProbes!.Milliseconds);
        }
        times.Sort();
        output.WriteLine($"{name}: {settings.ProbeRealtimeFrames} frames per update: GPU avg {times.Average():F2} ms, median {times[times.Count / 2]:F2}, 95% {times[times.Count * 95 / 100]:F2}, max {times[^1]:F2}");
        Assert.Equal(0, gpu.ErrorCount);
    }

    private static double MeanDifference(byte[] a, byte[] b)
    {
        var sum = 0L;
        for (var i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }
}
