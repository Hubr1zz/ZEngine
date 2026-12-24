using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>What the beams of lamps in the fog give the real-time probes (light.scatter_*, docs/预研规划.md D22 "光柱散射") against rays through the triangles and the fog itself; needs a GPU adapter.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class VoxelBeamsTests(ITestOutputHelper output)
{
    private static GiFog Fog(RenderSettings settings) => GiFog.From(AtmosphereSet.Blend(settings.Atmosphere, settings, Vector4.Zero), settings);

    /// <summary>The light of the first bounce, with and without the beams.</summary>
    private (ProbeVolume With, ProbeVolume Without, Vector3 Low, Vector3 High) Update(Scene scene, RenderSettings settings, float size, int rays)
    {
        using var gpu = GpuDevice.Create(null);
        var baked = ProbeBaker.Bake(scene, settings);
        using var gi = new VoxelGi(gpu, VoxelGi.Voxelize(scene, settings, size), baked, rays, new VoxelGiTests.OutputWriter(output));
        gi.Prepare(scene, settings);
        gi.TraceAll();
        gi.UpdateAll(gi.Plan(1));
        var without = gi.Read();
        Assert.True(gi.Prepare(scene, settings, Fog(settings)));
        gi.UpdateAll(gi.Plan(1));
        var with = gi.Read();
        Assert.Equal(0, gpu.ErrorCount);
        var tops = gi.Voxels.Tops;
        return (with, without, gi.Voxels.Origin, gi.Voxels.Origin + new Vector3(tops.X, tops.Y, tops.Z) * VoxelScene.TopVoxels * gi.Voxels.Size);
    }

    private static float Mean(ProbeVolume volume, int probe) => ProbeVolume.MeanRadiance(volume.ShOpen.AsSpan(probe * ProbeVolume.Coefficients));

    /// <summary>Mean radiance a place gets from the lit fog: steps along rays, each with a ray to the lamp.</summary>
    private static float Reference(TriangleBvh bvh, Light lamp, in GiFog fog, Vector3 place, Vector3 low, Vector3 high)
    {
        const int rays = 512;
        const float step = 0.2f;
        var directions = ProbeBaker.FibonacciSphere(rays);
        var sum = 0.0;
        for (var r = 0; r < rays; r++)
        {
            var direction = directions[r];
            var end = bvh.Intersect(place, direction, 100f, out var hit) ? hit.Distance : 100f;
            for (var t = (r * 0.618034f % 1f) * step; t < end; t += step)
            {
                var p = place + direction * t;
                if (Vector3.Clamp(p, low, high) != p)
                    break;
                var to = lamp.Position - p;
                var distance = to.Length();
                to /= distance;
                var (outer, inner) = (MathF.Cos(lamp.OuterConeAngle), MathF.Cos(lamp.InnerConeAngle));
                var cone = Math.Clamp((Vector3.Dot(-to, Vector3.Normalize(lamp.Direction)) - outer) / (inner - outer), 0f, 1f);
                cone = cone * cone * (3f - 2f * cone);
                if (cone <= 0f || bvh.Occluded(p, to, distance))
                    continue;
                var window = Math.Clamp(1f - MathF.Pow(distance / lamp.Range, 4f), 0f, 1f);
                var light = ProbeBaker.Luminous(lamp) * lamp.VolIntensity / (distance * distance) * window * window * cone;
                sum += light * fog.Density * fog.Scale / (4f * MathF.PI) * MathF.Exp(-fog.Density * t) * step;
            }
        }
        return (float)(sum / rays);
    }

    /// <summary>The five beams of light_shafts.scene.</summary>
    [Theory]
    [InlineData(0.125f, 256)]
    [InlineData(0.0625f, 256)]
    public void TheProbesSeeTheLitFog(float size, int rays)
    {
        var (scene, settings) = VoxelGiTests.LoadTestScene("light_shafts");
        settings.ProbeRays = 64; // of the bake, whose light is not used here
        (settings.ProbeSpacing, settings.ProbeMaxSpacing) = (1f, 1f);
        var (with, without, low, high) = Update(scene, settings, size, rays);
        var bvh = TriangleBvh.FromScene(scene);
        var lamp = scene.Lights.Single(light => light.HasBeam);
        var fog = Fog(settings);
        // Smoothed as the probes are.
        var reference = (float[])without.ShOpen.Clone();
        Parallel.For(0, with.Count, i =>
        {
            if (with.IsValid(i))
                reference[i * ProbeVolume.Coefficients] = Reference(bvh, lamp, fog, with.Position(i), low, high) / ProbeVolume.Y0;
        });
        ProbeBaker.Smooth(with, reference);
        var probes = Enumerable.Range(0, with.Count).Where(i => with.IsValid(i) && with.Position(i) is { X: > -5f and < 5f, Y: > 0f and < 10f, Z: > -13f and < 13f }).ToArray();
        var (sum, sumWanted, errors) = (0.0, 0.0, new List<float>());
        foreach (var i in probes)
        {
            var wanted = reference[i * ProbeVolume.Coefficients] * ProbeVolume.Y0;
            var actual = Mean(with, i) - Mean(without, i);
            sum += actual;
            sumWanted += wanted;
            errors.Add(MathF.Abs(actual - wanted) / wanted);
        }
        errors.Sort();
        var surfaces = probes.Average(i => Mean(without, i));
        output.WriteLine($"{probes.Length} probes: beams give {sum / sumWanted:P1} of the reference, off by {errors[errors.Count / 2]:P1} (median), {errors[errors.Count * 95 / 100]:P1} (95%); mean {sumWanted / probes.Length:G3}, the lit surfaces give {surfaces:G3}");
        Assert.InRange(sum / sumWanted, 0.95, 1.03);
        Assert.True(errors[errors.Count / 2] < 0.04f, $"median error {errors[errors.Count / 2]:P1}");
    }

    /// <summary>Fog lit from outside next to thin walls: nothing of it may get into the closed room.</summary>
    [Theory]
    [InlineData(0.05f, 0f)]
    [InlineData(0.2f, 0.4f)]
    public void NothingComesThroughAWall(float wall, float turn)
    {
        var scene = ProbeWallTests.Room(new Vector3(0.4f, 0.3f, 0.35f), wall, Matrix4x4.CreateRotationY(turn));
        var settings = ProbeWallTests.Settings(0f);
        (settings.FogEnabled, settings.FogDensity, settings.FogHeightDensity) = (true, 0.05f, 0f);
        scene.Lights.Clear();
        // It lights all sides but the one below; the bounds of the probes end at the walls, so a slab makes room for the fog.
        scene.Lights.Add(new Light(LightType.Point, new Vector3(4f, 9f, 3f), -Vector3.UnitY, Vector3.One, 1000f, 40f, 0f, 0.7f) { Name = "lamp", HasBeam = true });
        scene.Meshes.Add(BuiltinScenes.Box("slab", new Vector3(-6f, 10f, -9f), new Vector3(16f, 10.2f, 14f)));
        scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, scene.DefaultMaterialIndex()));
        var (with, without, _, _) = Update(scene, settings, 0.125f, 128);
        Matrix4x4.Invert(Matrix4x4.CreateRotationY(turn), out var back);
        var (inside, outside) = (0f, 0f);
        for (var i = 0; i < with.Count; i++)
        {
            if (!with.IsValid(i))
                continue;
            var p = Vector3.Transform(with.Position(i), back) - new Vector3(0.4f, 0.3f, 0.35f);
            var light = Mean(with, i) - Mean(without, i);
            if (p is { X: > 0f and < 10f, Y: > 0f and < 4f, Z: > 0f and < 7f })
                inside = MathF.Max(inside, light);
            else
                outside = MathF.Max(outside, light);
        }
        output.WriteLine($"at most {inside:G3} in the room, {outside:G3} outside");
        Assert.True(outside > 0.01f);
        Assert.True(inside <= outside * 1e-3f, $"{inside} gets into the room, {outside} outside");
    }

    /// <summary>In the picture a glow is there only while the probes do not have the beam: baked ones, or no lamp with a beam.</summary>
    [Fact]
    public void TheProbesTakeTheGlowAway()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 320, 180);
        using var readback = new Readback(gpu, 320, 180);
        var (scene, settings) = VoxelGiTests.LoadTestScene("light_shafts");
        (settings.ProbeRays, settings.ProbeRealtimeRays) = (64, 64);
        var lights = scene.Lights.ToArray();
        var camera = scene.DefaultCamera();
        var (beams, noGlow) = (Draw(true, lights), Draw(true, [lights[0]]));
        Assert.Equal(noGlow, beams);
        var noBeam = Draw(true, [lights[0] with { HasBeam = false }]);
        var (glow, dark) = (Draw(false, lights), Draw(false, [lights[0]]));
        output.WriteLine($"beams add {StreamedView.Difference(beams, noBeam):F1}, the glow {StreamedView.Difference(glow, dark):F1} (of 255)");
        Assert.True(StreamedView.Difference(beams, noBeam) > 1.0);
        Assert.True(StreamedView.Difference(glow, dark) > 1.0);
        // Without fog there is no beam and nothing it could light.
        settings.FogEnabled = false;
        Assert.Equal(Draw(true, [lights[0] with { HasBeam = false }]), Draw(true, lights));
        Assert.Equal(0, gpu.ErrorCount);

        byte[] Draw(bool isRealtime, Light[] shining)
        {
            settings.ProbeRealtime = isRealtime;
            scene.Lights.Clear();
            scene.Lights.AddRange(shining);
            // A frame of its own: the fog and the antialiasing keep something of the one before.
            using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
            renderer.Render(target, camera, settings, readback);
            return (byte[])readback.Pixels.Clone();
        }
    }

    [Fact]
    public void TheBoxOfALampHoldsItsCone()
    {
        var random = new Random(5);
        for (var i = 0; i < 200; i++)
        {
            var axis = Direction();
            var cone = 0.1f + random.NextSingle() * 1.4f;
            var lamp = new Light(LightType.Spot, new Vector3(3f, -2f, 5f), axis, Vector3.One, 1f, 7f, 0f, cone);
            var (low, high) = VoxelGi.Reach(lamp);
            for (var k = 0; k < 200; k++)
            {
                var direction = Direction();
                if (Vector3.Dot(direction, axis) < MathF.Cos(cone))
                    continue;
                var p = lamp.Position + direction * 7f;
                Assert.Equal(p, Vector3.Clamp(p, low - new Vector3(1e-3f), high + new Vector3(1e-3f)));
            }
        }

        Vector3 Direction() => Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
    }
}
