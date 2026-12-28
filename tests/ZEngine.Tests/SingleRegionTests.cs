using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>A scene file opened alone as a world of one region (docs/场景与世界合一.md 2.2).</summary>
public sealed class SingleRegionTests : IDisposable
{
    // 80 m of floor, so that it spans several cells, and a crate far from the origin. No region.
    private const string Yard = """
        entity.crate.transform.position = 30 0.5 30
        entity.crate.transform.rotation = 0 0 0
        entity.crate.transform.scale = 1 1 1
        entity.crate.box.material = root
        entity.crate.box.size = 1 1 1
        entity.crate.collider.shape = box
        entity.crate.collider.size = 1 1 1

        entity.floor.transform.position = 0 -0.15 0
        entity.floor.transform.rotation = 0 0 0
        entity.floor.transform.scale = 1 1 1
        entity.floor.box.material = floor
        entity.floor.box.size = 80 0.3 80
        entity.floor.collider.shape = box
        entity.floor.collider.size = 80 0.3 80

        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"single-{Guid.NewGuid():N}");

    public SingleRegionTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void ASceneWithoutARegionGetsOneAroundWhatItDrawsAndNothingIsWritten()
    {
        var path = Write("yard.scene", Yard);
        var log = new StringWriter();
        var (world, scene) = SingleRegion.Open(path, new PrefabLibrary(TestScenes.Registry), TestRepo.Root, log);
        Assert.Equal(Yard, File.ReadAllText(path));
        Assert.True(world.Stream.IsResident);
        Assert.Equal([path], world.RegionFiles);
        Assert.Empty(world.Passages);
        var region = Assert.Single(RegionMap.FromScene(scene).Regions);
        Assert.Equal("entity.yard", region.Id);
        // What is drawn, a metre more, out to whole metres.
        Assert.Equal((new Vector3(-41f, -2f, -41f), new Vector3(41f, 2f, 41f)), (region.Min, region.Max));
        Assert.Contains("not written to the file", log.ToString());
    }

    /// <summary>What cannot be in a world yet keeps its scene out of one: it is loaded whole, and the log says why.</summary>
    [Fact]
    public void ASceneWithGrassOrWaterIsNotOpenedAsAWorld()
    {
        foreach (var (file, component) in new[] { ("testbed/assets/meadow/meadow.scene", "heightfield"), ("testbed/assets/pond/pond.scene", "water") })
        {
            var log = new StringWriter();
            Assert.Null(SingleRegion.TryOpen(Path.Combine(TestRepo.Root, file), TestScenes.Prefabs(), TestRepo.Root, log));
            Assert.Contains("is loaded whole", log.ToString());
            Assert.Contains(component, log.ToString());
        }
        var quiet = new StringWriter();
        Assert.NotNull(SingleRegion.TryOpen(Write("yard.scene", Yard), new PrefabLibrary(TestScenes.Registry), TestRepo.Root, quiet));
        Assert.DoesNotContain("loaded whole", quiet.ToString());
    }

    /// <summary>The editor's scene is wrapped as a copy: the region is not in what is edited, and so never saved.</summary>
    [Fact]
    public void WrappingASceneInMemoryLeavesItAsItIs()
    {
        var prefabs = new PrefabLibrary(TestScenes.Registry);
        var edited = ComposedScene.Compose([SceneFile.Load(Write("yard.scene", Yard), TestScenes.Registry)], prefabs);
        var text = edited.Files[0].ToText();
        var (world, scene) = SingleRegion.TryWrap(edited, TestRepo.Root, TextWriter.Null)!.Value;
        Assert.True(world.IsRegionImplied);
        Assert.Equal("entity.yard", Assert.Single(RegionMap.FromScene(scene).Regions).Id);
        Assert.Equal(text, edited.Files[0].ToText());
        Assert.Empty(edited.Each<RegionComponent>());
    }

    [Fact]
    public void TheRegionOfASceneTakesAFreeName()
    {
        var path = Write("crate.scene", Yard);
        var (_, scene) = SingleRegion.Open(path, new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
        Assert.Equal("entity.crate_2", Assert.Single(RegionMap.FromScene(scene).Regions).Id);
    }

    [Fact]
    public void ASceneThatIsARegionAlreadyIsOpenedAsItIs()
    {
        var path = Path.Combine(TestRepo.Root, "testbed/assets/worlds/three_rooms/hall.scene");
        var log = new StringWriter();
        var (world, scene) = SingleRegion.Open(path, TestScenes.Prefabs(), TestRepo.Root, log);
        Assert.True(world.Stream.IsResident);
        Assert.Equal("entity.hall", Assert.Single(RegionMap.FromScene(scene).Regions).Id);
        Assert.Empty(log.ToString());
    }

    /// <summary>The box of a region somebody wrote is where its probes go, air above the roofs included; only a region put around a scene by itself is cut down to what takes light.</summary>
    [Fact]
    public void OnlyARegionNobodyWroteIsCutDownToWhatTakesLight()
    {
        const string Zone = """
            entity.zone.transform.position = 0 20 0
            entity.zone.transform.rotation = 0 0 0
            entity.zone.transform.scale = 1 1 1
            entity.zone.region.size = 100 50 100
            entity.zone.region.view_distance = 200
            entity.zone.region.far_only = 0

