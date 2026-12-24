using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>D22 AO: the light amount composition, the capsule occlusion formula and the parameters (CPU mirrors in <see cref="AoMath"/>).</summary>
public sealed class AoTests
{
    /// <summary>
    /// A crevice (AO 0.2) in full light: with ao.direct = 0 its direct light is untouched, so it only loses the share of the
    /// indirect light; with ao.direct = 1 it darkens with the AO like before D22.
    /// </summary>
    [Fact]
    public void LitCreviceDoesNotDarkenWhenAoDirectIsZero()
    {
        const float direct = 3f;
        const float indirect = 0.2f;
        const float crevice = 0.2f;
        const float lightScale = 1f;
        var open = AoMath.LightAmount(direct, indirect, 1f, 0f, 1f);
        var lit = AoMath.LightAmount(direct, indirect, crevice, 0f, 1f);
        Assert.Equal(direct + indirect * crevice, lit, 5);
        Assert.Equal(open - indirect * (1f - crevice), lit, 5);
        // Direct light alone: the crevice is exactly as bright as open ground.
        Assert.Equal(AoMath.LightPosition(AoMath.LightAmount(direct, 0f, 1f, 0f, 1f), lightScale), AoMath.LightPosition(AoMath.LightAmount(direct, 0f, crevice, 0f, 1f), lightScale));
        // 受光位置 of the lit crevice stays within 1% of open ground; ao.direct = 1 pulls it far down.
        var openPosition = AoMath.LightPosition(open, lightScale);
        Assert.True(openPosition - AoMath.LightPosition(lit, lightScale) < 0.01f);
        var stylized = AoMath.LightPosition(AoMath.LightAmount(direct, indirect, crevice, 1f, 1f), lightScale);
        Assert.True(openPosition - stylized > 0.3f, $"ao.direct = 1 should darken the lit crevice ({stylized} vs {openPosition})");
    }

    [Fact]
    public void BackLitCreviceDarkensWithTheAoAndCapsule()
    {
        Assert.Equal(0.5f * 0.25f, AoMath.LightAmount(0f, 0.5f, 0.25f, 0f, 1f), 6);
        Assert.Equal(0.5f * 0.25f * 0.5f, AoMath.LightAmount(0f, 0.5f, 0.25f, 0f, 0.5f), 6);
        // The capsule visibility never touches direct light.
        Assert.Equal(2f, AoMath.LightAmount(2f, 0f, 1f, 1f, 0f), 6);
    }

    [Fact]
    public void AoFactorsCombine()
    {
        Assert.Equal(1f, AoMath.SmallAoFactor(0.2f, 0f, 1f));
        Assert.Equal(1f, AoMath.SmallAoFactor(0.2f, 1f, 0f));
        Assert.Equal(0.2f, AoMath.SmallAoFactor(0.2f, 1f, 1f), 6);
        Assert.Equal(0.6f, AoMath.SmallAoFactor(0.2f, 0.5f, 1f), 6);
        Assert.Equal(0.2f, AoMath.SmallAoFactor(0.2f, 1f, 3f), 6);
        Assert.Equal(0.75f, AoMath.ProbeAoFactor(0.5f, 0.5f), 6);
        Assert.Equal(0.75f * 0.6f * 0.9f, AoMath.CombinedAo(0.75f, 0.6f, 0.9f), 6);
    }

    /// <summary>The sphere form factor about +Y against a Monte Carlo estimate, above and across the horizon.</summary>
    [Theory]
    [InlineData(0f, 2f, 0f, 0.5f)]
    [InlineData(1.2f, 1.5f, 0f, 0.6f)]
    [InlineData(1.5f, 0.3f, 0.4f, 0.8f)]
    [InlineData(2f, -0.2f, 0f, 0.7f)]
    [InlineData(0.6f, 0.25f, 0.1f, 0.5f)]
    public void SphereFormFactorMatchesMonteCarlo(float x, float y, float z, float radius)
    {
        var center = new Vector3(x, y, z);
        var distance = center.Length();
        var ratio = radius / distance;
        var analytic = AoMath.SphereFormFactor(center.Y / distance, ratio * ratio);
        var estimate = MonteCarloOcclusion(Vector3.Zero, center, center, radius, 400_000);
        Assert.True(MathF.Abs(analytic - estimate) < 0.006f, $"analytic {analytic:F4} vs Monte Carlo {estimate:F4}");
    }

