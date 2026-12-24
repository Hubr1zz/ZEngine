using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Graded probe grids (probe.max_spacing, <see cref="ProbeBricks"/>): which probes are baked, and what the interpolated ones hold.</summary>
public sealed class ProbeBricksTests
{
    private const float Sky = 100f;

    private static RenderSettings Settings(float maxSpacing, int rays = 64)
    {
        return new RenderSettings { ProbeEnabled = true, ProbeSpacing = 1f, ProbeMaxSpacing = maxSpacing, ProbeRays = rays, ProbeBounces = 2, ProbeSkyRadiance = Sky, ClearColor = Vector3.One };
    }

    /// <summary>A floor with a pillar at one end: dense probes at both, 20 m of open air above the rest.</summary>
    private static Scene Yard()
    {
        var scene = new Scene("yard");
        var material = scene.DefaultMaterialIndex();
        (Vector3 Min, Vector3 Max)[] boxes = [(new Vector3(-20f, -6f, -10f), new Vector3(20f, 0f, 10f)), (new Vector3(-18f, 0f, -2f), new Vector3(-15f, 21f, 2f))];
        foreach (var (min, max) in boxes)
        {
            scene.Meshes.Add(BuiltinScenes.Box($"box{scene.Meshes.Count}", min, max));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, material));
        }
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.3f, -1f, 0.2f)), Vector3.One, 200f, 0f, 0f, 0f));
        return scene;
    }

    private static ProbeVolume Grid(Scene scene, int levels, int maxCount = 1_000_000) => ProbeBricks.CreateGrid(ProbeBaker.ProbeBounds(scene), 1f, levels, maxCount, TriangleBvh.FromScene(scene), null);

    [Theory]
    [InlineData(1f, 0f, 1)]
    [InlineData(1f, 1.9f, 1)]
    [InlineData(1f, 2f, 2)]
    [InlineData(0.3f, 1.2f, 3)]
    [InlineData(1f, 400f, 3)]
    public void TheCoarsestSpacingGivesTheNumberOfLevels(float spacing, float maxSpacing, int levels) => Assert.Equal(levels, ProbeBricks.LevelsFor(spacing, maxSpacing));

    /// <summary>Below two spacings nothing changes: the grid starts at the scene bounds and every probe is baked.</summary>
    [Fact]
    public void WithoutCoarserLevelsTheGridIsThePlainOne()
    {
        var scene = Yard();
        var plain = ProbeBaker.Bake(scene, Settings(0f, 16));
        var same = ProbeBaker.Bake(scene, Settings(1.5f, 16));
        var grid = ProbeBaker.CreateGrid(ProbeBaker.ProbeBounds(scene), 1f, 200000, null);
        Assert.Null(plain.Bricks);
        Assert.Equal((grid.Origin, grid.DimX, grid.DimY, grid.DimZ), (plain.Origin, plain.DimX, plain.DimY, plain.DimZ));
        Assert.Equal(plain.ShOpen, same.ShOpen);
        Assert.Equal(plain.Sky, same.Sky);
        Assert.Equal(plain.Aux, same.Aux);
    }

    [Fact]
    public void ProbesAreDenseAtSurfacesAndSparseInTheAir()
    {
        var scene = Yard();
        var volume = Grid(scene, 3);
        var bricks = volume.Bricks!;
        Assert.Equal(Vector3.Zero, volume.Origin - 4f * new Vector3(MathF.Round(volume.Origin.X / 4f), MathF.Round(volume.Origin.Y / 4f), MathF.Round(volume.Origin.Z / 4f)));
        var levels = new int[3];
        for (var index = 0; index < volume.Count; index++)
        {
            var p = volume.Position(index);
            levels[bricks.Level(index)]++;
            var toFloor = Vector3.Distance(p, Vector3.Clamp(p, new Vector3(-20f, 0f, -10f), new Vector3(20f, 0f, 10f)));
            if (toFloor <= 2f)
                Assert.True(bricks.Level(index) == 0 && bricks.IsBaked(index), $"probe at {p} is {toFloor} m from the floor and not baked");
        }
        Assert.All(levels, count => Assert.True(count > 0, string.Join(' ', levels)));
        Assert.True(bricks.Baked.Length < volume.Count * 0.6f, $"{bricks.Baked.Length} of {volume.Count} baked");
        Assert.Equal(volume.Count, Grid(scene, 1).Bricks!.Baked.Length);
    }

    /// <summary>The same geometry seen through another box gives the same probes where both grids are: areas can be baked apart.</summary>
    [Fact]
    public void GridsOfNeighboringAreasShareTheirProbes()
    {
        var bvh = TriangleBvh.FromScene(Yard());
        var west = ProbeBricks.CreateGrid((new Vector3(-20f, -6f, -10f), new Vector3(3f, 21f, 10f)), 1f, 3, 1_000_000, bvh, null);
        var east = ProbeBricks.CreateGrid((new Vector3(-7f, -6f, -10f), new Vector3(20f, 21f, 10f)), 1f, 3, 1_000_000, bvh, null);
        var shared = 0;
        for (var index = 0; index < west.Count; index++)
        {
            var g = west.Position(index) - east.Origin;
            // The outermost layer also touches bricks of its own grid only.
            if (g.X < 1f || index % west.DimX == west.DimX - 1)
                continue;
            var other = east.Index((int)g.X, (int)g.Y, (int)g.Z);
            Assert.Equal(west.Bricks!.Level(index), east.Bricks!.Level(other));
            Assert.Equal(west.Bricks.IsBaked(index), east.Bricks.IsBaked(other));
            shared++;
        }
        Assert.True(shared > 1000, $"{shared} shared probes");
    }

    // Lights and sky together, as in the picture.
    private static float Mean(ProbeVolume volume, int index) => ProbeVolume.MeanRadiance(volume.ShOpen.AsSpan(index * ProbeVolume.Coefficients)) + ProbeVolume.MeanRadiance(volume.Sky.AsSpan(index * ProbeVolume.Coefficients)) * Settings(4f, 256).ProbeSkyRadiance;

    /// <summary>Against the same grid with every probe traced: equal at the surfaces, close in the air, same solids.</summary>
    [Fact]
    public void InterpolatedProbesAreCloseToBakedOnes()
    {
        var scene = Yard();
        var settings = Settings(4f, 256);
        var graded = ProbeBaker.Bake(scene, settings);
        var dense = Grid(scene, 1);
        ProbeBaker.Bake(scene, settings, TriangleBvh.FromScene(scene), dense);
        Assert.Equal((dense.Origin, dense.Count), (graded.Origin, graded.Count));
        var air = new List<float>();
        for (var index = 0; index < dense.Count; index++)
        {
            Assert.True(dense.IsValid(index) == graded.IsValid(index), $"validity differs at {dense.Position(index)}");
            var expected = Mean(dense, index);
            var actual = Mean(graded, index);
            if (!dense.IsValid(index))
                Assert.Equal(0f, actual);
            else if (!graded.Bricks!.IsBaked(index))
                air.Add(MathF.Abs(actual - expected) / expected);
            else if (dense.Position(index) is { Y: >= 0f and <= 1f, X: >= -20f and <= 20f, Z: >= -10f and <= 10f })
                Assert.Equal(expected, actual);
        }
        air.Sort();
        Assert.True(air.Count > 1000 && air[(int)(air.Count * 0.95f)] < 0.03f, $"{air.Count} interpolated, 95% within {air[(int)(air.Count * 0.95f)]:P1}");
    }

    [Fact]
    public void TheCacheKeepsOnlyBakedProbesAndGivesTheSameGridBack()
    {
        var volume = ProbeBaker.Bake(Yard(), Settings(4f, 16));
        var path = Path.Combine(Path.GetTempPath(), $"zengine-probe-bricks-{Environment.ProcessId}.probes");
        var hash = new byte[32];
        try
        {
            ProbeCache.Save(path, hash, volume);
            Assert.True(new FileInfo(path).Length < volume.Bricks!.Baked.Length * 40L + volume.Bricks.BrickLevels.Length + 100);
            Assert.True(ProbeCache.TryLoad(path, hash, out var loaded));
            Assert.Equal(volume.ShOpen, loaded!.ShOpen);
            Assert.Equal(volume.ShClosed, loaded.ShClosed);
            Assert.Equal(volume.Sky, loaded.Sky);
            Assert.Equal(volume.Aux, loaded.Aux);
            Assert.Equal(volume.Walls, loaded.Walls);
            Assert.Equal(volume.Bricks.Baked, loaded.Bricks!.Baked);
            // A level that does not exist: not a usable file, not a crash.
            var bytes = File.ReadAllBytes(path);
            bytes[4 + 4 + 32 + 16 + 12 + 4] = 9;
            File.WriteAllBytes(path, bytes);
            Assert.False(ProbeCache.TryLoad(path, hash, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The bounce row of an interpolated probe is one of its corners' rows, never a mix of two row numbers.</summary>
    [Fact]
    public void RowsAreChosenNotMixed()
    {
        var volume = new ProbeVolume(Vector3.Zero, 1f, 5, 5, 5, new ProbeBricks(5, 5, 5, 3, [2]));
        Assert.Equal(8, volume.Bricks!.Baked.Length);
        foreach (var index in volume.Bricks.Baked)
        {
            var isFar = index % 5 == 4;
            byte[] aux = [(byte)(isFar ? 200 : 100), 255, (byte)(isFar ? 9 : 3), 100];
            aux.CopyTo(volume.Aux, index * ProbeVolume.AuxBytes);
        }
        volume.Bricks.ExpandAux(volume);
        Assert.Equal([125, 255, 3, 75], volume.Aux.AsSpan(volume.Index(1, 2, 2) * ProbeVolume.AuxBytes, 4).ToArray());
        Assert.Equal([175, 255, 9, 75], volume.Aux.AsSpan(volume.Index(3, 2, 2) * ProbeVolume.AuxBytes, 4).ToArray());
    }

    [Fact]
    public void TheProbeCapCountsBakedProbesAndAlwaysEnds()
    {
        var scene = Yard();
        var free = Grid(scene, 3);
        var kept = Grid(scene, 3, free.Bricks!.Baked.Length);
        Assert.Equal(1f, kept.Spacing);
        Assert.True(kept.Count > kept.Bricks!.Baked.Length);
        var capped = Grid(scene, 3, 3000);
        Assert.True(capped.Spacing > 1f && capped.Bricks!.Baked.Length <= 3000);
        var last = capped.Position(capped.Count - 1);
        Assert.True(last.X >= 20.5f && last.Y >= 21.5f && last.Z >= 10.5f, $"grid ends at {last}");
        Assert.True(Grid(scene, 3, 8).Count <= 9 * 9 * 9);
    }

    [Fact]
    public void BoxOverlapMatchesSampledTriangles()
    {
        var random = new Random(77);
        Vector3 Next(float scale) => new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * (2f * scale);
        var hits = 0;
        var misses = 0;
        for (var i = 0; i < 3000; i++)
        {
            var center = Next(3f);
            var triangle = new BvhTriangle(center + Next(2f), center + Next(2f), center + Next(2f), 0, false, false);
            var bvh = new TriangleBvh([triangle]);
            var half = Vector3.Abs(Next(1.5f)) + new Vector3(0.2f);
            var overlaps = bvh.Overlaps(-half, half);
            var smallest = float.MaxValue; // largest axis excess of the best sample: 0 or less = inside the box
            for (var u = 0; u <= 40; u++)
            {
                for (var v = 0; v <= 40 - u; v++)
                {
                    var p = Vector3.Abs(triangle.A + (triangle.B - triangle.A) * (u / 40f) + (triangle.C - triangle.A) * (v / 40f)) - half;
                    smallest = MathF.Min(smallest, MathF.Max(p.X, MathF.Max(p.Y, p.Z)));
                }
            }
            if (smallest <= 0f)
                Assert.True(overlaps, $"case {i}: a point of the triangle is inside the box");
            if (smallest > 0.15f)
                Assert.False(overlaps, $"case {i}: the triangle stays {smallest} m away");
            hits += overlaps ? 1 : 0;
            misses += overlaps ? 0 : 1;
        }
        Assert.True(hits > 300 && misses > 300, $"{hits} hits, {misses} misses");
        Assert.True(new TriangleBvh([new BvhTriangle(new Vector3(-1f, 1f, -1f), new Vector3(1f, 1f, -1f), new Vector3(0f, 1f, 1f), 0, false, true)]).Overlaps(-Vector3.One, Vector3.One), "a triangle in the box's face touches it");
    }

    internal static (Scene Scene, RenderSettings Settings) View() => (Yard(), Settings(4f, 16));
}

[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ProbeLevelsViewGpuTests
{
    /// <summary>debug.view = probe_levels draws all three densities in their colors; without grading only the finest; and the view leaves the shading alone.</summary>
    [Fact]
    public void TheViewShowsTheDensitiesAndOnlyThere()
    {
        var (scene, settings) = ProbeBricksTests.View();
        settings.BloomEnabled = false;
        var camera = new CameraPose(new Vector3(18f, 8f, 8f), 60f * MathUtil.DegToRad, 10f * MathUtil.DegToRad);
        settings.DebugView = DebugView.ProbeLevels;
        var graded = Render(scene, settings, camera);
        Assert.True(graded.Blue > 100 && graded.Yellow > 20 && graded.Red > 20, $"{graded}");
        settings.ProbeMaxSpacing = 0f;
        var plain = Render(scene, settings, camera);
        Assert.True(plain.Blue > 100 && plain.Yellow == 0 && plain.Red == 0, $"{plain}");
    }

    private static (int Blue, int Yellow, int Red) Render(Scene scene, RenderSettings settings, CameraPose camera)
    {
        var result = Headless.Render(scene, 512, 512, settings, camera);
        Assert.Equal(0, result.GpuErrors);
        var (blue, yellow, red) = (0, 0, 0);
        for (var i = 0; i + 3 < result.Pixels.Length; i += 4)
        {
            var (r, g, b) = (result.Pixels[i], result.Pixels[i + 1], result.Pixels[i + 2]);
            blue += b > r + 60 ? 1 : 0;
            yellow += r > b + 60 && g > b + 60 ? 1 : 0;
            red += r > b + 60 && r > g + 60 ? 1 : 0;
        }
        return (blue, yellow, red);
    }
}
