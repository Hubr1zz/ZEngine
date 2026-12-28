using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Streaming;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>A world written region by region in a folder of its own, for the rain map.</summary>
internal sealed class RainWorldFolder : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"rain-{Guid.NewGuid():N}");

    public RainWorldFolder() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, true);

    public string PathOf(string file) => Path.Combine(_folder, file);

    public static string Box(string name, Vector3 position, Vector3 size) => FormattableString.Invariant($"""
        entity.{name}.box.material = floor
        entity.{name}.box.size = {size.X} {size.Y} {size.Z}
        entity.{name}.transform.position = {position.X} {position.Y} {position.Z}
        entity.{name}.transform.rotation = 0 0 0
        entity.{name}.transform.scale = 1 1 1

        """);

    public static string Region(string name, Vector3 position, Vector3 size) => FormattableString.Invariant($"""
        entity.{name}.region.far_only = 0
        entity.{name}.region.size = {size.X} {size.Y} {size.Z}
        entity.{name}.region.view_distance = 200
        entity.{name}.transform.position = {position.X} {position.Y} {position.Z}
        entity.{name}.transform.rotation = 0 0 0
        entity.{name}.transform.scale = 1 1 1

        """);

    public WorldContent Open(RainSettings? rain, StringWriter log, params (string Name, string Text)[] regions) => Open(rain, log, null, "", regions);

    public WorldContent Open(RainSettings? rain, StringWriter log, MoistureSettings? moisture, params (string Name, string Text)[] regions) => Open(rain, log, moisture, "", regions);

    /// <param name="passages">Lines of the .world file.</param>
    public WorldContent Open(RainSettings? rain, StringWriter log, MoistureSettings? moisture, string passages, params (string Name, string Text)[] regions)
    {
        foreach (var (name, text) in regions)
            File.WriteAllText(Path.Combine(_folder, name + ".scene"), text);
        var path = Path.Combine(_folder, "test.world");
        File.WriteAllText(path, string.Concat(regions.Select(region => $"region.{region.Name}.file = {region.Name}.scene\n")) + passages + "stream.cell = 16\nstream.active_radius = 8\nstream.focus_speed = 10\nstream.keep_margin = 8\nstream.activation_ticks = 60\n");
        var file = WorldFile.Load(path);
        return WorldContent.Open(file, ComposedScene.Load(file, TestScenes.Prefabs()), TestRepo.Root, Path.Combine(_folder, "cache"), log, rain, moisture);
    }
}

