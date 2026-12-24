using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Walls thinner than the probe spacing (docs/探针漏光方案.md): a closed room under a bright sky gets none of its light.</summary>
public sealed class ProbeWallTests
{
    /// <summary>Radiance of the sky, some thousand times that of the walls in the light of the lamp.</summary>
    internal const float Sky = 1000f;

    /// <summary>The room is 10 x 4 x 7 m; walls on the probes, between them, and beside them, down to 5 cm thick.</summary>
    public static TheoryData<float, float, float, float> Rooms => new()
    {
        { 0f, 0f, 0f, 0.3f },
        { 0.4f, 0.3f, 0.35f, 0.2f },
        { 0.05f, 0.95f, 0.85f, 0.2f },
        { 0.4f, 0.3f, 0.35f, 0.05f },
        { 0.7f, 0.7f, 0.7f, 0.3f }, // the partition and the outside of the walls in a plane of probes
    };

    /// <summary>With graded densities the probes stand on whole meters of the world.</summary>
    internal static RenderSettings Settings(float sky) => new() { ProbeEnabled = true, ProbeSpacing = 1f, ProbeMaxSpacing = 4f, ProbeRays = 128, ProbeBounces = 2, ProbeSkyRadiance = sky, ClearColor = Vector3.One, BloomEnabled = false, Exposure = 0.2f };

