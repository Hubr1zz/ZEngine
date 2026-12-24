using System.Buffers.Binary;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>CPU probe bake (ProbeBaker / ProbeVolume / ProbeCache) and the triangle BVH it traces against.</summary>
public sealed class ProbeTests
{
    private static readonly Vector3[] Axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];

    /// <summary>Bake settings with a small grid; misses see sky_radiance x luminance(clear.color).</summary>
    private static RenderSettings Settings(float skyRadiance, Vector3 clearColor, int rays = 256)
    {
        return new RenderSettings { ProbeEnabled = true, ProbeSpacing = 1f, ProbeRays = rays, ProbeBounces = 2, ProbeSkyRadiance = skyRadiance, ClearColor = clearColor };
    }

    private static Scene SceneWith(string name, params (Vector3 Min, Vector3 Max)[] boxes)
    {
        var scene = new Scene(name);
        var material = scene.DefaultMaterialIndex();
        foreach (var (min, max) in boxes)
        {
            scene.Meshes.Add(BuiltinScenes.Box($"box{scene.Meshes.Count}", min, max));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, material));
        }
        return scene;
    }

    /// <summary>Index of the probe closest to <paramref name="point"/>.</summary>
    private static int Nearest(ProbeVolume volume, Vector3 point)
    {
        var g = (point - volume.Origin) / volume.Spacing;
        var x = Math.Clamp((int)MathF.Round(g.X), 0, volume.DimX - 1);
        var y = Math.Clamp((int)MathF.Round(g.Y), 0, volume.DimY - 1);
        var z = Math.Clamp((int)MathF.Round(g.Z), 0, volume.DimZ - 1);
        return volume.Index(x, y, z);
    }

    [Fact]
    public void EmptySceneIrradianceIsPiTimesSkyRadiance()
    {
        const float sky = 2f;
        var volume = ProbeBaker.Bake(new Scene("empty"), Settings(sky, Vector3.One));
        var expected = MathF.PI * sky;
        for (var index = 0; index < volume.Count; index++)
        {
            foreach (var n in Axes.Append(Vector3.Normalize(new Vector3(1f, 2f, 3f))))
            {
                var e = volume.Irradiance(index, n, sky);
                Assert.True(MathF.Abs(e - expected) <= 0.02f * expected, $"probe {index} normal {n}: {e} vs {expected}");
            }
        }
    }

    /// <summary>
    /// A cavity enclosed by walls 1.5 to 1.75 m thick, no lights, no emissive surfaces, bright sky outside: no indirect
    /// light inside. The thicker low walls move the grid origin so no probe lies on the cavity's inner faces: probes
    /// exactly on its edges see the sky through the seams between the wall boxes, and the denoise would carry that into
    /// the cavity.
    /// </summary>
    [Fact]
    public void ClosedBoxWithoutLightsHasNoIndirectLight()
    {
        var scene = SceneWith("closed",
            (new Vector3(-3.75f, -3.75f, -3.75f), new Vector3(3.5f, -2f, 3.5f)),
            (new Vector3(-3.75f, 2f, -3.75f), new Vector3(3.5f, 3.5f, 3.5f)),
            (new Vector3(-3.75f, -2f, -3.75f), new Vector3(-2f, 2f, 3.5f)),
            (new Vector3(2f, -2f, -3.75f), new Vector3(3.5f, 2f, 3.5f)),
            (new Vector3(-2f, -2f, -3.75f), new Vector3(2f, 2f, -2f)),
            (new Vector3(-2f, -2f, 2f), new Vector3(2f, 2f, 3.5f)));
        var volume = ProbeBaker.Bake(scene, Settings(1000f, Vector3.One));
        var inside = 0;
        for (var index = 0; index < volume.Count; index++)
        {
            var p = volume.Position(index);
            if (MathF.Abs(p.X) > 1.9f || MathF.Abs(p.Y) > 1.9f || MathF.Abs(p.Z) > 1.9f)
                continue;
            inside++;
            Assert.True(volume.IsValid(index), $"cavity probe {index} at {p} is invalid");
            foreach (var n in Axes)
                Assert.Equal(0f, volume.Irradiance(index, n, 1000f));
        }
        Assert.True(inside > 0, "no probe inside the cavity");
        // Outside the box the sky is visible.
        Assert.True(volume.Irradiance(Nearest(volume, new Vector3(-4f, 4f, -4f)), Vector3.UnitY, 1000f) > 100f);
    }

    [Fact]
    public void ProbesInsideASolidCubeAreInvalid()
    {
        var volume = ProbeBaker.Bake(SceneWith("solid", (new Vector3(-2f), new Vector3(2f))), Settings(1f, Vector3.One));
        var inside = 0;
        for (var index = 0; index < volume.Count; index++)
        {
            var p = volume.Position(index);
            if (MathF.Abs(p.X) < 1.9f && MathF.Abs(p.Y) < 1.9f && MathF.Abs(p.Z) < 1.9f)
            {
                inside++;
                Assert.False(volume.IsValid(index), $"probe {index} at {p} inside the cube is valid");
                continue;
            }
            if (MathF.Abs(p.X) > 2.1f || MathF.Abs(p.Y) > 2.1f || MathF.Abs(p.Z) > 2.1f)
                Assert.True(volume.IsValid(index), $"probe {index} at {p} outside the cube is invalid");
        }
        Assert.True(inside > 0, "no probe inside the cube");
    }

    private static Scene LitFloor()
    {
        var scene = SceneWith("floor", (new Vector3(-5f, -0.2f, -5f), new Vector3(5f, 0f, 5f)));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 3f, 0f, 0f, 0f));
        return scene;
    }

    [Fact]
    public void BakeIsBitIdenticalAndTheHashFollowsItsInputs()
    {
        var settings = Settings(10f, Vector3.Zero, 64);
        var a = ProbeBaker.Bake(LitFloor(), settings);
        var b = ProbeBaker.Bake(LitFloor(), settings);
        Assert.Equal(a.ShOpen, b.ShOpen);
        Assert.Equal(a.ShClosed, b.ShClosed);
        Assert.Equal(a.Aux, b.Aux);
        Assert.Equal(a.Walls, b.Walls);

        byte[] glb = [1, 2, 3, 4];
        var lights = LitFloor().Lights;
        var hash = ProbeCache.ComputeHash(glb, ProbeCache.BakeKey(settings, lights, Palette.Default));
        Assert.Equal(hash, ProbeCache.ComputeHash(glb, ProbeCache.BakeKey(settings, lights, Palette.Default)));
        var moreRays = Settings(10f, Vector3.Zero, 128);
        Assert.NotEqual(hash, ProbeCache.ComputeHash(glb, ProbeCache.BakeKey(moreRays, lights, Palette.Default)));
        Assert.NotEqual(hash, ProbeCache.ComputeHash([1, 2, 3, 5], ProbeCache.BakeKey(settings, lights, Palette.Default)));
        // Runtime-only values do not re-bake.
        var tuned = Settings(10f, Vector3.Zero, 64);
        tuned.Exposure = 0.5f;
        tuned.LouverOpenness = 0.1f;
        tuned.ProbeIntensity = 4f;
        Assert.Equal(hash, ProbeCache.ComputeHash(glb, ProbeCache.BakeKey(tuned, lights, Palette.Default)));
    }

    [Fact]
    public void CacheFileRoundTrips()
    {
        var volume = ProbeBaker.Bake(LitFloor(), Settings(10f, Vector3.Zero, 32));
        var path = Path.Combine(Path.GetTempPath(), $"zengine-probe-test-{Environment.ProcessId}.probes");
        byte[] hash = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
        try
        {
            ProbeCache.Save(path, hash, volume);
            Assert.True(ProbeCache.TryLoad(path, hash, out var loaded));
            Assert.Equal(volume.ShOpen, loaded!.ShOpen);
            Assert.Equal(volume.Sky, loaded.Sky);
            Assert.Equal(volume.Aux, loaded.Aux);
            Assert.Equal(volume.Walls, loaded.Walls);
            Assert.Equal(volume.DimZ, loaded.DimZ);
            hash[0] ^= 1;
            Assert.False(ProbeCache.TryLoad(path, hash, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>D24: the light of the sky is stored on its own, so its brightness needs no new bake; panels are sky or lamp by their kind.</summary>
    [Fact]
    public void TheSkyIsStoredApartFromTheLights()
    {
        var dim = ProbeBaker.Bake(LitFloor(), Settings(10f, new Vector3(0.5f), 64));
        var bright = ProbeBaker.Bake(LitFloor(), Settings(40f, new Vector3(0.5f), 64));
        var dark = ProbeBaker.Bake(LitFloor(), Settings(10f, Vector3.Zero, 64));
        Assert.Equal(dim.Sky, bright.Sky);
        Assert.Equal(dim.ShOpen, bright.ShOpen);
        Assert.Equal(dark.ShOpen, dim.ShOpen);
        Assert.All(dark.Sky, value => Assert.Equal(0f, value));
        Assert.Contains(dim.Sky, value => value > 0f);

        foreach (var kind in (ReadOnlySpan<EmissiveKind>)[EmissiveKind.Lamp, EmissiveKind.Sky])
        {
            var scene = SceneWith("panel", (new Vector3(-5f, -0.2f, -5f), new Vector3(5f, 0f, 5f)));
            scene.Materials[0] = scene.Materials[0] with { Emissive = true, EmissiveKind = kind };
            var volume = ProbeBaker.Bake(scene, Settings(10f, Vector3.Zero, 64));
            Assert.Equal(kind == EmissiveKind.Lamp, volume.ShOpen.Any(value => value > 0f));
            Assert.Equal(kind == EmissiveKind.Sky, volume.Sky.Any(value => value > 0f));
        }
    }

    /// <summary>The bounce light of a light that follows the sky (light.follow_sky) is stored with the sky, and is as strong as before under the sky of the bake.</summary>
    /// <param name="tolerance">After the first bounce each part is reshaped on its own (<see cref="ProbeVolume.Irradiance(ReadOnlySpan{float}, Vector3)"/>), so the sum is no longer the same to the bit.</param>
    [Theory]
    [InlineData(1, 1e-5f)]
    [InlineData(2, 5e-3f)]
    public void ALightThatFollowsTheSkyIsStoredWithIt(int bounces, float tolerance)
    {
        const float sky = 40f;
        var settings = Settings(sky, Vector3.Zero, 64);
        settings.ProbeBounces = bounces;
        var fill = new Light(LightType.Point, new Vector3(1f, 2f, 0f), -Vector3.UnitY, Vector3.One, 5f, 0f, 0f, 0f) { Name = "fill" };
        ProbeVolume Bake(RenderSettings with, params Light[] lights)
        {
            var scene = LitFloor();
            scene.Lights.AddRange(lights);
            return ProbeBaker.Bake(scene, with);
        }
        var plain = Bake(settings, fill);
        var following = Bake(settings, fill with { FollowsSky = true });
        Assert.Equal(Bake(settings).ShOpen, following.ShOpen);
        Assert.All(plain.Sky, value => Assert.Equal(0f, value));
        var brightest = plain.ShOpen.Max();
        for (var i = 0; i < plain.ShOpen.Length; i++)
            Assert.Equal(plain.ShOpen[i], following.ShOpen[i] + following.Sky[i] * sky, brightest * tolerance);
        Assert.NotEqual(ProbeCache.LightKey([fill]), ProbeCache.LightKey([fill with { FollowsSky = true }]));

        // The main light follows sun.intensity, and without a sky there is no part to put the light in.
        var sun = LitFloor();
        sun.Lights[0] = sun.Lights[0] with { FollowsSky = true };
        Assert.Equal(Bake(settings).ShOpen, ProbeBaker.Bake(sun, settings).ShOpen);
        var noSky = Settings(0f, Vector3.Zero, 64);
        noSky.ProbeBounces = bounces;
        Assert.Equal(Bake(noSky, fill).ShOpen, Bake(noSky, fill with { FollowsSky = true }).ShOpen);
    }

    /// <summary>Above a floor lit from straight above (black sky): more light arrives from below than from above.</summary>
    [Fact]
    public void BounceLightComesFromTheLitFloor()
    {
        var volume = ProbeBaker.Bake(LitFloor(), Settings(10f, Vector3.Zero));
        var index = Nearest(volume, new Vector3(0f, 1f, 0f));
        Assert.True(volume.IsValid(index));
        var down = volume.Irradiance(index, -Vector3.UnitY, 10f);
        var up = volume.Irradiance(index, Vector3.UnitY, 10f);
        Assert.True(down > up, $"down {down} <= up {up}");
        // Close to an infinite white floor: E_down ≈ albedo (0.95) x 3 lux.
        Assert.InRange(down, 1.5f, 3f);
    }

    [Fact]
    public void BvhMatchesBruteForce()
    {
        var random = new Random(1234);
        float Next(float scale) => (float)(random.NextDouble() * 2.0 - 1.0) * scale;
        var triangles = new List<BvhTriangle>();
        for (var i = 0; i < 600; i++)
        {
            var center = new Vector3(Next(10f), Next(10f), Next(10f));
            var size = 0.2f + (float)random.NextDouble() * 2f;
            triangles.Add(new BvhTriangle(center + new Vector3(Next(size), Next(size), Next(size)), center + new Vector3(Next(size), Next(size), Next(size)), center + new Vector3(Next(size), Next(size), Next(size)), i, false, i % 3 != 0));
        }
        var bvh = new TriangleBvh(triangles);
        Assert.Equal(triangles.Count, bvh.TriangleCount);
        var hits = 0;
        for (var r = 0; r < 4000; r++)
        {
            var origin = new Vector3(Next(14f), Next(14f), Next(14f));
            var direction = Vector3.Normalize(new Vector3(Next(1f), Next(1f), Next(1f)) + new Vector3(1e-3f));
            var maxDistance = r % 2 == 0 ? 1e5f : 6f;
            var (bestDistance, bestMaterial, bestBack, anyShadow) = BruteForce(triangles, origin, direction, maxDistance);
            var hit = bvh.Intersect(origin, direction, maxDistance, out var result);
            Assert.Equal(bestMaterial >= 0, hit);
            Assert.Equal(anyShadow, bvh.Occluded(origin, direction, maxDistance));
            if (!hit)
                continue;
            hits++;
            Assert.Equal(bestDistance, result.Distance, 1e-4f);
            Assert.Equal(bestMaterial, bvh.Triangle(result.Triangle).Material);
            Assert.Equal(bestBack, result.BackFace);
        }
        Assert.True(hits > 400, $"only {hits} rays hit; the test scene is too sparse");
    }

    private static (float Distance, int Material, bool Back, bool AnyShadow) BruteForce(List<BvhTriangle> triangles, Vector3 origin, Vector3 direction, float maxDistance)
    {
        var best = maxDistance;
        var material = -1;
        var back = false;
        var anyShadow = false;
        foreach (var t in triangles)
        {
            var e1 = t.B - t.A;
            var e2 = t.C - t.A;
            var p = Vector3.Cross(direction, e2);
            var det = Vector3.Dot(e1, p);
            if (MathF.Abs(det) < 1e-12f)
                continue;
            var inverse = 1f / det;
            var s = origin - t.A;
            var u = Vector3.Dot(s, p) * inverse;
            var q = Vector3.Cross(s, e1);
            var v = Vector3.Dot(direction, q) * inverse;
            var distance = Vector3.Dot(e2, q) * inverse;
            if (u < 0f || u > 1f || v < 0f || u + v > 1f || distance <= 1e-6f || distance >= maxDistance)
                continue;
            anyShadow |= t.CastsShadow;
            if (distance >= best)
                continue;
            best = distance;
            material = t.Material;
            back = det < 0f;
        }
        return (best, material, back, anyShadow);
    }

    /// <summary>Denoise: a constant field over valid probes stays constant (edges and invalid neighbors included).</summary>
    [Fact]
    public void SmoothingKeepsAConstantFieldConstant()
    {
        var volume = new ProbeVolume(Vector3.Zero, 1f, 5, 4, 3);
        for (var index = 0; index < volume.Count; index++)
            volume.Aux[index * ProbeVolume.AuxBytes + 1] = 255;
        volume.Aux[volume.Index(2, 1, 1) * ProbeVolume.AuxBytes + 1] = 0;
        var sh = new float[volume.Count * ProbeVolume.Coefficients];
        for (var index = 0; index < volume.Count; index++)
        {
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
                sh[index * ProbeVolume.Coefficients + c] = volume.IsValid(index) ? 1.5f + c : 0f;
        }
        ProbeBaker.Smooth(volume, sh);
        for (var index = 0; index < volume.Count; index++)
        {
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
            {
                var expected = volume.IsValid(index) ? 1.5f + c : 0f;
                Assert.Equal(expected, sh[index * ProbeVolume.Coefficients + c], 5);
            }
        }
    }

    /// <summary>Denoise: an invalid probe's (huge) value neither leaks into its neighbors nor is overwritten.</summary>
    [Fact]
    public void SmoothingIgnoresInvalidProbes()
    {
        var volume = new ProbeVolume(Vector3.Zero, 1f, 3, 3, 3);
        for (var index = 0; index < volume.Count; index++)
            volume.Aux[index * ProbeVolume.AuxBytes + 1] = 255;
        var center = volume.Index(1, 1, 1);
        volume.Aux[center * ProbeVolume.AuxBytes + 1] = 0;
        var sh = new float[volume.Count * ProbeVolume.Coefficients];
        sh[center * ProbeVolume.Coefficients] = 1e6f;
        ProbeBaker.Smooth(volume, sh);
        Assert.Equal(1e6f, sh[center * ProbeVolume.Coefficients]);
        for (var index = 0; index < volume.Count; index++)
        {
            if (index != center)
                Assert.Equal(0f, sh[index * ProbeVolume.Coefficients]);
        }
    }

    [Fact]
    public void GridGrowsItsSpacingToFitTheProbeCap()
    {
        var volume = ProbeBaker.CreateGrid((Vector3.Zero, new Vector3(99f)), 1f, 20000, null);
        Assert.True(volume.Count <= 20000, $"{volume.Count} probes");
        Assert.True(volume.Spacing > 1f);
        var last = volume.Position(volume.DimX - 1, volume.DimY - 1, volume.DimZ - 1);
        Assert.True(last.X >= 99.5f - 1e-3f && last.Y >= 99.5f - 1e-3f && last.Z >= 99.5f - 1e-3f, $"grid ends at {last}");
    }

    [Fact]
    public void GridKeepsEveryAxisWithinTheTextureLimit()
    {
        var volume = ProbeBaker.CreateGrid((Vector3.Zero, new Vector3(10000f, 1f, 1f)), 0.1f, 4_000_000, null);
        Assert.True(volume.DimX <= ProbeBaker.MaxAxisCount && volume.DimY <= ProbeBaker.MaxAxisCount && volume.DimZ <= ProbeBaker.MaxAxisCount, $"{volume.DimX}x{volume.DimY}x{volume.DimZ}");
        var last = volume.Position(volume.DimX - 1, volume.DimY - 1, volume.DimZ - 1);
        Assert.True(last.X >= 10000.5f - 1e-2f, $"grid ends at {last}");
    }

    private static Palette PaletteWith(params (string Name, int Index)[] rows)
    {
        return new Palette("test", rows.Select(row => new PaletteRow(row.Name, row.Index, false, [new PaletteStop(0f, Vector3.One)], Vector3.One, 0, 0f)));
    }

    [Fact]
    public void BakeKeyFollowsTheBounceRowPaletteIndex()
    {
        var settings = new RenderSettings();
        Light[] lights = [new Light(LightType.Point, Vector3.Zero, -Vector3.UnitY, Vector3.One, 10f, 0f, 0f, 0f) { Name = "lamp", BounceRow = "warm" }];
        var key = ProbeCache.BakeKey(settings, lights, PaletteWith(("cold", 0), ("warm", 1)));
        Assert.Contains("light.lamp.bounce_row=warm@1", key);
        // Another row moving leaves the key alone; the bounce row's own index changing re-bakes.
        Assert.Equal(key, ProbeCache.BakeKey(settings, lights, PaletteWith(("warm", 1), ("cold", 2))));
        Assert.NotEqual(key, ProbeCache.BakeKey(settings, lights, PaletteWith(("warm", 0), ("cold", 1))));
        Assert.Contains("light.lamp.bounce_row=warm@-1", ProbeCache.BakeKey(settings, lights, PaletteWith(("cold", 0))));
    }

    private static void WriteTriangleBin(string path, params float[] positions)
    {
        var bytes = new byte[positions.Length * sizeof(float)];
        for (var i = 0; i < positions.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), positions[i]);
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public void SourceHashCoversExternalGltfBuffers()
    {
        Assert.Equal(new Scene("builtin").SourceHash, new Scene("builtin").SourceHash);
        Assert.NotEqual(new Scene("builtin").SourceHash, new Scene("other").SourceHash);

        var directory = Path.Combine(Path.GetTempPath(), $"zengine-gltf-test-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            const string gltf = """
                {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
                 "meshes":[{"primitives":[{"attributes":{"POSITION":0}}]}],
                 "buffers":[{"uri":"tri.bin","byteLength":36}],
                 "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36}],
                 "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}]}
                """;
            var path = Path.Combine(directory, "tri.gltf");
            File.WriteAllText(path, gltf);
            var bin = Path.Combine(directory, "tri.bin");
            WriteTriangleBin(bin, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
            var first = GltfLoader.Load(path, TextWriter.Null).SourceHash;
            Assert.Equal(first, GltfLoader.Load(path, TextWriter.Null).SourceHash);
            // Same bounds, different vertex order: only the external .bin changes.
            WriteTriangleBin(bin, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 0f);
            Assert.NotEqual(first, GltfLoader.Load(path, TextWriter.Null).SourceHash);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void HalfConversionClampsToTheHalfRange()
    {
        float[] values = [1e6f, -1e6f, float.PositiveInfinity, float.NegativeInfinity, float.NaN, 1.5f];
        var bytes = ProbeResources.ToHalves(values);
        var halves = Enumerable.Range(0, values.Length).Select(i => (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(i * 2))).ToArray();
        Assert.All(halves, half => Assert.True(float.IsFinite(half), $"{half}"));
        Assert.InRange(halves[0], 64900f, 65504f);
        Assert.InRange(halves[1], -65504f, -64900f);
        Assert.InRange(halves[2], 64900f, 65504f);
        Assert.InRange(halves[3], -65504f, -64900f);
        Assert.Equal(0f, halves[4]);
        Assert.Equal(1.5f, halves[5]);
    }

    private static Vector3 AxisVector(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };

    /// <summary>
    /// 2000 triangles at geometrically shrinking positions, taking turns along x, y and z (32x smaller every third one; the
    /// tail falls below the split threshold or underflows to the origin), each centered on its axis. Each one sits alone in
    /// the top centroid bin, so binned SAH can only peel it off, one triangle per level; below
    /// <see cref="TriangleBvh.MaxSahDepth"/> the median split takes over. Traces match brute force.
    /// </summary>
    [Fact]
    public void DegenerateSahInputBuildsABoundedTreeAndTraces()
    {
        var triangles = new List<BvhTriangle>();
        for (var j = 0; j < 2000; j++)
        {
            var axis = j % 3;
            var scale = 1e15f * MathF.Pow(32f, -(j / 3));
            var p = AxisVector(axis) * scale;
            var u = AxisVector((axis + 1) % 3) * (0.5f * scale);
            var v = AxisVector((axis + 2) % 3) * (0.5f * scale);
            triangles.Add(new BvhTriangle(p + u, p + v, p - u - v, j, true, true));
        }
        var bvh = new TriangleBvh(triangles);
        Assert.InRange(bvh.Depth, TriangleBvh.MaxSahDepth + 1, TriangleBvh.MaxSahDepth + 12);
        foreach (var j in (int[])[0, 31, 60, 91, 150])
        {
            var axis = j % 3;
            var scale = 1e15f * MathF.Pow(32f, -(j / 3));
            var side = AxisVector((axis + 1) % 3) + AxisVector((axis + 2) % 3);
            // Inside triangle j (u = v = 0.1 scale) and through its uncovered corner (u = v = 0.4 scale).
            foreach (var spread in (float[])[0.1f, 0.4f])
            {
                var origin = AxisVector(axis) * (2f * scale) + side * (spread * scale);
                var (bestDistance, bestMaterial, _, anyShadow) = BruteForce(triangles, origin, -AxisVector(axis), float.MaxValue);
                Assert.Equal(bestMaterial >= 0, bvh.Intersect(origin, -AxisVector(axis), float.MaxValue, out var hit));
                Assert.Equal(anyShadow, bvh.Occluded(origin, -AxisVector(axis), float.MaxValue));
                if (bestMaterial < 0)
                    continue;
                Assert.Equal(bestMaterial, bvh.Triangle(hit.Triangle).Material);
                Assert.Equal(bestDistance, hit.Distance, bestDistance * 1e-5f);
            }
        }
    }
}
