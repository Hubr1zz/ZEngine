using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The cluster grid lights and decals share (<see cref="ClusterGrid"/>): cell ranges, the table layout and the cluster.* keys.</summary>
public sealed class ClusterTests
{
    private const float Near = 0.1f;
    private const float Far = 100f;

    private static readonly Vector2 _viewport = new(1280f, 720f);
    private static readonly Matrix4x4 _view = FlyCamera.View(new CameraPose(new Vector3(1f, 2f, 3f), 0.4f, -0.2f));
    private static readonly Matrix4x4 _projection = Matrix4x4.CreatePerspectiveFieldOfView(1.1f, 16f / 9f, Renderer.NearPlane, 500f);

    /// <summary>The cell cluster.wgsl finds for a world point, or null when the point is not on screen.</summary>
    private static (int X, int Y, int Slice)? CellOf(Vector3 world)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), _view * _projection);
        if (clip.W <= Renderer.NearPlane)
            return null;
        var pixel = new Vector2((clip.X / clip.W * 0.5f + 0.5f) * _viewport.X, (0.5f - clip.Y / clip.W * 0.5f) * _viewport.Y);
        if (pixel.X < 0f || pixel.Y < 0f || pixel.X >= _viewport.X || pixel.Y >= _viewport.Y)
            return null;
        var depth = -Vector3.Transform(world, _view).Z;
        return ((int)(pixel.X / _viewport.X * ClusterGrid.SizeX), (int)(pixel.Y / _viewport.Y * ClusterGrid.SizeY), ClusterGrid.Slice(depth, Near, Far));
    }

    [Fact]
    public void SlicesAreExponentialAndClamp()
    {
        Assert.Equal(0, ClusterGrid.Slice(0.01f, Near, Far));
        Assert.Equal(0, ClusterGrid.Slice(Near, Near, Far));
        Assert.Equal(ClusterGrid.SizeZ - 1, ClusterGrid.Slice(Far, Near, Far));
        Assert.Equal(ClusterGrid.SizeZ - 1, ClusterGrid.Slice(5000f, Near, Far));
        // Each slice spans the same depth ratio: the middle slice starts at the geometric mean.
        Assert.Equal(ClusterGrid.SizeZ / 2, ClusterGrid.Slice(MathF.Sqrt(Near * Far) * 1.001f, Near, Far));
        var previous = 0;
        for (var depth = Near; depth < Far; depth *= 1.07f)
        {
            var slice = ClusterGrid.Slice(depth, Near, Far);
            Assert.InRange(slice, previous, previous + 1);
            previous = slice;
        }
    }

    /// <summary>Every on-screen point inside a sphere lies in a cell of the sphere's range, also one pixel off (TAA jitter).</summary>
    [Fact]
    public void RangeCoversEveryPointOfTheSphere()
    {
        var random = new Random(7);
        float Next(float low, float high) => low + (high - low) * random.NextSingle();
        Matrix4x4.Invert(_view, out var cameraWorld);
        var checkedPoints = 0;
        for (var i = 0; i < 400; i++)
        {
            // Spheres all around the camera, some containing it, some behind it.
            var center = Vector3.Transform(new Vector3(Next(-30f, 30f), Next(-15f, 15f), Next(-60f, 10f)), cameraWorld);
            var sphere = new ClusterSphere(center, Next(0.2f, 12f));
            var range = ClusterGrid.Range(sphere, _view, _projection, Near, Far, _viewport);
            for (var k = 0; k < 60; k++)
            {
                var direction = Vector3.Normalize(new Vector3(Next(-1f, 1f), Next(-1f, 1f), Next(-1f, 1f)) + new Vector3(1e-3f));
                var point = center + direction * (sphere.Radius * MathF.Cbrt(random.NextSingle()));
                if (CellOf(point) is not { } cell)
                    continue;
                checkedPoints++;
                Assert.True(range is { } r && cell.X >= r.X0 && cell.X <= r.X1 && cell.Y >= r.Y0 && cell.Y <= r.Y1 && cell.Slice >= r.Slice0 && cell.Slice <= r.Slice1, $"sphere {sphere} point {point} cell {cell} range {range}");
            }
        }
        Assert.True(checkedPoints > 2000, $"only {checkedPoints} points were on screen");
    }

    [Fact]
    public void SmallFarSphereTakesFewCellsAndOneBehindTheCameraNone()
    {
        Matrix4x4.Invert(_view, out var cameraWorld);
        var ahead = ClusterGrid.Range(new ClusterSphere(Vector3.Transform(new Vector3(0f, 0f, -40f), cameraWorld), 0.5f), _view, _projection, Near, Far, _viewport)!.Value;
        Assert.InRange((ahead.X1 - ahead.X0 + 1) * (ahead.Y1 - ahead.Y0 + 1) * (ahead.Slice1 - ahead.Slice0 + 1), 1, 8);
        Assert.Null(ClusterGrid.Range(new ClusterSphere(Vector3.Transform(new Vector3(0f, 0f, 20f), cameraWorld), 5f), _view, _projection, Near, Far, _viewport));
        Assert.Null(ClusterGrid.Range(new ClusterSphere(Vector3.Transform(new Vector3(200f, 0f, -20f), cameraWorld), 5f), _view, _projection, Near, Far, _viewport));
        // Radius 0: everywhere.
        Assert.Equal(new CellRange(0, ClusterGrid.SizeX - 1, 0, ClusterGrid.SizeY - 1, 0, ClusterGrid.SizeZ - 1), ClusterGrid.Range(new ClusterSphere(default, 0f), _view, _projection, Near, Far, _viewport));
    }

    [Fact]
    public void TableListsLightsThenDecalsInAscendingOrder()
    {
        Matrix4x4.Invert(_view, out var cameraWorld);
        var spot = Vector3.Transform(new Vector3(0f, 0f, -10f), cameraWorld);
        var elsewhere = Vector3.Transform(new Vector3(8f, 0f, -10f), cameraWorld);
        ClusterSphere[] lights = [new(default, 0f), new(elsewhere, 1f), new(spot, 2f), new(spot, 1f)];
        ClusterSphere[] decals = [new(spot, 0.5f), new(elsewhere, 0.5f), new(spot, 1.5f)];
        var grid = new ClusterGrid();
        grid.Build(_view, _projection, Near, Far, _viewport, lights, decals);
        Assert.Equal(0, grid.Dropped);
        var center = CellOf(spot)!.Value;
        var (cellLights, cellDecals) = grid.Cell(ClusterGrid.CellIndex(center.X, center.Y, center.Slice));
        Assert.Equal([0u, 2u, 3u], cellLights);
        Assert.Equal([0u, 2u], cellDecals);
        var side = CellOf(elsewhere)!.Value;
        var (sideLights, sideDecals) = grid.Cell(ClusterGrid.CellIndex(side.X, side.Y, side.Slice));
        Assert.Equal([0u, 1u], sideLights);
        Assert.Equal([1u], sideDecals);
        // A cell nothing reaches still has the directional light.
        var (emptyLights, emptyDecals) = grid.Cell(ClusterGrid.CellIndex(0, 0, 2));
        Assert.Equal([0u], emptyLights);
        Assert.Empty(emptyDecals);
        var total = 0;
        for (var cell = 0; cell < ClusterGrid.CellCount; cell++)
            total += grid.Cell(cell).Lights.Length + grid.Cell(cell).Decals.Length;
        Assert.Equal(grid.ItemCount, total);
        // The main light goes everywhere whatever its range.
        grid.Build(_view, _projection, Near, Far, _viewport, lights, decals, 1);
        Assert.Equal([0u, 1u], grid.Cell(ClusterGrid.CellIndex(0, 0, 2)).Lights);
        // Rebuilding with nothing empties the table.
        grid.Build(_view, _projection, Near, Far, _viewport, [], []);
        Assert.Equal(0, grid.ItemCount);
    }

    [Fact]
    public void SpheresOfLightsAndDecals()
    {
        Assert.Equal(0f, ClusterResources.LightSphere(new GpuLight { Kind = 0, Range = 5f }).Radius);
        Assert.Equal(0f, ClusterResources.LightSphere(new GpuLight { Kind = 1, Range = 0f }).Radius);
        Assert.Equal(new ClusterSphere(new Vector3(1f, 2f, 3f), 5f), ClusterResources.LightSphere(new GpuLight { Kind = 2, Range = 5f, Position = new Vector3(1f, 2f, 3f) }));
        // The fog walks the same grid and may reach further than the surfaces (light.vol_range).
        Assert.Equal(7f, ClusterResources.LightSphere(new GpuLight { Kind = 1, Range = 5f, VolRange = 7f }).Radius);
        Assert.Equal(5f, ClusterResources.LightSphere(new GpuLight { Kind = 1, Range = 5f, VolRange = 1.2f }).Radius);
        var decal = new Decal("d", Matrix4x4.CreateScale(2f, 4f, 4f) * Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(5f, 1f, -2f), Vector4.One, Vector4.One, Vector4.Zero);
        var sphere = ClusterResources.DecalSphere(decal);
        Assert.Equal(new Vector3(5f, 1f, -2f), sphere.Center);
        Assert.Equal(3f, sphere.Radius, 4);
    }

    [Fact]
    public void KeysParseClampAndNameTheDebugViews()
    {
        var settings = new RenderSettings();
        Assert.True(settings.ClusterEnabled);
        Assert.True(ParamFile.TryParse("cluster.enabled = 0\ncluster.near = 0.5\ncluster.far = 0.6\ndebug.view = cluster_decals\n", out var file, out var error), error);
        settings.Apply(file);
        Assert.False(settings.ClusterEnabled);
        Assert.Equal(0.5f, settings.ClusterNear);
        Assert.Equal(1f, settings.ClusterFar);
        Assert.Equal(DebugView.ClusterDecals, settings.DebugView);
        Assert.True(ParamFile.TryParse("debug.view = cluster_lights\n", out file, out error), error);
        settings.Apply(file);
        Assert.Equal(DebugView.ClusterLights, settings.DebugView);
    }

    /// <summary>The testbed params files write every cluster.* key (P1: all values written).</summary>
    [Theory]
    [InlineData("testbed/assets/testbed.params")]
    [InlineData("testbed/assets/a2_shaft.params")]
    [InlineData("testbed/assets/worlds/rain_house/rain_house.params")]
    [InlineData("testbed/assets/meadow/meadow.params")]
    [InlineData("testbed/assets/pond/pond.params")]
    [InlineData("testbed/assets/worlds/three_rooms/three_rooms.params")]
    public void ParamsFilesWriteEveryClusterKey(string relative)
    {
        var file = ParamFile.Load(Path.Combine(TestRepo.Root, relative));
        foreach (var key in new[] { "cluster.enabled", "cluster.near", "cluster.far" })
            Assert.True(file.TryGetString(key, out _), $"{relative} lacks {key}");
    }
}