    /// <summary>A closed room with its inner corner at <paramref name="at"/>, turned by <paramref name="turn"/>, with a partition, a crate and a lamp on one side; <paramref name="more"/> boxes in it.</summary>
    internal static Scene Room(Vector3 at, float wall, Matrix4x4 turn, params (Vector3 Min, Vector3 Max)[] more)
    {
        var scene = new Scene("room");
        var material = scene.DefaultMaterialIndex();
        var end = at + new Vector3(10f, 4f, 7f);
        var (low, high) = (at - new Vector3(wall), end + new Vector3(wall));
        Add(low, high with { Y = at.Y });
        Add(low with { Y = end.Y }, high);
        Add(low, high with { X = at.X });
        Add(low with { X = end.X }, high);
        Add(low, high with { Z = at.Z });
        Add(low with { Z = end.Z }, high);
        Add(at + new Vector3(4.2f, -0.02f, -0.02f), at + new Vector3(4.3f, 4.02f, 4.5f));
        Add(at + new Vector3(1.8f, -0.02f, 2.4f), at + new Vector3(3f, 1.2f, 3.6f));
        foreach (var (min, max) in more)
            Add(at + min, at + max);
        scene.Lights.Add(new Light(LightType.Point, Vector3.Transform(at + new Vector3(6.5f, 3f, 3.5f), turn), -Vector3.UnitY, Vector3.One, 40f, 14f, 0f, 0.7f));
        return scene;

        void Add(Vector3 min, Vector3 max)
        {
            scene.Meshes.Add(BuiltinScenes.Box($"box{scene.Meshes.Count}", min, max));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, turn, Vector4.One, material));
        }
    }

    /// <summary>
    /// Neither the rays, the denoising nor the bounces bring sky into the probes of the room, also with a cupboard so close
    /// to a wall that no probe in the room sees some of the surfaces behind it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Rooms))]
    public void NoSkyGetsIntoTheProbesOfAClosedRoom(float x, float y, float z, float wall)
    {
        var at = new Vector3(x, y, z);
        var volume = ProbeBaker.Bake(Room(at, wall, Matrix4x4.Identity, (new(9.3f, 0f, 3f), new(9.85f, 3.8f, 5f))), Settings(Sky));
        var (inside, outside) = (0, 0);
        for (var index = 0; index < volume.Count; index++)
        {
            var p = volume.Position(index) - at;
            var sky = ProbeVolume.MeanRadiance(volume.Sky.AsSpan(index * ProbeVolume.Coefficients));
            if (p.X < -wall || p.Y < -wall || p.Z < -wall || p.X > 10f + wall || p.Y > 4f + wall || p.Z > 7f + wall)
            {
                outside += sky > 0.1f ? 1 : 0;
                continue;
            }
            if (!volume.IsValid(index))
                continue;
            inside++;
            Assert.True(sky < 1e-8f, $"probe at {p} in the room has sky radiance {sky}");
        }
        Assert.True(inside > 100 && outside > 100, $"{inside} inside, {outside} outside");
    }

    /// <summary>A sheet with two sides is a wall, but the probe behind it is not inside anything; behind one with a single side it is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATwoSidedSheetHasNoInside(bool isTwoSided)
    {
        var scene = new Scene("sheet");
        scene.Materials.Add(new Material("cloth", 0, 0f, Vector3.One, false) { DoubleSided = isTwoSided });
        scene.Meshes.Add(Mesh.Create("sheet", [new(0.4f, 0.4f, 0.71f), new(1.6f, 0.4f, 0.71f), new(1.6f, 1.6f, 0.71f), new(0.4f, 1.6f, 0.71f)], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], null, null, null, [0, 1, 2, 0, 2, 3]));
        scene.Meshes.Add(BuiltinScenes.Box("far", new Vector3(0f, 0f, -4f), new Vector3(0.1f, 0.1f, -3.9f)));
        for (var mesh = 0; mesh < 2; mesh++)
            scene.Instances.Add(new MeshInstance(mesh, Matrix4x4.Identity, Vector4.One, 0));
        var volume = ProbeBaker.Bake(scene, Settings(1f));
        var behind = volume.Index((int)(1f - volume.Origin.X), (int)(1f - volume.Origin.Y), (int)-volume.Origin.Z);
        Assert.Equal(new Vector3(1f, 1f, 0f), volume.Position(behind));
        Assert.Equal(isTwoSided, volume.IsValid(behind));
        Assert.Equal(isTwoSided ? 22 : 0, volume.Sight(behind, 2, 0));
        Assert.Equal(9, volume.Sight(behind + volume.DimX * volume.DimY, 2, 1));
    }

    /// <summary>A probe on a surface would see both of its sides, so it does not count; the next one sees the surface.</summary>
    [Fact]
    public void AProbeOnASheetIsInvalid()
    {
        var scene = new Scene("sheet");
        scene.Materials.Add(new Material("cloth", 0, 0f, Vector3.One, false) { DoubleSided = true });
        scene.Meshes.Add(Mesh.Create("sheet", [new(0.4f, 0.4f, 1f), new(1.7f, 0.4f, 1f), new(1.7f, 1.7f, 1f), new(0.4f, 1.7f, 1f)], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], null, null, null, [0, 1, 2, 0, 2, 3]));
        scene.Meshes.Add(BuiltinScenes.Box("far", new Vector3(0f, 0f, -4f), new Vector3(0.1f, 0.1f, -3.9f)));
        for (var mesh = 0; mesh < 2; mesh++)
            scene.Instances.Add(new MeshInstance(mesh, Matrix4x4.Identity, Vector4.One, 0));
        var volume = ProbeBaker.Bake(scene, Settings(1f));
        var on = volume.Index((int)(1f - volume.Origin.X), (int)(1f - volume.Origin.Y), (int)(1f - volume.Origin.Z));
        Assert.Equal(new Vector3(1f, 1f, 1f), volume.Position(on));
        Assert.False(volume.IsValid(on));
        Assert.True(volume.IsValid(on - volume.DimX * volume.DimY));
        Assert.Equal(ProbeVolume.SightSteps, volume.Sight(on - volume.DimX * volume.DimY, 2, 0));
    }

    /// <summary>Probes in the plane of a surface do not come and go with the rounding of its depth.</summary>
    [Fact]
    public void ProbesFadeInAboveThePlaneOfTheSurface()
    {
        Assert.Equal(ProbeVolume.Hidden, ProbeVolume.InFront(-0.5f));
        Assert.Equal(ProbeVolume.Hidden, ProbeVolume.InFront(0f));
        Assert.InRange(ProbeVolume.InFront(0.001f), 0f, 0.001f);
        Assert.Equal(0.5f, ProbeVolume.InFront(ProbeVolume.Front / 2f), 1e-4f);
        Assert.Equal(1f, ProbeVolume.InFront(ProbeVolume.Front));
    }

    /// <summary>
    /// Corners of a cell (bit = dx + 2 dy + 4 dz) that walls hide. In the last case three walls of a room meet, and the
    /// probes outside of their edges see along all axes: they follow from their neighbors.
    /// </summary>
    [Fact]
    public void WallsHideTheCornersBehindThem()
    {
        var volume = new ProbeVolume(Vector3.Zero, 1f, 2, 2, 2);
        var point = new Vector3(0.3f, 0.3f, 0.3f);
        Assert.Equal(0, volume.HiddenCorners(0, 0, 0, point));
        foreach (var index in (ReadOnlySpan<int>)[1, 3, 5, 7])
            Look(index, 0, 1, 12); // a wall at x = 0.6, seen from the higher side
        foreach (var index in (ReadOnlySpan<int>)[0, 2, 4, 6])
            Look(index, 0, 0, 19);
        Assert.Equal(0b10101010 | 0b10101010 << 8, volume.HiddenCorners(0, 0, 0, point));
        Assert.Equal(0b01010101 | 0b01010101 << 8, volume.HiddenCorners(0, 0, 0, point with { X = 0.7f }));
        Assert.False(volume.IsOpenBetween(0, 1, 0));
        Assert.True(volume.IsOpenBetween(0, 2, 1));

        volume = new ProbeVolume(Vector3.Zero, 1f, 2, 2, 2);
        foreach (var (index, axis) in (ReadOnlySpan<(int, int)>)[(1, 0), (2, 1), (4, 2)])
        {
            Look(index, axis, 1, 12);
            Look(0, axis, 0, 19);
        }
        Assert.Equal(0b11111110 | 0b00010110 << 8, volume.HiddenCorners(0, 0, 0, point));

        void Look(int index, int axis, int side, int sight)
        {
            var shift = 10 * axis + 5 * side;
            volume.Walls[index] = volume.Walls[index] & ~(31u << shift) | (uint)sight << shift;
        }
    }
}

