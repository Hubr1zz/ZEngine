using System.Globalization;
using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Scene text (docs/场景格式.md): reading, writing, order, comments and the error messages.</summary>
public sealed class SceneTextTests
{
    // Canonical text with everything the format keeps: header, entity comments, value comments, tuned marks, footer.
    private static readonly string Canonical = """
        # A room.

        # The lamp by the door.
        entity.lamp.parent = entity.room # hangs on it
        entity.lamp.transform.position = 1 2.5 -3
        entity.lamp.transform.rotation = 0 90 0 @tuned
        entity.lamp.transform.scale = 1 1 1
        entity.lamp.light.bounce_row = none
        entity.lamp.light.changes = 0
        entity.lamp.light.color = 1 0.95 0.85
        entity.lamp.light.follow_sky = 0
        entity.lamp.light.inner_cone = 0
        # brighter than it looks
        entity.lamp.light.intensity = 1200.5 @tuned # by ear
        entity.lamp.light.outer_cone = 45
        entity.lamp.light.range = 0
        entity.lamp.light.scatter_distance = 0
        entity.lamp.light.scatter_intensity = 0
        entity.lamp.light.scatter_radius = 8
        entity.lamp.light.tint = 0
        entity.lamp.light.type = point
        entity.lamp.light.vol_intensity = 1
        entity.lamp.light.vol_range = 0

        entity.room.transform.position = 0 0 0
        entity.room.transform.rotation = 0 0 0
        entity.room.transform.scale = 1 1 1

        # the end

        """.ReplaceLineEndings("\n");

    private static SceneFile Parse(string text, string path = "a.scene") => SceneFile.Parse(text, path, TestScenes.Registry);

    private static string[] ErrorsOf(string text, string path = "a.scene") => [.. Assert.Throws<SceneFormatException>(() => Parse(text, path)).Errors.Select(error => error.ToString())];

    [Fact]
    public void CanonicalTextRoundTripsToTheByte()
    {
        var file = Parse(Canonical);
        Assert.Empty(file.MissingFields);
        Assert.Equal(Canonical, file.ToText());
        Assert.Equal(Canonical, Parse(file.ToText()).ToText());
        Assert.Equal(Canonical, Parse(Canonical.Replace("\n", "\r\n")).ToText());
        var intensity = file.Get("entity.lamp").Values[new FieldPath("", "light", "intensity")];
        Assert.Equal(("1200.5", true, "# by ear", "# brighter than it looks", 14), (intensity.Text, intensity.Tuned, intensity.Comment, intensity.Lead, intensity.Line));
    }

    [Fact]
    public void AnyOrderIsWrittenInTheSameOrder()
    {
        var lines = Canonical.Split('\n').Where(line => line.StartsWith("entity", StringComparison.Ordinal)).ToArray();
        var sorted = Parse(string.Join("\n", lines)).ToText();
        Assert.Equal(sorted, Parse(string.Join("\n", lines.Reverse())).ToText());
    }