    /// <summary>
    /// Ground point (normal up) under a horizontal capsule: the occlusion equals the cosine-weighted sky occlusion of the
    /// sphere at the capsule point straight above, and is close to the true capsule's occlusion (within the sphere
    /// approximation: the true capsule blocks more).
    /// </summary>
    [Fact]
    public void GroundUnderACapsuleIsOccluded()
    {
        var capsule = new OccluderCapsule(new Vector3(-0.3f, 0.2f, 0f), new Vector3(0.3f, 0.2f, 0f), 0.1f);
        var p = new Vector3(0.1f, 0f, 0f);
        var occlusion = AoMath.CapsuleOcclusion(p, Vector3.UnitY, capsule);
        var sphere = AoMath.SphereFormFactor(1f, 0.25f);
        Assert.Equal(sphere, occlusion, 5);
        var trueCapsule = MonteCarloOcclusion(p, capsule.A, capsule.B, capsule.Radius, 400_000);
        Assert.InRange(occlusion, 0.5f * trueCapsule, trueCapsule + 0.006f);
        // Touching ground (center one radius up) is almost fully occluded.
        Assert.True(AoMath.CapsuleOcclusion(new Vector3(0f, 0.1f, 0f), Vector3.UnitY, capsule) > 0.9f);
    }

    [Fact]
    public void CapsuleDoesNotShadowItsOwnSurfaceOrThingsBehindTheReceiver()
    {
        var sphere = new OccluderCapsule(new Vector3(0f, 1f, 0f), new Vector3(0f, 1f, 0f), 0.2f);
        // A point on the sphere's own top, facing up: the sphere is below its tangent plane.
        Assert.Equal(0f, AoMath.CapsuleOcclusion(new Vector3(0f, 1.2f, 0f), Vector3.UnitY, sphere));
        // A point on its side facing out.
        Assert.Equal(0f, AoMath.CapsuleOcclusion(new Vector3(0.2f, 1f, 0f), Vector3.UnitX, sphere));
        // A wall facing away from the sphere (sphere behind the wall).
        Assert.Equal(0f, AoMath.CapsuleOcclusion(new Vector3(0.5f, 0.6f, 0f), Vector3.UnitX, sphere));
        // Beyond the fade end nothing; inside the fade it shrinks smoothly.
        Assert.Equal(0f, AoMath.CapsuleOcclusion(new Vector3(0f, 1f - AoMath.CapsuleFadeEnd * 0.2f - 0.01f, 0f), Vector3.UnitY, sphere));
        var near = AoMath.CapsuleOcclusion(new Vector3(0f, 0.5f, 0f), Vector3.UnitY, sphere);
        var mid = AoMath.CapsuleOcclusion(new Vector3(0f, 0.2f, 0f), Vector3.UnitY, sphere);
        Assert.True(near > mid && mid > 0f, $"near {near}, mid {mid}");
    }

    [Fact]
    public void CapsuleVisibilityMultipliesOccluders()
    {
        var capsule = new OccluderCapsule(new Vector3(0f, 0.3f, 0f), new Vector3(0f, 0.3f, 0f), 0.15f);
        var one = AoMath.CapsuleOcclusion(Vector3.Zero, Vector3.UnitY, capsule);
        var visibility = AoMath.CapsuleVisibility(Vector3.Zero, Vector3.UnitY, [capsule, capsule], 0.5f);
        Assert.Equal((1f - 0.5f * one) * (1f - 0.5f * one), visibility, 5);
        Assert.Equal(1f, AoMath.CapsuleVisibility(Vector3.Zero, Vector3.UnitY, [capsule], 0f));
    }

