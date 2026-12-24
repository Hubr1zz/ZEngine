using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>A steady frame of a lit scene with probes and shadowed local lights makes no garbage.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class FrameAllocationTests(ITestOutputHelper output)
{
    /// <param name="isRealtime">With probes that follow a lamp which changes in every frame.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SteadyFramesWithProbesAndShadowsAllocateNoManagedMemory(bool isRealtime)
    {
        var scene = new Scene("allocation");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-8f, -0.1f, -8f), new Vector3(8f, 0f, 8f)));
        scene.Meshes.Add(BuiltinScenes.Box("pillar", new Vector3(-0.3f, 0f, -0.3f), new Vector3(0.3f, 2f, 0.3f)));
        LodModels.With(scene.Meshes[1], LodModels.Box("pillar 1", 0.6f));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, material));
        for (var i = 0; i < 40; i++)
            scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateTranslation(-7f + i % 8 * 2f, 0f, -7f + i / 8 * 3f), Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, 0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        scene.Lights.Add(new Light(LightType.Spot, new Vector3(2f, 6f, -3f), Vector3.Normalize(new Vector3(0.2f, -1f, -0.3f)), new Vector3(1f, 0.8f, 0.6f), 400f, 30f, 0.3f, 0.6f));
        scene.Lights.Add(new Light(LightType.Point, new Vector3(-3f, 2f, -4f), -Vector3.UnitY, new Vector3(0.6f, 0.8f, 1f), 200f, 25f, 0f, 0f));
        var settings = new RenderSettings { ProbeEnabled = true, ProbeSpacing = 4f, ProbeRays = 16, ProbeBounces = 1, ProbeRealtime = isRealtime, ProbeRealtimeRays = 16 };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 320, 180);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null) { FrameSeconds = isRealtime ? 1.0 / 60.0 : null };
        var camera = new CameraPose(new Vector3(0f, 3f, 9f), 0f, -0.3f);
        // Counts read back only for the warm-up: they show the cull runs, the measured frames take the runtime path.
        renderer.Meshes.CollectStats = true;
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        renderer.Meshes.CollectStats = false;
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        Assert.NotNull(renderer.Probes);
        Assert.True(renderer.Meshes.Culled > 0, "nothing was culled, so the culling path is not in the measurement");
        const int frames = 120;
        var perFrame = ManagedAllocation.PerFrame(frames, i =>
        {
            if (isRealtime)
                scene.Lights[2] = scene.Lights[2] with { Intensity = 200f + i };
            renderer.Render(target, camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
    }
}

/// <summary><see cref="ProbeBakeInputs"/> says "the same" exactly when <see cref="ProbeCache.BakeKey"/> gives the same text.</summary>
public sealed class ProbeBakeInputsTests
{
    [Fact]
    public void ItChangesExactlyWhenTheBakeKeyDoes()
    {
        var palette = Palette.Default;
        var row = palette.Rows[0].Name;
        var lamp = new Light(LightType.Point, Vector3.Zero, -Vector3.UnitY, Vector3.One, 1f, 5f, 0f, 0f) { Name = "lamp", BounceRow = row };
        (RenderSettings Settings, Light[] Lights)[] cases =
        [
            (new RenderSettings(), [lamp]),
            (new RenderSettings(), [lamp]),
            (new RenderSettings { ProbeSpacing = 2f }, [lamp]),
            (new RenderSettings { ProbeMaxCount = 7 }, [lamp]),
            (new RenderSettings { ProbeMaxSpacing = 2f }, [lamp]),
            (new RenderSettings { ProbeMaxSpacing = 4f }, [lamp]),
            (new RenderSettings { ProbeMaxSpacing = 5f }, [lamp]), // still three densities: the key stays
            (new RenderSettings { ProbeRays = 8 }, [lamp]),
            (new RenderSettings { ProbeBounces = 5 }, [lamp]),
            (new RenderSettings { ProbeSkyRadiance = 3f }, [lamp]),
            (new RenderSettings { ProbeAlbedoScale = 0.5f }, [lamp]),
            (new RenderSettings { ProbeAoRadius = 0.25f }, [lamp]),
            (new RenderSettings { ClearColor = new Vector3(0.02f, 0.02f, 0.5f) }, [lamp]),
            (new RenderSettings { ClearColor = new Vector3(-0f, 0f, 0f) }, [lamp]),
            (new RenderSettings { ClearColor = Vector3.Zero }, [lamp]),
            (new RenderSettings { MainCookie = true }, [lamp]),
            (new RenderSettings { CookieWorldSize = 9f }, [lamp]),
            (new RenderSettings { CookieLouverPeriod = 9f }, [lamp]),
            (new RenderSettings { ProbeSkyRadiance = float.NaN }, [lamp]),
            (new RenderSettings { ProbeSkyRadiance = float.NaN }, [lamp]),
            (new RenderSettings(), []),
            (new RenderSettings(), [lamp with { BounceRow = "" }]),
            (new RenderSettings(), [lamp with { Name = "other" }]),
            (new RenderSettings(), [lamp with { BounceRow = "no_such_row" }]),
            (new RenderSettings(), [lamp, lamp with { Name = "second" }]),
            // Not bake inputs: the key stays.
            (new RenderSettings { FovDegrees = 30f, ProbeEnabled = true }, [lamp with { Intensity = 9f }, lamp with { Name = "second" }]),
        ];
        var inputs = new ProbeBakeInputs();
        Assert.False(inputs.Matches(cases[0].Settings, cases[0].Lights, palette));
        var same = 0;
        for (var i = 0; i < cases.Length; i++)
        {
            var (settings, lights) = cases[i];
            var key = ProbeCache.BakeKey(settings, lights, palette);
            if (i > 0)
            {
                var isSame = key == ProbeCache.BakeKey(cases[i - 1].Settings, cases[i - 1].Lights, palette);
                Assert.True(isSame == inputs.Matches(settings, lights, palette), $"case {i}: the key is {(isSame ? "the same" : "another")}");
                same += isSame ? 1 : 0;
            }
            inputs.Take(settings, lights, palette);
            Assert.True(inputs.Matches(settings, lights, palette));
        }
        Assert.Equal(5, same);
        inputs.Clear();
        Assert.False(inputs.Matches(cases[^1].Settings, cases[^1].Lights, palette));
    }
}