            """;
        var written = Open("zone.scene", Yard + Zone);
        Assert.False(written.File.IsRegionImplied);
        Assert.Equal((new Vector3(-50f, -5f, -50f), new Vector3(50f, 45f, 50f)), written.LitBox(0));
        var implied = Open("yard.scene", Yard);
        Assert.True(implied.File.IsRegionImplied);
        Assert.Equal(implied.Regions[0].Index.Lit, implied.LitBox(0));
        Assert.Equal(new Vector3(40f, 1f, 40f), implied.LitBox(0).Max);

        WorldContent Open(string name, string text)
        {
            var (file, scene) = SingleRegion.Open(Write(name, text), new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
            return WorldContent.Open(file, scene, TestRepo.Root, Path.Combine(_folder, "cache-" + name), TextWriter.Null);
        }
    }

    [Fact]
    public void AWorldWithoutAnyLightGetsTheDefaultOneOfAScene()
    {
        const string Lamp = """
            entity.lamp.transform.position = 0 2 0
            entity.lamp.transform.rotation = 0 0 0
            entity.lamp.transform.scale = 1 1 1
            entity.lamp.light.type = point
            entity.lamp.light.intensity = 5

            """;
        Assert.Equal([Scene.DefaultLight], Open("dark.scene", Yard).Suns());
        // A lamp is a light: no sun is added to it, in a scene neither.
        Assert.Empty(Open("lamp.scene", Yard + Lamp).Suns());

        WorldContent Open(string name, string text)
        {
            var (file, scene) = SingleRegion.Open(Write(name, text), new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
            return WorldContent.Open(file, scene, TestRepo.Root, Path.Combine(_folder, "cache-" + name), TextWriter.Null);
        }
    }

    [Fact]
    public void TheCamerasAndTheSunOfAModelComeWithItIntoTheWorld()
    {
        // The model of the louver shaft has three cameras and a sun of its own; the scene adds one of each.
        var path = Write("shaft.scene", """
            entity.shaft.transform.position = 2 0 -1
            entity.shaft.transform.rotation = 0 90 0
            entity.shaft.transform.scale = 1 1 1
            entity.shaft.model.cameras = 1
            entity.shaft.model.lights = 1
            entity.shaft.model.source = testbed/assets/a2_shaft.glb

            entity.moon.transform.position = 0 0 0
            entity.moon.transform.rotation = -60 10 0
            entity.moon.transform.scale = 1 1 1
            entity.moon.light.type = directional
            entity.moon.light.intensity = 2

            entity.view.transform.position = 1 2 3
            entity.view.transform.rotation = 0 0 0
            entity.view.transform.scale = 1 1 1
            entity.view.camera.default = 0

            """);
        var whole = SceneLoader.Load(ComposedScene.Load(path, new PrefabLibrary(TestScenes.Registry)), TestRepo.Root, TextWriter.Null);
        var suns = whole.Lights.Where(light => light.Type == LightType.Directional).ToArray();
        Assert.Equal(2, suns.Length);
        Assert.Equal(4, whole.Cameras.Count);
        var (file, scene) = SingleRegion.Open(path, new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
        // The second time from the cache.
        for (var i = 0; i < 2; i++)
        {
            var log = new StringWriter();
            var content = WorldContent.Open(file, scene, TestRepo.Root, Path.Combine(_folder, "cache"), log);
            Assert.Contains(i == 0 ? "1 region(s) derived" : "0 region(s) derived", log.ToString());
            Assert.Equal(suns, content.Suns());
            Assert.Equal(whole.Cameras.Take(3), Assert.Single(content.Regions).Index.ModelCameras);
            // The sky panels far around the shaft make the region some 300 m wide; what takes light is the shaft.
            var region = content.Regions[0].Region;
            var (min, max) = content.LitBox(0);
            Assert.Equal(ProbeBaker.ProbeBounds(whole), content.Regions[0].Index.Lit);
            Assert.True((region.Max - region.Min).Z > 300f && (max - min).Z < 60f, $"region {region.Min}..{region.Max}, lit {min}..{max}");
            Assert.Equal((min, max), content.LitBounds());
        }
    }

    [Fact]
    public void TheSolidsOfTheWholeSceneAreThereFromTheFirstTickHoweverFarTheFocusIs()
    {
        var path = Write("yard.scene", Yard);
        var (file, scene) = SingleRegion.Open(path, new PrefabLibrary(TestScenes.Registry), TestRepo.Root, TextWriter.Null);
        var content = WorldContent.Open(file, scene, TestRepo.Root, Path.Combine(_folder, "cache"), TextWriter.Null);
        using var queue = new LoadQueue();
        using var cells = new CellSource(content, queue, TextWriter.Null);
        using var world = WalkGame.Instance.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var stream = new WorldStream("yard.scene");
        world.AddModule(stream);
        stream.Bind(world, cells, WalkGame.Instance.Player);
        var all = cells.All.ToArray();
        Assert.True(all.Length > 4);
        Assert.Equal(all.Order(), stream.Cells.Keys);
        Assert.All(stream.Cells.Values, cell => Assert.Equal(new CellState(CellPhase.Active, 0), cell));
        // The crate is 42 m from the walker: a world that streams has not asked for its cell yet.
        var above = new Vector3(30f, 5f, 30f);
        Assert.True(stream.Raycast(above, new Vector3(0f, -10f, 0f), out var hit));
        Assert.Equal(0.4f, hit.Fraction, 3);
        world.Get<Walker>()!.Position = new Vector3(-39f, 1f, -39f);
        for (var i = 0; i < 120; i++)
            world.Step(WalkGame.Instance.Move(0));
        Assert.Equal(all.Length, stream.Cells.Count);
        Assert.True(stream.Raycast(above, new Vector3(0f, -10f, 0f), out _));
        Assert.Equal(0, cells.Waits);
    }
}
