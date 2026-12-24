using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Prefabs (docs/场景格式.md): nesting, overrides and the edit operations of <see cref="PrefabOperations"/>.</summary>
public sealed class PrefabTests
{
    private const string Bulb = "entity.bulb.transform.position = 0 0 0\nentity.bulb.light.intensity = 100\n";
    private const string Lamp = "entity.lamp.transform.position = 0 0 0\nentity.lamp.box.size = 1 1 1\nentity.glow.parent = entity.lamp\nentity.glow.prefab = prefab.bulb\nentity.glow.transform.position = 0 2 0\n";
    private const string Street = "entity.left.prefab = prefab.lamp\nentity.left.transform.position = -5 0 0\nentity.right.prefab = prefab.lamp\nentity.right.transform.position = 5 0 0\nentity.right.override.glow.light.intensity = 250\n";

    private readonly PrefabLibrary _prefabs = new(TestScenes.Registry);

    public PrefabTests()
    {
        _prefabs.Add(Parse(Bulb, "bulb.prefab"));
        _prefabs.Add(Parse(Lamp, "lamp.prefab"));
    }

    private static SceneFile Parse(string text, string path = "street.scene") => SceneFile.Parse(text, path, TestScenes.Registry);

    private static FieldPath Intensity(string child) => new(child, "light", "intensity");

    private float IntensityOf(SceneFile file, string entity) => ComposedScene.Compose([file], _prefabs).Find(entity)!.Get<LightComponent>().Intensity;