/// <summary>The same in the picture: the lookup of scene_common.wgsl.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ProbeWallGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    private static readonly (Vector3 Position, float Yaw)[] _views = [(new(9f, 2f, 6.4f), 50f), (new(5f, 2.5f, 6f), -50f), (new(0.6f, 1.5f, 6.4f), -40f), (new(3.6f, 3f, 0.6f), 140f)];

    /// <summary>A closed room looks the same under a black sky and under a bright one.</summary>
    [Theory]
    [MemberData(nameof(ProbeWallTests.Rooms), MemberType = typeof(ProbeWallTests))]
    public void TheSkyDoesNotShowInAClosedRoom(float x, float y, float z, float wall)
    {
        var at = new Vector3(x, y, z);
        foreach (var view in _views)
        {
            var (leaked, dark) = Compare(at, wall, view);
            output.WriteLine($"{view}: {leaked} pixels leak, {dark} dark");
            Assert.True(leaked == 0, $"view {view}: the sky shows in {leaked} pixels");
            Assert.True(dark < Width * Height / 100, $"view {view}: {dark} pixels have no indirect light");
        }
    }

    /// <summary>
    /// Probes only see along the axes, so walls that stand oblique let some light through in their corners: under a sky a
    /// hundred times as bright as the room, few places get more from it than from the lamp.
    /// </summary>
    [Fact]
    public void ObliqueWallsLetLittleThrough()
    {
        var (leaked, dark) = (0, 0);
        foreach (var view in _views)
        {
            var (night, day) = Render(new Vector3(0.4f, 0.3f, 0.35f), 0.2f, 30f, view, 30f);
            for (var i = 0; i < night.Length; i += 4)
            {
                leaked += Light(day[i]) > 2f * Light(night[i]) ? 1 : 0;
                dark += day[i] < 4 ? 1 : 0;
            }
        }
        output.WriteLine($"{leaked} of {_views.Length * Width * Height} pixels, {dark} dark");
        Assert.True(leaked < _views.Length * Width * Height * 0.03f, $"{leaked} pixels");
        Assert.Equal(0, dark); // where walls hide every probe the least hidden ones count, on whichever side

        // The inverse of what debug.view = indirect draws.
        static float Light(byte value) => -MathF.Log(1f - MathF.Min(value, 254.5f) / 255f);
    }

    // Pixels whose indirect light the sky changes, and pixels without any.
    private static (int Leaked, int Dark) Compare(Vector3 at, float wall, (Vector3 Position, float Yaw) view)
    {
        var (night, day) = Render(at, wall, 0f, view, ProbeWallTests.Sky);
        var (leaked, dark) = (0, 0);
        for (var i = 0; i < night.Length; i += 4)
        {
            leaked += Math.Abs(night[i] - day[i]) > 2 ? 1 : 0;
            dark += night[i] < 4 ? 1 : 0;
        }
        return (leaked, dark);
    }

    /// <summary>The indirect light of the room under a black sky and under one of radiance <paramref name="sky"/>.</summary>
    private static (byte[] Night, byte[] Day) Render(Vector3 at, float wall, float degrees, (Vector3 Position, float Yaw) view, float sky)
    {
        var turn = Matrix4x4.CreateRotationY(degrees * MathUtil.DegToRad);
        var scene = ProbeWallTests.Room(at, wall, turn);
        var camera = new CameraPose(Vector3.Transform(at + view.Position, turn), (view.Yaw + degrees) * MathUtil.DegToRad, -0.1f);
        return (Under(0f), Under(sky));

        byte[] Under(float radiance)
        {
            var settings = ProbeWallTests.Settings(radiance);
            settings.DebugView = DebugView.Indirect;
            var result = Headless.Render(scene, Width, Height, settings, camera, log: TextWriter.Null);
            Assert.Equal(0, result.GpuErrors);
            return result.Pixels;
        }
    }
}