    [Fact]
    public void ClosestPointToTheUpRayClampsToTheSegment()
    {
        var up = Vector3.UnitY;
        Assert.Equal(new Vector3(0f, 1f, 0f), AoMath.SegmentPointClosestToRay(new Vector3(-1f, 1f, 0f), new Vector3(1f, 1f, 0f), Vector3.Zero, up));
        Assert.Equal(new Vector3(1f, 1f, 0f), AoMath.SegmentPointClosestToRay(new Vector3(1f, 1f, 0f), new Vector3(3f, 1f, 0f), Vector3.Zero, up));
        // Segment below the receiver: closest point to the receiver itself (ray parameter clamped at 0).
        Assert.Equal(new Vector3(0f, -1f, 0f), AoMath.SegmentPointClosestToRay(new Vector3(-1f, -1f, 0f), new Vector3(1f, -1f, 0f), Vector3.Zero, up));
    }

    [Fact]
    public void ChainBuildsOneCapsulePerLink()
    {
        var capsules = new List<OccluderCapsule>();
        AoMath.AppendChain([Vector3.Zero, Vector3.UnitX, 2f * Vector3.UnitX], [0.1f, 0.2f, 0.3f], capsules);
        Assert.Equal([new OccluderCapsule(Vector3.Zero, Vector3.UnitX, 0.15f), new OccluderCapsule(Vector3.UnitX, 2f * Vector3.UnitX, 0.25f)], capsules);
        capsules.Clear();
        AoMath.AppendChain([Vector3.UnitY], [0.4f], capsules);
        Assert.Equal([new OccluderCapsule(Vector3.UnitY, Vector3.UnitY, 0.4f)], capsules);
    }

    /// <summary>Groups follow the chains (never span two creatures), hold at most CapsuleGroupSize capsules and bound every capsule's influence.</summary>
    [Fact]
    public void GroupsFollowChainsAndBoundTheInfluence()
    {
        var capsules = new List<OccluderCapsule>();
        var centers = Enumerable.Range(0, 11).Select(i => new Vector3(0.2f * i, 0.3f, 0f)).ToArray();
        AoMath.AppendChain(centers, Enumerable.Repeat(0.1f, 11).ToArray(), capsules);
        AoMath.AppendChain([new Vector3(5f, 0.3f, 0f), new Vector3(5.2f, 0.3f, 0f)], [0.1f, 0.1f], capsules);
        var groups = new List<CapsuleGroup>();
        AoMath.BuildGroups(capsules.ToArray(), groups);
        Assert.Equal([(0, 8), (8, 2), (10, 1)], groups.Select(group => (group.First, group.Count)));
        foreach (var group in groups)
        {
            for (var i = group.First; i < group.First + group.Count; i++)
            {
                var capsule = capsules[i];
                Assert.True(Vector3.Distance(group.Center, 0.5f * (capsule.A + capsule.B)) + AoMath.InfluenceRadius(capsule) <= group.Radius + 1e-5f);
            }
        }
    }

    [Fact]
    public void SampleCountsMapToSlicesAndSteps()
    {
        Assert.Equal((1, 3), AoMath.SliceSteps(6));
        Assert.Equal((2, 2), AoMath.SliceSteps(8));
        Assert.Equal((2, 3), AoMath.SliceSteps(12));
        Assert.Equal(6, AoMath.NearestSampleCount(1));
        Assert.Equal(8, AoMath.NearestSampleCount(7));
        Assert.Equal(12, AoMath.NearestSampleCount(10));
        Assert.Equal(12, AoMath.NearestSampleCount(64));
    }