/// <summary>Clustered lights and decals through the real passes (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ClusterGpuTests
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>A floor with a row of short-range lamps and a row of darkening decals between them, under a weak sun.</summary>
    private static Scene Yard()
    {
        var scene = new Scene("clusteryard");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-50f, -0.1f, -50f), new Vector3(50f, 0f, 50f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.3f, -1f, 0.2f)), Vector3.One, 1f, 0f, 0f, 0f));
        for (var i = 0; i < 12; i++)
            scene.Lights.Add(new Light(LightType.Point, new Vector3(-11f + i * 2f, 1f, -6f - i % 3 * 4f), -Vector3.UnitY, new Vector3(1f, 0.8f, 0.6f), 40f, 3f, 0f, 0f));
        var white = new byte[8 * 8 * 4];
        Array.Fill(white, (byte)255);
        scene.DecalAtlas = TextureImage.FromRgba("atlas", white, 8, 8, false);
        // Boxes lying on the floor: local +Z (projection axis) up.
        var flat = Matrix4x4.CreateRotationX(-MathF.PI / 2f);
        for (var i = 0; i < 20; i++)
            scene.Decals.Add(new Decal($"d{i}", Matrix4x4.CreateScale(1.2f, 1.2f, 0.6f) * flat * Matrix4x4.CreateTranslation(-9.5f + i, 0f, -4f - i % 4 * 3f), new Vector4(0f, 0f, 1f, 1f), new Vector4(0f, 0f, 0f, 1f), new Vector4(0f, 0f, 0f, 1f)));
        return scene;
    }

    private static CameraPose View => new(new Vector3(0f, 5f, 6f), 0f, -0.45f);

    private static RenderSettings Settings(Action<RenderSettings>? change = null)
    {
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false };
        change?.Invoke(settings);
        return settings;
    }

    [Fact]
    public void ClusteredPictureEqualsWalkingEverything()
    {
        var clustered = Headless.Render(Yard(), Width, Height, Settings(), View);
        var all = Headless.Render(Yard(), Width, Height, Settings(s => s.ClusterEnabled = false), View);
        Assert.Equal(0, clustered.GpuErrors + all.GpuErrors);
        Assert.Equal(all.Pixels, clustered.Pixels);
        Assert.True(clustered.ClusterItems > ClusterGrid.CellCount, "the sun alone is one entry per cell");
        // The lamps and the decals are in the picture: both change it.
        var bare = Yard();
        bare.Decals.Clear();
        var noDecals = Headless.Render(bare, Width, Height, Settings(), View);
        Assert.NotEqual(noDecals.Pixels, clustered.Pixels);
        var dark = Yard();
        dark.Lights.RemoveRange(1, dark.Lights.Count - 1);
        Assert.NotEqual(Headless.Render(dark, Width, Height, Settings(), View).Pixels, clustered.Pixels);
    }

    [Fact]
    public void ClusteredPictureHoldsUnderTaaJitterAndOtherCameras()
    {
        foreach (var pose in new[] { new CameraPose(new Vector3(-9f, 0.6f, -4f), 1.2f, -0.1f), new CameraPose(new Vector3(0f, 30f, -8f), 0f, -1.5f), new CameraPose(new Vector3(3f, 1.5f, -10f), 3.1f, 0.2f) })
        {
            var clustered = Headless.Render(Yard(), Width, Height, Settings(s => s.TaaEnabled = true), pose, frames: 3);
            var all = Headless.Render(Yard(), Width, Height, Settings(s => { s.TaaEnabled = true; s.ClusterEnabled = false; }), pose, frames: 3);
            Assert.Equal(0, clustered.GpuErrors + all.GpuErrors);
            Assert.Equal(all.Pixels, clustered.Pixels);
        }
    }

    /// <summary>The yard with lamps that light the fog; one reaches further in the fog than on the floor.</summary>
    private static Scene Haze(float lampFog = 1f)
    {
        var scene = Yard();
        for (var i = 1; i < scene.Lights.Count; i++)
            scene.Lights[i] = scene.Lights[i] with { VolIntensity = lampFog, VolRange = i == 3 ? 6f : 0f };
        return scene;
    }

    /// <summary>The fog walks the grid too (lights_near): same picture as walking every light, also from cameras that leave lamps outside the picture.</summary>
    [Fact]
    public void FogEqualsWalkingEverything()
    {
        RenderSettings Hazy(bool clustered) => new() { BloomEnabled = false, FogEnabled = true, FogDensity = 0.08f, ClusterEnabled = clustered };
        foreach (var pose in new[] { View, new CameraPose(new Vector3(-9f, 0.6f, -4f), 1.2f, -0.1f), new CameraPose(new Vector3(3f, 1.5f, -10f), 3.1f, 0.2f) })
        {
            var clustered = Headless.Render(Haze(), Width, Height, Hazy(true), pose, frames: 3);
            var all = Headless.Render(Haze(), Width, Height, Hazy(false), pose, frames: 3);
            Assert.Equal(0, clustered.GpuErrors + all.GpuErrors);
            Assert.Equal(all.Pixels, clustered.Pixels);
        }
        // The lamps' share of the fog is in the picture.
        Assert.NotEqual(Headless.Render(Haze(0f), Width, Height, Hazy(true), View, frames: 3).Pixels, Headless.Render(Haze(), Width, Height, Hazy(true), View, frames: 3).Pixels);
    }

    [Fact]
    public void DebugViewsShowTheCountsOfTheCell()
    {
        var lights = Headless.Render(Yard(), Width, Height, Settings(s => s.DebugView = DebugView.ClusterLights), View);
        var decals = Headless.Render(Yard(), Width, Height, Settings(s => s.DebugView = DebugView.ClusterDecals), View);
        Assert.Equal(0, lights.GpuErrors + decals.GpuErrors);
        // Red = count / 4: the sun alone is 64 everywhere on the floor, cells with lamps are brighter; no cell holds all 13.
        var lightReds = Reds(lights);
        Assert.True(lightReds.Min() >= 60, $"min {lightReds.Min()}");
        Assert.Contains(lightReds, red => red > 120);
        // Green = count / 16: 13 lights would be 207.
        Assert.True(Channel(lights, 1).Max() < 180, "some cell lists nearly every light");
        // Decals: none in many cells, some in others, never all 20 (green 255 from 16 up).
        var decalReds = Reds(decals);
        Assert.Contains(decalReds, red => red == 0);
        Assert.Contains(decalReds, red => red > 60);
        Assert.True(Channel(decals, 1).Max() < 250, "some cell lists nearly every decal");
    }

    private static byte[] Reds(HeadlessResult result) => Channel(result, 0);

    /// <summary>One channel of the lower half of the picture (the floor).</summary>
    private static byte[] Channel(HeadlessResult result, int channel)
    {
        var values = new List<byte>();
        for (var y = Height / 2; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
                values.Add(result.Pixels[(y * Width + x) * 4 + channel]);
        }
        return [.. values];
    }
}