/// <summary>The rain map of a streamed world (docs/雨淋潮湿.md 12.1) without a device: tiles per region, merging and the window.</summary>
public sealed class WorldRainTests : IDisposable
{
    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static (float Height, float Potential) At(WorldRain rain, int layer, Vector3 p)
    {
        var q = RainMap.Project(p, rain.Settings.Tilt) / RainWindow.CellOf(rain.Settings.Cell, layer);
        var (x, z) = ((int)MathF.Floor(q.X), (int)MathF.Floor(q.Y));
        var (tileX, tileZ) = ((int)MathF.Floor(q.X / RainWindow.TileCells), (int)MathF.Floor(q.Y / RainWindow.TileCells));
        var buffers = new WorldRain.Buffers(rain);
        rain.Fill(layer, tileX, tileZ, buffers);
        var (cellX, cellZ) = (x - tileX * RainWindow.TileCells, z - tileZ * RainWindow.TileCells);
        return (buffers.Height(cellX, cellZ), buffers.PotentialOf(cellX, cellZ));
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.4f, -0.3f)]
    public void TilesAgreeWithTheMapOfTheWholeScene(float tiltX, float tiltZ)
    {
        var text = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(60f, 20f, 60f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(50f, 0.2f, 50f)) + RainWorldFolder.Box("roof", new Vector3(1f, 3f, 2f), new Vector3(6f, 0.2f, 6f));
        var settings = new RainSettings { Enabled = true, Tilt = new Vector2(tiltX, tiltZ), PuddleMasks = [new Vector4(-15.5f, 5f, 2f, 0.5f)] };
        var rain = _folder.Open(settings, new StringWriter(), ("yard", text)).Rain!;
        var whole = RainMap.Build(SceneLoader.Load(TestScenes.Compose(text), TestRepo.Root, TextWriter.Null), settings);
        foreach (var x in (ReadOnlySpan<float>)[-22.5f, -15.5f, -8.5f, 0.45f, 8.5f, 16.5f])
        {
            foreach (var z in (ReadOnlySpan<float>)[-20.5f, -0.55f, 0.55f, 5f, 17.5f])
            {
                var p = new Vector3(x, 0f, z);
                var (height, potential) = At(rain, 0, p);
                Assert.True(MathF.Abs(whole.HeightAt(p) - height) < 0.001f, $"{p}: {height}, whole scene {whole.HeightAt(p)}");
                Assert.True(MathF.Abs(whole.PotentialAt(p) - potential) < 0.05f, $"{p}: potential {potential}, whole scene {whole.PotentialAt(p)}");
                Assert.True(MathF.Abs(height - At(rain, RainWindow.FarLayer, p).Height) < 0.001f, $"{p}: the far layer differs");
            }
        }
    }

    /// <summary>The four edges of a roof drip onto the ground below, also where they cross from tile to tile and region to region.</summary>
    [Fact]
    public void TilesFindTheEavesOfARoof()
    {
        var yard = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(60f, 20f, 60f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(50f, 0.2f, 50f)) + RainWorldFolder.Box("roof", new Vector3(1f, 3f, 2f), new Vector3(6f, 0.2f, 8f));
        var rain = _folder.Open(new RainSettings { Enabled = true }, new StringWriter(), ("yard", yard)).Rain!;
        var eaves = new List<RainEave>();
        var buffers = new WorldRain.Buffers(rain);
        for (var i = 0; i < 4; i++)
        {
            rain.Fill(0, i % 2 - 1, i / 2 - 1, buffers);
            eaves.AddRange(buffers.Eaves);
        }
        Assert.Equal(28f, eaves.Sum(eave => eave.Length), 0.5f);
        Assert.All(eaves, eave => Assert.Equal(0f, eave.Floor, 3));
        Assert.All(eaves, eave => Assert.InRange(eave.A.Y, 3f, 3.1f));
        rain.Fill(RainWindow.FarLayer, 0, 0, buffers);
        Assert.Empty(buffers.Eaves);
    }

    /// <summary>The roof of the upper room keeps the rain off the room below through a hole; without it only the upper region is derived again.</summary>
    [Fact]
    public void ARegionSheltersTheOneBelowAndIsDerivedAlone()
    {
        var settings = new RainSettings { Enabled = true };
        var hole = new Vector3(3f, 0f, 0f);
        var lower = RainWorldFolder.Region("lower", new Vector3(0f, 1.5f, 0f), new Vector3(10f, 3f, 10f)) + RainWorldFolder.Box("floor", new Vector3(0f, -0.1f, 0f), new Vector3(10f, 0.2f, 10f));
        var room = RainWorldFolder.Region("upper", new Vector3(0f, 4.6f, 0f), new Vector3(10f, 3f, 10f)) + RainWorldFolder.Box("ceiling", new Vector3(-1.5f, 3.1f, 0f), new Vector3(7f, 0.2f, 10f));
        var roof = RainWorldFolder.Box("roof", new Vector3(0f, 6f, 0f), new Vector3(10f, 0.2f, 10f));
        var closed = _folder.Open(settings, new StringWriter(), ("lower", lower), ("upper", room + roof)).Rain!;
        Assert.Equal(6.1f, At(closed, 0, hole).Height, 3);
        Assert.Equal(6.1f, At(closed, RainWindow.FarLayer, hole).Height, 3);

        using var log = new StringWriter();
        var open = _folder.Open(settings, log, ("lower", lower), ("upper", room)).Rain!;
        Assert.Equal(0f, At(open, 0, hole).Height, 3);
        Assert.Equal(3.2f, At(open, 0, new Vector3(-3f, 0f, 0f)).Height, 3);
        Assert.Contains("1 region(s) derived", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutRainNothingIsDerivedForItAndAnotherTiltKeepsTheCells()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(10f)) + RainWorldFolder.Box("ground", Vector3.Zero, new Vector3(10f, 0.2f, 10f));
        Assert.Null(_folder.Open(null, new StringWriter(), ("yard", text)).Rain);
        Assert.Empty(Directory.EnumerateFiles(_folder.PathOf("cache"), "*.heights", SearchOption.AllDirectories));
        _folder.Open(new RainSettings { Enabled = true }, new StringWriter(), ("yard", text));
        _folder.Open(new RainSettings { Enabled = true, Tilt = new Vector2(0.2f, 0f) }, new StringWriter(), ("yard", text));
        Assert.Equal(2, Directory.EnumerateFiles(_folder.PathOf("cache"), "*.heights", SearchOption.AllDirectories).Count());
        Assert.Single(Directory.EnumerateFiles(_folder.PathOf("cache"), "*.region", SearchOption.AllDirectories));
    }

    /// <summary>A cut-off file of heights is derived again instead of failing or raining in.</summary>
    [Fact]
    public void ADamagedFileOfHeightsIsDerivedAgain()
    {
        var settings = new RainSettings { Enabled = true };
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(10f)) + RainWorldFolder.Box("ground", Vector3.Zero, new Vector3(10f, 0.2f, 10f));
        _folder.Open(settings, new StringWriter(), ("yard", text));
        var file = Directory.EnumerateFiles(_folder.PathOf("cache"), "*.heights", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(file, File.ReadAllBytes(file)[..^10]);
        Assert.Equal(0.1f, At(_folder.Open(settings, new StringWriter(), ("yard", text)).Rain!, 0, Vector3.Zero).Height, 3);
    }

    /// <summary>The second box of falling rain lies where the camera looks, along the ground whatever the pitch, and begins at the camera or behind it.</summary>
    [Fact]
    public void TheRainFallsAheadOfTheCamera()
    {
        var at = new Vector3(5f, 1f, -3f);
        foreach (var yaw in (ReadOnlySpan<float>)[0f, 0.8f, 2.5f, -2f])
        {
            foreach (var pitch in (ReadOnlySpan<float>)[-1.2f, 0f, 0.9f])
            {
                var middle = RainScene.WorldFallCenter(new CameraPose(at, yaw, pitch));
                Assert.Equal(at.Y + RainScene.WorldFallOffset.Y, middle.Y, 4);
                Assert.Equal(RainScene.WorldFallAhead, Vector3.Dot(middle - at, ZEngine.Core.MathUtil.ForwardFromYawPitch(yaw, 0f)), 4);
                Assert.Equal(RainScene.WorldFallAhead, Vector3.Distance(middle, at with { Y = middle.Y }), 4);
                Assert.True(MathF.Max(MathF.Abs(middle.X - at.X), MathF.Abs(middle.Z - at.Z)) <= RainScene.WorldFallExtent.X + 1e-3f);
            }
        }
    }

    [Fact]
    public void TheWindowKeepsItsTilesWhileItMovesAndDoesNotGoToAndFro()
    {
        var window = new RainWindow(0.1f, Vector2.Zero);
        Assert.True(window.Follow(new Vector3(1f, 0f, -1f)));
        Assert.Equal((-4, -4), window.First(0));
        for (var z = -4; z < 4; z++)
        {
            for (var x = -4; x < 4; x++)
                window.MarkLoaded(0, x, z);
        }
        Assert.Equal(ulong.MaxValue, window.Complete(0));
        Assert.False(window.Follow(new Vector3(11f, 0f, 0f)));
        Assert.True(window.Follow(new Vector3(13f, 0f, 0f)));
        Assert.False(window.Follow(new Vector3(7f, 0f, 0f)));
        Assert.Equal((-3, -4), window.First(0));
        Assert.True(window.IsLoaded(0, 3, 0));
        Assert.False(window.IsLoaded(0, 4, 0) || window.IsLoaded(0, -4, 0));
        // The column beside the missing one may not be read across its edge yet.
        Assert.Equal(0x3F3F3F3F3F3F3F3FUL, window.Complete(0));
        Assert.Equal((0, 1120, 1120, 160), (RainWindow.Texel(0), RainWindow.Texel(-1), RainWindow.Texel(7), RainWindow.Texel(9)));
    }
}