    [Fact]
    public void ParamsApplyAoKeysAndDebugViews()
    {
        var settings = new RenderSettings();
        Assert.Equal(0f, settings.AoDirect);
        var log = new StringWriter();
        settings.Apply(Params("ao.radius = 0.5\nao.strength = 2\nao.samples = 7\nao.direct = 0.3\nao.capsule.enabled = 0\nao.capsule.strength = 0.4\ndebug.view = ao_small\n"), log);
        Assert.Equal(0.5f, settings.AoRadius);
        Assert.Contains("ao.radius", log.ToString());
        Assert.Equal(1f, settings.AoStrength);
        Assert.Equal(8, settings.AoSamples);
        Assert.Equal(0.3f, settings.AoDirect);
        Assert.False(settings.AoCapsuleEnabled);
        Assert.Equal(0.4f, settings.AoCapsuleStrength);
        Assert.Equal(DebugView.AoSmall, settings.DebugView);
        Assert.True(settings.TaaAllowedInView);
        foreach (var (name, view) in new[] { ("ao_probe", DebugView.AoProbe), ("ao_capsule", DebugView.AoCapsule), ("ao", DebugView.Ao) })
        {
            settings.Apply(Params($"debug.view = {name}\n"));
            Assert.Equal(view, settings.DebugView);
        }
        settings.Apply(Params("debug.view = shadow\n"));
        Assert.False(settings.TaaAllowedInView);
    }

    /// <summary>The testbed params files write every ao.* key (P1: all values written).</summary>
    [Theory]
    [InlineData("testbed/assets/testbed.params")]
    [InlineData("testbed/assets/a2_shaft.params")]
    public void ParamsFilesWriteEveryAoKey(string relative)
    {
        var file = ParamFile.Load(Path.Combine(RepoRoot(), relative));
        foreach (var key in new[] { "ao.radius", "ao.strength", "ao.samples", "ao.direct", "ao.capsule.enabled", "ao.capsule.strength" })
            Assert.True(file.TryGetString(key, out _), $"{relative} lacks {key}");
    }

    [Fact]
    public void MaterialsAoSmallIsOptionalAndAlwaysWritten()
    {
        const string text = "# x\nmaterial.M.a = 0\nmaterial.M.avg_color = 808080\nmaterial.M.emissive = 0\nmaterial.M.emissive_color = 808080\nmaterial.M.emissive_kind = lamp\nmaterial.M.row = r\nmaterial.M.row2 = none\nmaterial.M.row2_weight = 0\nmaterial.M.shading = palette\nmaterial.M.t = 0\n";
        var entry = Assert.Single(MaterialsFile.Parse(text, "old.materials"));
        Assert.Equal(1f, entry.AoSmall);
        Assert.Contains("material.M.ao_small = 1", MaterialsFile.Write([entry]));
        var tuned = Assert.Single(MaterialsFile.Parse(text + "material.M.ao_small = 0.25\n", "new.materials"));
        Assert.Equal(0.25f, tuned.AoSmall);
        Assert.Throws<FormatException>(() => MaterialsFile.Parse(text + "material.M.ao_small = -1\n", "bad.materials"));
    }

    /// <summary>
    /// Cosine-weighted share of the upper hemisphere (about +Y) at <paramref name="p"/> whose rays hit the capsule
    /// a–b / radius (a = b: sphere). Seeded, stratified in cos²θ (cosine weighting) × φ.
    /// </summary>
    private static float MonteCarloOcclusion(Vector3 p, Vector3 a, Vector3 b, float radius, int samples)
    {
        var random = new Random(1234);
        var hits = 0;
        for (var i = 0; i < samples; i++)
        {
            var u = random.NextDouble();
            var v = random.NextDouble();
            var sinTheta = Math.Sqrt(u);
            var phi = 2 * Math.PI * v;
            var dir = new Vector3((float)(sinTheta * Math.Cos(phi)), (float)Math.Sqrt(1 - u), (float)(sinTheta * Math.Sin(phi)));
            if (RayHitsCapsule(p, dir, a, b, radius))
                hits++;
        }
        return hits / (float)samples;
    }