    /// <summary>Whatever order a person writes lines in, every value, mark and comment is still there after writing, and writing again changes nothing.</summary>
    [Fact]
    public void ShuffledTextLosesNothing()
    {
        var random = new Random(5);
        var lines = Canonical.Split('\n').Where(line => line.StartsWith("entity", StringComparison.Ordinal)).Select(line => line.Split(" #")[0]).ToArray();
        for (var round = 0; round < 200; round++)
        {
            random.Shuffle(lines);
            var text = string.Concat(lines.Select((line, i) => $"{(random.Next(3) == 0 ? $"# above {i}.\n" : "")}{line}{(random.Next(3) == 0 ? $" # beside {i}." : "")}\n{(random.Next(4) == 0 ? "\n" : "")}")) + "# last.\n";
            var written = Parse(text).ToText();
            Assert.Equal(written, Parse(written).ToText());
            Assert.Equal(Pieces(text), Pieces(written));
        }

        static string[] Pieces(string text) => [.. text.Split('\n').SelectMany(line => line.Split(" # ").Select((piece, i) => i == 0 ? piece : "# " + piece)).Where(piece => piece.Length > 0).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void FieldsTheTextLeavesOutAreReportedAndWritten()
    {
        var file = Parse("entity.a.box.size = 1 2 3\n");
        var missing = Assert.Single(file.MissingFields);
        Assert.Equal("a.scene:1: entity.a.box.material is not listed, using the default none", missing.ToString());
        Assert.Equal("entity.a.box.material = none\nentity.a.box.size = 1 2 3\n", file.ToText());
        Assert.Empty(Parse(file.ToText()).MissingFields);
    }

    [Fact]
    public void TextDoesNotDependOnTheCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(Canonical, Parse(Canonical).ToText());
            Assert.Equal(2.5f, TestScenes.Compose(Canonical).Find("entity.room")!.Children.Single().Position.Y);
            var file = SceneFile.Create("b.scene", TestScenes.Registry);
            file.AddEntity("entity.a");
            file.SetComponent("entity.a", new TransformComponent { Position = new Vector3(0.1f, -1.5f, 1e-7f) });
            Assert.Contains("position = 0.1 -1.5 1E-07\n", file.ToText());
            Assert.Equal(file.ToText(), Parse(file.ToText()).ToText());
            Assert.Contains("entity.a @ 1 0 0 0 0 1 0 0 0 0 1 0 0.1 -1.5 1E-07 1\n", ComposedScene.Compose([file], new PrefabLibrary(TestScenes.Registry)).ContentText("transform"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("entity.a.box.size 1 1 1", "a.scene:1: ")]
    [InlineData("light.sun.color = 1 1 1", "a.scene:1: 'light.sun.color': expected entity.")]
    [InlineData("entity.A.box.size = 1 1 1", "expected entity.")]
    [InlineData("entity.a.box = 1", "expected entity.<name>.<component>.<field>")]
    [InlineData("entity.a.lamp.size = 1", "a.scene:1: unknown component 'lamp'")]
    [InlineData("entity.a.box.colour = 1", "component 'box' has no field 'colour' (it has ")]
    [InlineData("entity.a.box.size = 1 1", "a.scene:1: box.size: ")]
    [InlineData("entity.a.box.size = 1 -1 1", "box.size: ")]
    [InlineData("entity.a.light.type = laser", "directional")]
    [InlineData("entity.a.light.intensity = NaN", "light.intensity: ")]
    [InlineData("entity.a.model.source = meadow.txt", "model.source: ")]
    [InlineData("# x\nentity.a.box.size = 1 1 1\nentity.a.box.size = 2 2 2", "a.scene:3: duplicate key 'entity.a.box.size'")]
    [InlineData("entity.a.prefab = lamp", "a.scene:1: 'lamp' is not a prefab id")]
    [InlineData("entity.a.parent = entity.b\nentity.a.box.size = 1 1 1", "a.scene:1: parent 'entity.b' is not in this file")]
    [InlineData("entity.a.parent = entity.b\nentity.b.parent = entity.a", "is its own ancestor")]
    [InlineData("entity.a.box.size = 1 1 1\nentity.a.override.bulb.box.size = 1 1 1", "a.scene:2: entity.a.override.bulb.box.size: only a prefab instance can have overrides")]
    public void ProblemsNameFileAndLine(string text, string expected) => Assert.Contains(ErrorsOf(text + "\n"), error => error.Contains(expected, StringComparison.Ordinal));

    [Fact]
    public void EveryProblemIsReportedAtOnce()
    {
        var errors = ErrorsOf("entity.a.lamp.size = 1\nentity.a.box.size = 1\nnonsense\n");
        Assert.Equal(["a.scene:1:", "a.scene:2:", "a.scene:3:"], errors.Select(error => error[..10]));
    }

    [Fact]
    public void ParentsMoveTheirChildren()
    {
        var scene = TestScenes.Compose("""
            entity.hook.parent = entity.arm
            entity.hook.transform.position = 0 -1 0
            entity.arm.parent = entity.post
            entity.arm.transform.position = 0 0 -2
            entity.post.transform.position = 10 3 0
            entity.post.transform.rotation = 0 90 0

            """);
        var hook = scene.Find("entity.hook")!;
        Assert.Equal("entity.arm", hook.Parent!.Id);
        // Yaw 90 turns -Z to -X.
        Assert.True(Vector3.Distance(new Vector3(8f, 2f, 0f), hook.Position) < 1e-5f, $"{hook.Position}");
        Assert.True(Vector3.Distance(-Vector3.UnitX, hook.Forward) < 1e-6f, $"{hook.Forward}");
        Assert.Equal(90f, hook.YawPitch.Yaw, 4);
        Assert.Equal(["entity.arm"], scene.Find("entity.post")!.Children.Select(child => child.Id));
    }

    [Fact]
    public void NamesAreUniqueAcrossRegionsAndReferencesMayCrossThem()
    {
        var prefabs = new PrefabLibrary(TestScenes.Registry);
        var one = Parse("entity.a.box.size = 1 1 1\n", "one.scene");
        var two = Parse("entity.b.box.size = 1 1 1\n", "two.scene");
        Assert.Equal(["entity.a", "entity.b"], ComposedScene.Compose([one, two], prefabs).Entities.Select(entity => entity.Id));
        var clash = Assert.Throws<SceneFormatException>(() => ComposedScene.Compose([one, Parse("\nentity.a.box.size = 1 1 1\n", "two.scene")], prefabs));
        Assert.Equal("two.scene:2: 'entity.a' also exists in one.scene; entity names are unique in the whole world", clash.Message);
    }

    /// <summary>Every scene and prefab file of the testbed is valid and written in the stable order (<c>ZTestbed scenes format</c>).</summary>
    [Fact]
    public void CommittedFilesAreCanonical()
    {
        var prefabs = TestScenes.Prefabs();
        var folder = Path.Combine(TestRepo.Root, "testbed", "assets");
        string[] files = [.. Directory.GetFiles(folder, "*.scene", SearchOption.AllDirectories), .. Directory.GetFiles(folder, "*.prefab", SearchOption.AllDirectories)];
        Assert.NotEmpty(files);
        foreach (var path in files)
        {
            var file = SceneFile.Load(path, TestScenes.Registry);
            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), file.ToText());
            if (!file.IsPrefab)
                Assert.NotEmpty(ComposedScene.Compose([file], prefabs).Entities);
        }
    }

    [Fact]
    public void SceneLoaderBuildsBoxesCamerasAndBakeHash()
    {
        const string text = "entity.a.transform.position = 1 2 3\nentity.a.box.size = 2 4 6\nentity.a.box.material = stone\nentity.b.box.size = 2 4 6\nentity.b.box.material = stone\nentity.view.transform.position = 0 1 5\nentity.view.camera.default = 1\n";
        static Scene Load(string text) => SceneLoader.Load(TestScenes.Compose(text), TestRepo.Root, TextWriter.Null);
        var scene = Load(text);
        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal(new Vector3(1f, 2f, 3f), mesh.BoundsMax);
        Assert.Equal("stone", Assert.Single(scene.Materials).Name);
        Assert.Equal([new Vector3(1f, 2f, 3f), Vector3.Zero], scene.Instances.Select(instance => instance.World.Translation));
        Assert.Equal(new Vector3(0f, 1f, 5f), scene.DefaultCamera().Position);
        Assert.Equal(scene.SourceHash, Load(text).SourceHash);
        Assert.NotEqual(scene.SourceHash, Load(text.Replace("position = 1 2 3", "position = 1 2 4")).SourceHash);
        var twice = Assert.Throws<FormatException>(() => Load(text + "entity.other.camera.default = 1\n"));
        Assert.Contains("entity.other", twice.Message);
    }

    [Fact]
    public void AnEditKeepsTheFieldButNotWhatTheHostAdded()
    {
        var scene = TestScenes.Load(GrassTests.Meadow);
        var sizes = (scene.Meshes.Count, scene.Materials.Count, scene.Instances.Count);
        for (var edit = 0; edit < 3; edit++)
        {
            // What a play session adds (a marker, creatures).
            scene.Meshes.Add(BuiltinScenes.Box("host", Vector3.Zero, Vector3.One));
            scene.Materials.Add(new Material("host", 0, 0f, Vector3.One, false));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, scene.Materials.Count - 1));
            scene = SceneLoader.Update(scene.Source!, scene, new SceneCache(), TextWriter.Null)!;
            Assert.Equal(sizes, (scene.Meshes.Count, scene.Materials.Count, scene.Instances.Count));
        }
    }

    [Fact]
    public void ABrokenModelIsLeftOutWhenTheCacheAllowsIt()
    {
        var source = TestScenes.Compose("entity.a.box.size = 1 1 1\nentity.b.model.source = gone/nowhere.glb\n");
        Assert.Throws<FileNotFoundException>(() => SceneLoader.Load(source, TestRepo.Root, TextWriter.Null));
        var cache = new SceneCache { Broken = [] };
        Assert.Equal("entity.a", Assert.Single(SceneLoader.Load(source, TestRepo.Root, TextWriter.Null, cache).InstanceOwners));
        Assert.Equal("gone/nowhere.glb", Assert.Single(cache.Broken).Key);
    }
}