/// <summary>The rain map of a streamed world in the picture.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed unsafe class WorldRainGpuTests : IDisposable
{
    private const int Width = 320;
    private const int Height = 180;

    private readonly RainWorldFolder _folder = new();
    private readonly LoadQueue _queue = new();

    public void Dispose()
    {
        _queue.Dispose();
        _folder.Dispose();
    }

    private static RenderSettings Raining(DebugView view)
    {
        var settings = new RenderSettings { DebugView = view };
        settings.Rain.Enabled = true;
        settings.Rain.State = new RainState(1f, 1f, 0.8f, 0f);
        return settings;
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }

    private Scene Present(RainSettings rain, bool waitForAll, params (string Name, string Text)[] regions) => Present(rain, waitForAll, null, regions);

    private Scene Present(RainSettings rain, bool waitForAll, MoistureSettings? moisture, params (string Name, string Text)[] regions) => new WorldPresentation(_folder.Open(rain, new StringWriter(), moisture, regions), Palette.Default, _queue, waitForAll, TextWriter.Null, allowGaps: true).Scene;

    /// <summary>The yard as a scene of its own and as the only region of a world: the same wetness, puddles and drops (docs/雨淋潮湿.md 12.5).</summary>
    [Fact]
    public void AYardIsAsWetInAWorldAsAlone()
    {
        // Ground, a roof on two walls, a ramp and a puddle mask.
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(40f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(30f, 0.2f, 30f))
            + RainWorldFolder.Box("roof", new Vector3(-2f, 3f, 0f), new Vector3(7f, 0.2f, 6f)) + RainWorldFolder.Box("wall_left", new Vector3(-5f, 1.45f, 0f), new Vector3(0.3f, 2.9f, 5f))
            + RainWorldFolder.Box("wall_back", new Vector3(-2f, 1.45f, -2.6f), new Vector3(6f, 2.9f, 0.3f)) + RainWorldFolder.Box("ramp", new Vector3(5f, 0.3f, -2f), new Vector3(4f, 0.2f, 5f)).Replace("rotation = 0 0 0", "rotation = 25 0 0")
            + "entity.hollow.puddle_mask.delta = 0.4\nentity.hollow.puddle_mask.radius = 2.5\nentity.hollow.transform.position = 3 0 4\nentity.hollow.transform.rotation = 0 0 0\nentity.hollow.transform.scale = 1 1 1\n";
        var alone = SceneLoader.Load(TestScenes.Compose(text), TestRepo.Root, TextWriter.Null);
        var rain = RainScene.ReadSettings(Params("rain.enabled = 1\n"), alone.Source)!;
        alone.Rain = RainMap.Build(alone, rain);
        var camera = new CameraPose(new Vector3(1f, 5f, 12f), 0f, -0.35f);
        var expected = Headless.Render(alone, Width, Height, Raining(DebugView.Rain), camera, log: TextWriter.Null).Pixels;
        var actual = Headless.Render(Present(rain, true, ("yard", text)), Width, Height, Raining(DebugView.Rain), camera, log: TextWriter.Null).Pixels;
        // Red = rain wetness: open ground and the patch under the roof are both in the picture.
        var red = expected.Where((_, at) => at % 4 == 0).ToArray();
        Assert.True(red.Count(value => value > 180) > 1000 && red.Count(value => value < 40) > 1000, "the picture shows no wet or no dry ground");
        var different = 0;
        for (var i = 0; i < expected.Length; i += 4)
        {
            if (Math.Abs(expected[i] - actual[i]) > 8 || Math.Abs(expected[i + 1] - actual[i + 1]) > 8 || Math.Abs(expected[i + 2] - actual[i + 2]) > 8)
                different++;
        }
        Assert.True(different < Width * Height / 500, $"{different} pixels differ");
    }

    /// <summary>Open ground is equally wet on both sides of the near window's border, and walking far moves no dry tile into view.</summary>
    [Fact]
    public void OpenGroundHasNoBorderOfWetnessWhileTheCameraWalks()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(500f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(400f, 0.2f, 400f));
        var scene = Present(new RainSettings { Enabled = true }, true, ("yard", text));
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var readback = new Readback(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        // Only the wetness of the open ground; puddles and drops end near the camera on purpose.
        var settings = Raining(DebugView.Rain);
        settings.Rain.State = new RainState(1f, 1f, 0f, 0f);
        settings.Rain.DropDensity = 0f;
        for (var x = -100f; x <= 100f; x += 40f)
        {
            // Down onto 100 m of ground, so the border of the near window (64 m off) is in the picture.
            renderer.Render(target, new CameraPose(new Vector3(x, 80f, 0f), 0f, -1.5f), settings, readback);
            // Red = rain wetness; flat ground is 0.75 (225), give or take the depth error seen from this high.
            var red = readback.Pixels.Where((_, i) => i % 4 == 0).ToArray();
            Assert.True(red.Min() > 215 && red.Max() < 245, $"camera at {x}: wetness {red.Min()} to {red.Max()}");
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>
    /// Rain and drips fall in the yard, and none of them reaches the cellar below it, whose ceiling the camera there does not
    /// see from above; the drips move on to the next roof after the camera (docs/雨淋潮湿.md 12.2).
    /// </summary>
    [Fact]
    public void DropsFallInTheYardNotInTheCellarAndDripsFollowTheCamera()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(200f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(160f, 0.2f, 80f)) + RainWorldFolder.Box("cellar", new Vector3(0f, -5.1f, 0f), new Vector3(160f, 0.2f, 80f));
        foreach (var x in (ReadOnlySpan<float>)[-60f, 0f, 60f])
            text += RainWorldFolder.Box($"roof_{x + 60f:0}", new Vector3(x, 3f, 0f), new Vector3(4f, 0.2f, 4f));
        // The ground reaches further than the rain ahead of the cameras (32 m): past its edge the rain would fall by the cellar, in the open.
        var yard = new CameraPose(new Vector3(-60f, 1.7f, 8f), 0f, 0f);
        var cellar = yard with { Position = new Vector3(-60f, -2.5f, 8f) };
        var other = yard with { Position = new Vector3(60f, 1.7f, 8f) };
        var none = Draw("rain.drip_rate = 0\n");
        var falling = Draw("rain.drip_rate = 0\nrain.fall_type = rain\n");
        var dripping = Draw("rain.drip_type = drip\n");
        Assert.NotEqual(none[0], falling[0]);
        Assert.NotEqual(none[0], dripping[0]);
        Assert.Equal(none[1], falling[1]);
        Assert.Equal(none[1], dripping[1]);
        Assert.NotEqual(none[2], falling[2]);
        Assert.NotEqual(none[2], dripping[2]);

        byte[][] Draw(string types)
        {
            var file = Params("rain.enabled = 1\nparticle.enabled = 1\nparticle.types = particles\n" + types);
            var scene = Present(RainScene.ReadSettings(file, null)!, true, ("yard", text));
            ParticleScene.ApplyIfPresent(scene, file, 1, null, TextWriter.Null);
            RainScene.AddWorldEmitters(scene, file, Path.Combine(TestRepo.Root, "testbed/assets"), TextWriter.Null);
            using var gpu = GpuDevice.Create(null);
            using var target = new OffscreenTarget(gpu, Width, Height);
            using var readback = new Readback(gpu, Width, Height);
            using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
            var settings = Raining(DebugView.None);
            settings.TaaEnabled = false;
            var pictures = new byte[3][];
            foreach (var (i, camera, frames) in (ReadOnlySpan<(int, CameraPose, int)>)[(0, yard, 1), (1, cellar, 120), (2, other, 300)])
            {
                for (var k = 0; k < frames; k++)
                    renderer.Render(target, camera, settings, readback);
                pictures[i] = readback.Pixels.ToArray();
            }
            Assert.Equal(0, gpu.ErrorCount);
            return pictures;
        }
    }

    /// <summary>Rain over all the map is a thing of a scene loaded whole. A world that is told to rain so says that it cannot, and does not rain another way without a word.</summary>
    [Fact]
    public void AWorldRefusesRainOverTheWholeMap()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(10f)) + RainWorldFolder.Box("ground", Vector3.Zero, new Vector3(10f, 0.2f, 10f));
        Assert.Equal([RainScene.FallName, RainScene.FallAheadName], Falls(""));
        Assert.Equal([RainScene.FallName, RainScene.FallAheadName], Falls("rain.fall_follow = 1\n"));
        Assert.Contains("rain.fall_follow = 0", Assert.Throws<FormatException>(() => Add("rain.fall_follow = 0\n")).Message);

        string[] Falls(string line) => [.. Add(line).Select(emitter => emitter.Name).Where(name => !name.StartsWith(RainScene.DripPrefix, StringComparison.Ordinal))];

        IReadOnlyList<ParticleEmitter> Add(string line)
        {
            var file = Params("rain.enabled = 1\nrain.fall_type = rain\nparticle.enabled = 1\nparticle.types = particles\n" + line);
            var scene = Present(RainScene.ReadSettings(file, null)!, true, ("yard", text));
            ParticleScene.ApplyIfPresent(scene, file, 1, null, TextWriter.Null);
            RainScene.AddWorldEmitters(scene, file, Path.Combine(TestRepo.Root, "testbed/assets"), TextWriter.Null);
            return scene.Particles!.Emitters;
        }
    }

    /// <summary>In a window: frames that move the windows of the rain map and the moisture field and upload their tiles allocate nothing on the render thread.</summary>
    [Fact]
    public void MovingTheWindowAllocatesNoManagedMemory()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(500f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(10f, 0.2f, 10f)) + RainWorldFolder.Box("roof", new Vector3(0f, 3f, 0f), new Vector3(6f, 0.2f, 6f));
        var scene = Present(new RainSettings { Enabled = true }, false, new MoistureSettings(0.2f, new Vector4(0f, 10f, 1f, 1f), 0.5f), ("yard", text));
        var file = Params("rain.enabled = 1\nrain.fall_type = rain\nparticle.enabled = 1\nparticle.types = particles\n");
        ParticleScene.ApplyIfPresent(scene, file, 1, null, TextWriter.Null);
        RainScene.AddWorldEmitters(scene, file, Path.Combine(TestRepo.Root, "testbed/assets"), TextWriter.Null);
        var settings = Raining(DebugView.None);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var window = scene.RainWindow!;
        var damp = scene.MoistureWindow!;
        StreamedView.Unpin(scene);
        var frame = 0;
        var moves = 0;
        for (var i = 0; i < 120; i++)
            Step(0);
        moves = 0;
        var perFrame = ManagedAllocation.PerFrame(120, Step);
        Assert.Equal(0, gpu.ErrorCount);
        Assert.True(moves > 5, $"the window moved {moves} time(s)");
        Assert.Equal(0.0, perFrame);

        void Step(int _)
        {
            var before = (window.First(0), damp.First);
            // To and fro over 60 m, so that everything stays in view distance.
            var x = MathF.Abs(frame++ % 120 - 60f) - 30f;
            renderer.Render(target, new CameraPose(new Vector3(x, 2f, 0f), 0f, 0f), settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
            if (window.First(0) != before.Item1 && damp.First != before.First)
                moves++;
        }
    }
}