    // Ray–capsule test: closest points of the ray (as a 100 m segment) and the capsule axis (Ericson, Real-Time Collision Detection 5.1.9).
    private static bool RayHitsCapsule(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, float radius)
    {
        var d1 = b - a;
        var d2 = dir * 100f;
        var r = a - origin;
        var lengthSquared = Vector3.Dot(d1, d1);
        var e = Vector3.Dot(d2, d2);
        var f = Vector3.Dot(d2, r);
        float s;
        float t;
        if (lengthSquared <= 1e-12f)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            var c = Vector3.Dot(d1, r);
            var along = Vector3.Dot(d1, d2);
            var denominator = lengthSquared * e - along * along;
            s = denominator != 0f ? Math.Clamp((along * f - c * e) / denominator, 0f, 1f) : 0f;
            t = (along * s + f) / e;
            if (t < 0f)
            {
                t = 0f;
                s = Math.Clamp(-c / lengthSquared, 0f, 1f);
            }
            else if (t > 1f)
            {
                t = 1f;
                s = Math.Clamp((along - c) / lengthSquared, 0f, 1f);
            }
        }
        var closest = a + d1 * s - (origin + d2 * t);
        return closest.LengthSquared() <= radius * radius;
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }
}

/// <summary>D22 small-radius AO through the real pipeline (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class AoGpuTests
{
    private const int Size = 256;

    /// <summary>
    /// A box standing on the ground, seen from the front (debug.view = ao_small): open ground stays unoccluded (a flat plane
    /// must not occlude itself), the crease where the ground meets the box face darkens, and the capsule view without
    /// occluders is white.
    /// </summary>
    [Fact]
    public void CreaseDarkensAndFlatGroundStaysOpen()
    {
        var scene = new Scene("aocrease");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-10f, -0.1f, -10f), new Vector3(10f, 0f, 10f)));
        scene.Meshes.Add(BuiltinScenes.Box("box", new Vector3(-0.5f, 0f, -0.5f), new Vector3(0.5f, 1f, 0.5f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 3f, 0f, 0f, 0f));
        var position = new Vector3(0f, 2f, 4f);
        var (yaw, pitch) = MathUtil.YawPitchFromForward(-position);
        scene.Camera = new CameraPose(position, yaw, pitch);

        var settings = new RenderSettings { DebugView = DebugView.AoSmall, BloomEnabled = false };
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        var viewProj = FlyCamera.View(scene.DefaultCamera()) * Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * MathUtil.DegToRad, 1f, Renderer.NearPlane, 1000f);
        var open = Mean(result, viewProj, x => new Vector3(x, 0f, 1.8f));
        var crease = Mean(result, viewProj, x => new Vector3(x, 0f, 0.53f));
        Assert.True(open > 235, $"open ground small AO {open} (expected near white)");
        Assert.True(crease + 25 < open, $"crease {crease} not darker than open ground {open}");

        settings.DebugView = DebugView.AoCapsule;
        var capsule = Headless.Render(scene, Size, Size, settings);
        Assert.True(Mean(capsule, viewProj, x => new Vector3(x, 0f, 0.53f)) > 250);
    }

    // Mean grey along x = -0.3..0.3 (the per-pixel GTAO noise is not converged without TAA).
    private static float Mean(HeadlessResult result, Matrix4x4 viewProj, Func<float, Vector3> point)
    {
        var sum = 0f;
        const int count = 25;
        for (var i = 0; i < count; i++)
        {
            var clip = Vector4.Transform(new Vector4(point(-0.3f + 0.6f * i / (count - 1)), 1f), viewProj);
            var x = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
            var y = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
            sum += result.Pixels[(y * result.Width + x) * 4];
        }
        return sum / count;
    }
}
