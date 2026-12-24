using System.Diagnostics;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Editor;

namespace ZEngine.Tests;

/// <summary>The probes the GPU lights through voxels against those of the bake (D22, real-time probes; needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class VoxelGiTests(ITestOutputHelper output)
{
    internal sealed record Difference(float Median, float High, float Total);

    /// <summary>A lamp in a room with thin walls under a bright sky: same light as the bake, and what gets in of the sky is below 1% of it.</summary>
    [Theory]
    [InlineData(0.05f, 0f)]
    [InlineData(0.2f, 0.4f)]
    public void AFullUpdateGivesTheBake(float wall, float turn)
    {
        var scene = ProbeWallTests.Room(new Vector3(0.4f, 0.3f, 0.35f), wall, Matrix4x4.CreateRotationY(turn));
        var settings = ProbeWallTests.Settings(ProbeWallTests.Sky);
        var baked = ProbeBaker.Bake(scene, settings);
        var traced = Update(scene, settings, baked, 0.125f);
        var difference = Compare(baked, traced, settings.ProbeSkyRadiance);
        Assert.True(difference.Median < 0.005f, $"median difference {difference.Median:P1}");
        var (leak, light, leaks) = (0f, 0f, 0);
        for (var i = 0; i < baked.Count; i++)
        {
            var offset = i * ProbeVolume.Coefficients;
            if (!baked.IsValid(i) || ProbeVolume.MeanRadiance(baked.Sky.AsSpan(offset)) >= 1e-8f)
                continue;
            var sky = ProbeVolume.MeanRadiance(traced.Sky.AsSpan(offset)) * settings.ProbeSkyRadiance;
            leaks += sky > 0f ? 1 : 0;
            if (sky > leak)
                (leak, light) = (sky, ProbeVolume.MeanRadiance(baked.ShOpen.AsSpan(offset)));
        }
        output.WriteLine($"sky in the room: {leaks} probes, at most {leak} where the lamp gives {light}");
        Assert.True(leak <= light * 0.01f, $"{leak} of sky gets into the room where the lamp gives {light}");
    }

    /// <summary>A light that follows the sky (light.follow_sky) goes into the sky grids, as in the bake, and leaves the others alone.</summary>
    [Fact]
    public void ALightThatFollowsTheSkyGivesTheBake()
    {
        var scene = ProbeWallTests.Room(new Vector3(0.4f, 0.3f, 0.35f), 0.2f, Matrix4x4.Identity);
        scene.Lights.Add(scene.Lights[0] with { Position = new Vector3(8f, 2f, 5f), Intensity = 25f, FollowsSky = true });
        var settings = ProbeWallTests.Settings(ProbeWallTests.Sky);
        settings.ClearColor = Vector3.Zero;
        var baked = ProbeBaker.Bake(scene, settings);
        var traced = Update(scene, settings, baked, 0.125f);
        foreach (var (expected, actual) in new[] { (baked.Sky, traced.Sky), (baked.ShOpen, traced.ShOpen) })
        {
            var (sum, error) = (0.0, 0.0);
            for (var i = 0; i < baked.Count; i++)
            {
                if (!baked.IsValid(i) || baked.Bricks != null && !baked.Bricks.IsBaked(i))
                    continue;
                var offset = i * ProbeVolume.Coefficients;
                sum += expected[offset];
                error += MathF.Abs(expected[offset] - actual[offset]);
            }
            output.WriteLine($"off by {error / sum:P2} of {sum}");
            Assert.True(sum > 0.0 && error < 0.02 * sum, $"off by {error / sum:P1}");
        }
    }

    /// <summary>Measurement for docs/预研规划.md D22, real-time probes: set ZENGINE_GI_BENCH=1.</summary>
    [Theory]
    [InlineData("a2_shaft")]
    [InlineData("thin_walls")]
    [InlineData("light_shafts")]
    public void Measure(string name)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_BENCH") != "1")
            return;
        var (scene, settings) = LoadTestScene(name);
        var start = Stopwatch.GetTimestamp();
        var baked = ProbeBaker.Bake(scene, settings);
        output.WriteLine($"{name}: {TriangleBvh.Triangles(scene).Count} triangles, bake {Stopwatch.GetElapsedTime(start).TotalSeconds:F2} s, {baked.DimX}x{baked.DimY}x{baked.DimZ} probes, {settings.ProbeRays} rays, {scene.Lights.Count} lights");
        if (name != "a2_shaft") // takes minutes there
        {
            var fine = settings.Copy();
            fine.ProbeRays = 4096;
            var exact = ProbeBaker.Bake(scene, fine);
            output.WriteLine("  noise of the bake, against one with 4096 rays:");
            Compare(exact, baked, settings.ProbeSkyRadiance);
            output.WriteLine("  both with 4096 rays:");
            Compare(exact, Update(scene, fine, exact, 0.125f, 4096), settings.ProbeSkyRadiance);
            Compare(exact, Update(scene, fine, exact, 0.25f, 4096), settings.ProbeSkyRadiance);
        }
        foreach (var size in new[] { 0.125f, 0.25f })
        {
            foreach (var rays in new[] { settings.ProbeRays, 128 })
                Compare(baked, Update(scene, settings, baked, size, rays), settings.ProbeSkyRadiance);
        }
    }

    /// <summary>A scene of testbed/assets with its params.</summary>
    internal static (Scene Scene, RenderSettings Settings) LoadTestScene(string name)
    {
        var assets = Path.Combine(TestRepo.Root, "testbed", "assets");
        var paramsPath = Path.Combine(assets, $"{name}.params");
        var palette = Path.Combine(assets, "palettes", "a2_shaft");
        var (open, closed) = (PaletteFile.Load($"{palette}.open.palette"), PaletteFile.Load($"{palette}.closed.palette"));
        var scene = new SceneBuilder(TestRepo.Root, paramsPath, null, 1, _ => new PaletteSet(open, closed, RegionPalettes.None)).Load(ComposedScene.Load(Path.Combine(assets, $"{name}.scene"), TestScenes.Prefabs()), new SceneCache(), TextWriter.Null);
        var settings = new RenderSettings();
        settings.Apply(ParamFile.Load(paramsPath), TextWriter.Null);
        return (scene, settings);
    }

    private ProbeVolume Update(Scene scene, RenderSettings settings, ProbeVolume baked, float size, int rays = 0)
    {
        using var gpu = GpuDevice.Create(null);
        var start = Stopwatch.GetTimestamp();
        var voxels = VoxelGi.Voxelize(scene, settings, size, new OutputWriter(output));
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        using var gi = new VoxelGi(gpu, voxels, baked, rays == 0 ? settings.ProbeRays : rays, new OutputWriter(output), isTimed: true);
        gi.Prepare(scene, settings);
        start = Stopwatch.GetTimestamp();
        gi.TraceAll();
        var trace = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        gi.UpdateAll(gi.Plan(settings.ProbeBounces));
        var update = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var ms = gi.Milliseconds;
        output.WriteLine($"  {voxels.Size} m, {gi.Rays} rays: voxelized in {seconds:F2} s, {voxels.Voxels.Length} voxels, {voxels.Surfels.Length} surfels, {voxels.FarTriangles.Length} far, {gi.VideoBytes / 1048576.0:F0} MiB");
        output.WriteLine($"    trace {ms.Trace:F1} ms ({(double)gi.ProbeCount * gi.Rays / ms.Trace / 1000:F0} Mrays/s, waited {trace:F0} ms); {settings.ProbeBounces} rounds: light {ms.Light:F2} ms, gather {ms.Gather:F2} ms, smooth {ms.Smooth:F2} ms (waited {update:F0} ms)");
        var volume = gi.Read();
        Assert.Equal(0, gpu.ErrorCount);
        return volume;
    }

    /// <summary>Relative differences of the mean light of the baked valid probes.</summary>
    private Difference Compare(ProbeVolume baked, ProbeVolume traced, float sky) => Compare(baked, traced, sky, output);

    internal static Difference Compare(ProbeVolume baked, ProbeVolume traced, float sky, ITestOutputHelper output)
    {
        var all = new List<float>();
        var (sumBaked, sumTraced, brightest) = (0.0, 0.0, 0f);
        for (var i = 0; i < baked.Count; i++)
            brightest = MathF.Max(brightest, baked.IsValid(i) ? Mean(baked, i, sky) : 0f);
        for (var i = 0; i < baked.Count; i++)
        {
            if (!baked.IsValid(i) || baked.Bricks != null && !baked.Bricks.IsBaked(i))
                continue;
            var (a, b) = (Mean(baked, i, sky), Mean(traced, i, sky));
            sumBaked += a;
            sumTraced += b;
            all.Add(MathF.Abs(a - b) / MathF.Max(a, brightest * 1e-6f));
        }
        all.Sort();
        var result = new Difference(all[all.Count / 2], all[all.Count * 95 / 100], (float)(sumTraced / sumBaked));
        output.WriteLine($"    mean light of {all.Count} probes: difference median {result.Median:P2}, 95% {result.High:P1}, 99% {all[all.Count * 99 / 100]:P1}; sum {result.Total:P1} of the bake");
        return result;
    }

    private static float Mean(ProbeVolume volume, int index, float sky)
    {
        var offset = index * ProbeVolume.Coefficients;
        return (volume.ShOpen[offset] + volume.Sky[offset] * sky) * ProbeVolume.Y0;
    }

    internal sealed class OutputWriter(ITestOutputHelper output) : StringWriter
    {
        public override void WriteLine(string? value) => output.WriteLine($"  {value}");
    }
}