    [Fact]
    public void NestedPrefabsExpandBelowTheInstance()
    {
        var scene = ComposedScene.Compose([Parse(Street)], _prefabs);
        Assert.Equal(["entity.left", "entity.left.glow", "entity.right", "entity.right.glow"], scene.Entities.Select(entity => entity.Id));
        var glow = scene.Find("entity.right.glow")!;
        Assert.Equal("entity.right", glow.Parent!.Id);
        Assert.Equal(new Vector3(5f, 2f, 0f), glow.Position);
        Assert.Equal(250f, glow.Get<LightComponent>().Intensity);
        Assert.Equal(100f, scene.Find("entity.left.glow")!.Get<LightComponent>().Intensity);
        // What an editor needs to find the line to change.
        Assert.Equal(("entity.right", "glow"), (glow.Source.Source.Id, glow.Source.Child));
        Assert.Equal(["bulb.prefab", "lamp.prefab", "street.scene"], scene.SourcePaths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnInstanceWritesOnlyItsOverrides()
    {
        var file = Parse(Street);
        Assert.Empty(file.MissingFields);
        Assert.Equal("entity.left.prefab = prefab.lamp\nentity.left.transform.position = -5 0 0\n\nentity.right.prefab = prefab.lamp\nentity.right.transform.position = 5 0 0\nentity.right.override.glow.light.intensity = 250\n", file.ToText());
    }

    [Theory]
    [InlineData("entity.a.prefab = prefab.tree\n", "street.scene:1: prefab 'prefab.tree' does not exist")]
    [InlineData("entity.a.prefab = prefab.lamp\nentity.a.override.shade.box.size = 1 1 1\n", "street.scene:2: entity.a.override.shade.box.size: prefab.lamp has no entity 'shade' (it has glow)")]
    [InlineData("entity.a.prefab = prefab.lamp\nentity.b.parent = entity.a.shade\nentity.b.box.size = 1 1 1\n", "street.scene:2: parent 'entity.a.shade' does not exist")]
    public void BrokenUseOfAPrefabNamesTheLine(string text, string expected)
    {
        var error = Assert.Throws<SceneFormatException>(() => ComposedScene.Compose([Parse(text)], _prefabs));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void APrefabCannotContainItself()
    {
        _prefabs.Add(Parse("entity.a.transform.position = 0 0 0\nentity.b.parent = entity.a\nentity.b.prefab = prefab.two\n", "one.prefab"));
        _prefabs.Add(Parse("entity.a.prefab = prefab.one\n", "two.prefab"));
        var error = Assert.Throws<SceneFormatException>(() => _prefabs.Expand("prefab.one"));
        Assert.Contains("prefab.one -> prefab.two -> prefab.one", error.Message);
    }

    [Fact]
    public void APrefabHasOneRoot()
    {
        var error = Assert.Throws<SceneFormatException>(() => Parse("entity.a.box.size = 1 1 1\nentity.b.box.size = 1 1 1\n", "two.prefab"));
        Assert.Contains("exactly one entity without a parent, found 2: entity.a, entity.b", error.Message);
    }

    [Fact]
    public void AChildOfTheSceneCanHangOnAPartOfAPrefab()
    {
        var scene = ComposedScene.Compose([Parse(Street + "entity.moth.parent = entity.left.glow\nentity.moth.transform.position = 1 0 0\n")], _prefabs);
        Assert.Equal(new Vector3(-4f, 2f, 0f), scene.Find("entity.moth")!.Position);
    }

    [Fact]
    public void OverridesAreListedAndQueried()
    {
        var file = Parse(Street + "entity.right.puddle_mask.radius = 3\n");
        Assert.Equal(["transform.position", "puddle_mask.radius", "override.glow.light.intensity"], PrefabOperations.Overrides(file, "entity.right", _prefabs).Select(o => o.Path.Key));
        Assert.True(PrefabOperations.IsOverridden(file, "entity.right", Intensity("glow"), _prefabs));
        Assert.False(PrefabOperations.IsOverridden(file, "entity.left", Intensity("glow"), _prefabs));
        Assert.Equal("100", PrefabOperations.PrefabValue(file, "entity.right", Intensity("glow"), _prefabs));
        // An added component is not an override of a prefab value.
        var mask = new FieldPath("", "puddle_mask", "radius");
        Assert.False(PrefabOperations.IsOverridden(file, "entity.right", mask, _prefabs));
        Assert.Null(PrefabOperations.PrefabValue(file, "entity.right", mask, _prefabs));
    }

    [Fact]
    public void RevertGoesBackToThePrefabValue()
    {
        var file = Parse(Street + "entity.right.box.size = 2 2 2\n");
        Assert.Equal(250f, IntensityOf(file, "entity.right.glow"));
        Assert.True(PrefabOperations.Revert(file, "entity.right", Intensity("glow"), _prefabs));
        Assert.False(PrefabOperations.Revert(file, "entity.right", Intensity("glow"), _prefabs));
        Assert.Equal(100f, IntensityOf(file, "entity.right.glow"));
        PrefabOperations.RevertAll(file, "entity.right", _prefabs);
        Assert.Equal(["transform.position"], file.Get("entity.right").Values.Keys.Select(path => path.Key));
    }

    [Fact]
    public void ApplyMovesAnOverrideIntoThePrefabOneLevelAtATime()
    {
        var file = Parse(Street.Replace("= 250", "= 250 @tuned # seen at night"));
        // First into lamp.prefab, which holds the bulb as an instance: an override there.
        var location = PrefabOperations.Apply(file, "entity.right", Intensity("glow"), _prefabs);
        Assert.Equal(("lamp.prefab", "entity.glow", "light.intensity"), (location.File.Path, location.EntityId, location.Path.Key));
        Assert.Equal(["transform.position"], file.Get("entity.right").Values.Keys.Select(path => path.Key));
        Assert.Contains("entity.glow.light.intensity = 250 @tuned # seen at night\n", _prefabs.Get("prefab.lamp").ToText());
        Assert.Equal((250f, 250f), (IntensityOf(file, "entity.left.glow"), IntensityOf(file, "entity.right.glow")));
        Assert.Contains("entity.bulb.light.intensity = 100\n", _prefabs.Get("prefab.bulb").ToText());
        // Then into bulb.prefab itself.
        location = PrefabOperations.Apply(location.File, location.EntityId, location.Path, _prefabs);
        Assert.Equal(("bulb.prefab", "entity.bulb"), (location.File.Path, location.EntityId));
        Assert.Contains("entity.bulb.light.intensity = 250 @tuned # seen at night\n", _prefabs.Get("prefab.bulb").ToText());
        Assert.Equal(250f, IntensityOf(file, "entity.left.glow"));
    }

    [Fact]
    public void ApplyAllKeepsWhereTheInstanceStands()
    {
        var file = Parse(Street + "entity.right.transform.scale = 2 2 2\nentity.right.puddle_mask.radius = 3\n");
        PrefabOperations.ApplyAll(file, "entity.right", _prefabs);
        Assert.Equal(["transform.position"], file.Get("entity.right").Values.Keys.Select(path => path.Key));
        var left = ComposedScene.Compose([file], _prefabs).Find("entity.left")!;
        Assert.Equal(new Vector3(-5f, 0f, 0f), left.Position);
        Assert.Equal(new Vector3(2f), left.Transform.Scale);
        Assert.Equal(3f, left.Get<PuddleMaskComponent>().Radius);
        // The prefab entity is an ordinary one, so it lists the whole added component.
        Assert.Contains("entity.lamp.puddle_mask.delta = ", _prefabs.Get("prefab.lamp").ToText());
    }

    [Fact]
    public void CreatePrefabMovesASubtreeAndKeepsTheScene()
    {
        const string text = """
            # The well.
            entity.well.transform.position = 3 0 4
            entity.well.transform.rotation = 0 30 0
            entity.well.box.size = 2 1 2
            entity.well_light.parent = entity.well
            entity.well_light.prefab = prefab.bulb
            entity.well_light.transform.position = 0 1 0
            entity.bucket.parent = entity.well_light
            entity.bucket.transform.position = 0 0.5 0
            entity.bucket.box.size = 0.3 0.3 0.3
            entity.cat.parent = entity.bucket
            entity.cat.transform.position = 0 1 0

            """;
        var file = Parse(text);
        var before = ComposedScene.Compose([file], _prefabs);
        var created = PrefabOperations.CreatePrefab(file, "entity.well", "assets/stone_well.prefab", _prefabs);
        Assert.Equal("prefab.stone_well", created.Prefab.PrefabId);
        Assert.Equal("entity.well.cat", created.Renamed["entity.cat"]);
        Assert.Equal("# The well.\nentity.well.prefab = prefab.stone_well\nentity.well.transform.position = 3 0 4\nentity.well.transform.rotation = 0 30 0\n", file.ToText());
        Assert.Contains("entity.stone_well.transform.position = 0 0 0\n", created.Prefab.ToText());
        var after = ComposedScene.Compose([file], _prefabs);
        foreach (var entity in before.Entities)
        {
            var id = created.Renamed.GetValueOrDefault(entity.Id, entity.Id);
            Assert.Equal(entity.World, after.Find(id)!.World);
        }
        Assert.Equal(before.Entities.Count, after.Entities.Count);
        // The text of the new prefab stands on its own.
        Assert.Equal(created.Prefab.ToText(), Parse(created.Prefab.ToText(), "stone_well.prefab").ToText());
        var taken = Assert.Throws<ArgumentException>(() => PrefabOperations.CreatePrefab(file, "entity.well", "stone_well.prefab", _prefabs));
        Assert.Contains("already exists", taken.Message);
    }

    [Fact]
    public void EditsThatDoNotFitChangeNothing()
    {
        var file = Parse(Street);
        var text = file.ToText();
        Assert.Throws<ArgumentException>(() => file.Set("entity.right", Intensity("glow"), "-1"));
        Assert.Throws<ArgumentException>(() => file.Set("entity.right", Intensity("glow"), "bright"));
        Assert.Throws<ArgumentException>(() => file.AddEntity("entity.right"));
        Assert.Throws<ArgumentException>(() => file.AddEntity("entity.Right Lamp"));
        Assert.Throws<SceneFormatException>(() => file.SetParent("entity.right", "entity.nobody"));
        Assert.Throws<ArgumentException>(() => PrefabOperations.CreatePrefab(file, "entity.right", "Right Lamp.prefab", _prefabs));
        Assert.Equal(text, file.ToText());
        file.Set("entity.left", Intensity("glow"), "70", tuned: true);
        Assert.Contains("entity.left.override.glow.light.intensity = 70 @tuned\n", file.ToText());
    }

    private static SceneFile Parsed(SceneFile file) => Parse(file.ToText(), file.Path);

    [Fact]
    public void AnInstanceCanLoseAPart()
    {
        var file = Parse(Street + "entity.moth.light.intensity = 5\n");
        PrefabOperations.RemovePart(file, "entity.right", "glow", _prefabs);
        Assert.Contains("entity.right.prefab = prefab.lamp\nentity.right.removed.glow = 1\nentity.right.transform", file.ToText());
        Assert.DoesNotContain("override", file.ToText());
        Assert.Equal(file.ToText(), Parsed(file).ToText());
        var scene = ComposedScene.Compose([Parsed(file)], _prefabs);
        Assert.Null(scene.Find("entity.right.glow"));
        Assert.NotNull(scene.Find("entity.left.glow"));
        Assert.True(PrefabOperations.RestorePart(file, "entity.right", "glow", _prefabs));
        Assert.Equal(100f, IntensityOf(file, "entity.right.glow"));
    }

    [Fact]
    public void RemovingAPartOfTheWholePrefabCleansUpItsUsers()
    {
        var file = Parse(Street + "entity.moth.parent = entity.left.glow\nentity.moth.transform.position = 1 0 0\n");
        PrefabOperations.RemovePart(file, "entity.right", "glow", _prefabs);
        PrefabOperations.ApplyRemoval(file, "entity.right", "glow", _prefabs, [file, .. _prefabs.LoadedFiles]);
        Assert.Null(_prefabs.Get("prefab.lamp").Find("entity.glow"));
        Assert.Equal("entity.left", file.Get("entity.moth").Parent!.Text);
        Assert.DoesNotContain("removed", file.ToText());
        Assert.Null(ComposedScene.Compose([file], _prefabs).Find("entity.left.glow"));
    }

    [Theory]
    [InlineData("entity.a.prefab = prefab.lamp\nentity.a.removed.shade = 1\n", "street.scene:2: entity.a.removed.shade: prefab.lamp has no entity 'shade' (it has glow)")]
    [InlineData("entity.a.box.size = 1 1 1\nentity.a.removed.glow = 1\n", "only a prefab instance can have removed parts")]
    [InlineData("entity.a.prefab = prefab.lamp\nentity.a.removed.glow = 0\n", "expected 1")]
    public void AWrongRemovedLineIsReported(string text, string expected) => Assert.Contains(expected, Assert.Throws<SceneFormatException>(() => ComposedScene.Compose([Parse(text)], _prefabs)).Message);

    [Fact]
    public void RenamingAPrefabChangesEveryUse()
    {
        var file = Parse(Street);
        var world = ComposedScene.Compose([file], _prefabs).Find("entity.right.glow")!.World;
        var renamed = PrefabOperations.RenamePrefab("prefab.lamp", "prefab.street_lamp", _prefabs, [file, .. _prefabs.LoadedFiles]);
        Assert.Equal(("street_lamp.prefab", "entity.street_lamp"), (renamed.Path, renamed.PrefabRoot.Id));
        Assert.Equal(["prefab.bulb", "prefab.street_lamp"], _prefabs.Ids);
        Assert.DoesNotContain("prefab.lamp", file.ToText());
        Assert.Equal(world, ComposedScene.Compose([file], _prefabs).Find("entity.right.glow")!.World);
        PrefabOperations.RenamePrefab("prefab.bulb", "prefab.light_bulb", _prefabs, [file, .. _prefabs.LoadedFiles]);
        Assert.Equal(world, ComposedScene.Compose([file], _prefabs).Find("entity.right.glow")!.World);
        Assert.Throws<ArgumentException>(() => PrefabOperations.RenamePrefab("prefab.light_bulb", "prefab.street_lamp", _prefabs, [file]));
    }

    [Fact]
    public void RenamingAnEntityOfAPrefabReachesNestedOverrides()
    {
        _prefabs.Add(Parse("entity.pole.transform.position = 0 0 0\nentity.arm.parent = entity.pole\nentity.arm.prefab = prefab.lamp\n", "post.prefab"));
        var file = Parse("entity.p.prefab = prefab.post\nentity.p.override.arm.glow.light.intensity = 7\nentity.moth.parent = entity.p.arm.glow\nentity.moth.box.size = 1 1 1\n");
        _prefabs.Get("prefab.lamp").RenameEntity("entity.glow", "entity.shine");
        PrefabOperations.MapPart([file, .. _prefabs.LoadedFiles], "prefab.lamp", "glow", "shine");
        _prefabs.Invalidate();
        Assert.Equal(7f, IntensityOf(file, "entity.p.arm.shine"));
        Assert.Equal("entity.p.arm.shine", file.Get("entity.moth").Parent!.Text);
    }

    [Fact]
    public void AClosedLockRefusesEveryEdit()
    {
        var file = Parse(Street);
        var text = file.ToText();
        file.Lock = _prefabs.Lock = new SceneEditLock();
        Assert.Throws<InvalidOperationException>(() => file.Set("entity.left", Intensity("glow"), "70"));
        Assert.Throws<InvalidOperationException>(() => file.RemoveEntity("entity.left"));
        Assert.Throws<InvalidOperationException>(() => PrefabOperations.RevertAll(file, "entity.right", _prefabs));
        Assert.Throws<InvalidOperationException>(() => PrefabOperations.CreatePrefab(file, "entity.right", "x.prefab", _prefabs));
        Assert.Throws<InvalidOperationException>(() => _prefabs.Get("prefab.lamp").AddEntity("entity.x"));
        Assert.Equal(text, file.ToText());
        file.Lock.IsOpen = true;
        Assert.True(file.RemoveEntity("entity.left"));
    }
}
