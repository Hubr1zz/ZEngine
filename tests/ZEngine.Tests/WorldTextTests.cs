using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Tests;

/// <summary>World text, which region a point belongs to, and moving entities between region files.</summary>
public sealed class WorldTextTests
{
    private static readonly string World = Lf("""
        region.a.file = a.scene
        region.b.file = b.scene
        passage.door.from = entity.a
        passage.door.to = entity.b
        passage.door.position = 4 1 0
        passage.door.size = 0.2 2 1
        stream.cell = 16
        stream.active_radius = 8
        stream.focus_speed = 10
        stream.keep_margin = 8
        stream.activation_ticks = 60

        """);

    private static readonly string RoomA = Lf("""
        entity.a.transform.position = 0 2 0
        entity.a.region.size = 8 4 8

        # stays with the lamp
        entity.lamp.transform.position = 1 3 0
        entity.lamp.light.intensity = 5 @tuned

        entity.shade.parent = entity.lamp
        entity.shade.transform.position = 0 -0.5 0
        entity.shade.transform.rotation = 10 20 30
        entity.shade.box.material = floor

        """);

    private static readonly string RoomB = Lf("""
        entity.b.transform.position = 8 2 0
        entity.b.region.size = 8 4 8

        entity.table.transform.position = 8 0.5 0
        entity.table.box.material = floor

        """);

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static (ComposedScene Scene, SceneFile A, SceneFile B) Compose(string a, string b)
    {
        var first = SceneFile.Parse(a, "a.scene", TestScenes.Registry);
        var second = SceneFile.Parse(b, "b.scene", TestScenes.Registry);
        return (ComposedScene.Compose([first, second], new PrefabLibrary(TestScenes.Registry)), first, second);
    }

    private static string Change(string text, string line, string with)
    {
        Assert.Contains(line + "\n", text);
        return text.Replace(line + "\n", with + "\n", StringComparison.Ordinal);
    }

    [Fact]
    public void AWorldReadsItsRegionsPassagesAndNumbers()
    {
        var world = WorldFile.Parse(World, Path.Combine("folder", "x.world"));
        Assert.Equal([Path.Combine("folder", "a.scene"), Path.Combine("folder", "b.scene")], world.RegionFiles);
        Assert.Equal(new WorldPassage("door", "entity.a", "entity.b", new Vector3(4f, 1f, 0f), new Vector3(0.2f, 2f, 1f)), Assert.Single(world.Passages));
        Assert.Equal(WorldStreamSettings.Default, world.Stream);
        Assert.Equal(18f, world.Stream.RequestRadius(60));
        Assert.Equal(26f, world.Stream.KeepRadius(60));
    }

    [Theory]
    [InlineData("region.b.file = b.scene", "region.b.file = a.scene", "listed twice")]
    [InlineData("region.b.file = b.scene", "region.b.file = b.glb", "must be a .scene file")]
    [InlineData("stream.cell = 16", "", "stream.cell")]
    [InlineData("stream.cell = 16", "stream.cell = 1", "stream.cell must be")]
    [InlineData("passage.door.to = entity.b", "passage.door.to = entity.a", "two regions")]
    [InlineData("passage.door.size = 0.2 2 1", "passage.door.size = 2 1", "three numbers")]
    [InlineData("stream.cell = 16", "stream.cell = 16\nstream.speed = 1", "stream.speed")]
    public void MistakesInAWorldNameTheFileAndTheKey(string line, string with, string expected)
    {
        var message = Assert.Throws<FormatException>(() => WorldFile.Parse(Change(World, line, with), "x.world")).Message;
        Assert.Contains("x.world", message);
        Assert.Contains(expected, message);
    }

    [Fact]
    public void PassagesMustJoinRegionsTheyTouch()
    {
        var map = RegionMap.FromScene(Compose(RoomA, RoomB).Scene);
        Assert.Empty(map.CheckPassages(WorldFile.Parse(World, "x.world")));
        var problems = map.CheckPassages(WorldFile.Parse(Change(Change(World, "passage.door.position = 4 1 0", "passage.door.position = 40 1 0"), "passage.door.to = entity.b", "passage.door.to = entity.lamp"), "x.world"));
        Assert.Contains(problems, problem => problem.Contains("does not touch entity.a", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("'entity.lamp' is not a region", StringComparison.Ordinal));
    }

    [Fact]
    public void APointBelongsToTheSmallestRegionAroundItElseToTheNearest()
    {
        var closet = Change(Change(RoomB, "entity.b.region.size = 8 4 8", "entity.b.region.size = 2 2 2"), "entity.b.transform.position = 8 2 0", "entity.b.transform.position = 2 2 0");
        var map = RegionMap.FromScene(Compose(RoomA, closet).Scene);
        Assert.Equal("entity.b", map.RegionAt(new Vector3(2f, 2f, 0f))!.Id);
        Assert.Equal("entity.a", map.RegionAt(new Vector3(-2f, 2f, 0f))!.Id);
        Assert.Null(map.RegionAt(new Vector3(50f, 2f, 0f)));
        Assert.Equal("entity.a", map.OwnerOf(new Vector3(50f, 2f, 0f)).Id);
        // A shared face belongs to exactly one of two neighbours.
        Assert.Equal("entity.b", RegionMap.FromScene(Compose(RoomA, RoomB).Scene).RegionAt(new Vector3(4f, 1f, 0f))!.Id);
    }

    [Fact]
    public void AFileHoldsExactlyOneRegion()
    {
        var none = Compose(RoomA, "entity.c.transform.position = 0 0 0\n").Scene;
        Assert.Contains("no entity has a 'region'", Assert.Throws<SceneFormatException>(() => RegionMap.FromScene(none)).Message);
        var two = Compose(RoomA, RoomB + "\nentity.b2.transform.position = 0 0 0\nentity.b2.region.size = 1 1 1\n").Scene;
        Assert.Contains("a file holds one", Assert.Throws<SceneFormatException>(() => RegionMap.FromScene(two)).Message);
    }

    [Fact]
    public void MovingAnEntityTakesItsChildrenCommentsAndMarks()
    {
        var (scene, a, b) = Compose(Change(RoomA, "entity.lamp.transform.position = 1 3 0", "entity.lamp.transform.position = 6 3 0"), RoomB);
        var misplaced = Assert.Single(RegionMap.FromScene(scene).Misplaced(scene));
        Assert.Equal(("entity.lamp", "entity.b"), (misplaced.Entity.Id, misplaced.Owner.Id));
        var before = scene.Find("entity.shade")!.World;
        Assert.Equal(["entity.lamp", "entity.shade"], RegionMove.Move(scene, "entity.lamp", misplaced.Owner.File));
        Assert.DoesNotContain("lamp", a.ToText());
        Assert.Contains("# stays with the lamp\n", b.ToText());
        Assert.Contains("entity.lamp.light.intensity = 5 @tuned\n", b.ToText());
        var again = ComposedScene.Compose([a, b], new PrefabLibrary(TestScenes.Registry));
        Assert.Equal(before, again.Find("entity.shade")!.World);
        Assert.Empty(RegionMap.FromScene(again).Misplaced(again));
    }

    [Fact]
    public void AChildTakenOffItsParentKeepsItsPlace()
    {
        var (scene, a, b) = Compose(RoomA, RoomB);
        var before = scene.Find("entity.shade")!.World;
        RegionMove.Move(scene, "entity.shade", b);
        Assert.Null(b.Find("entity.shade")!.Parent);
        var after = ComposedScene.Compose([a, b], new PrefabLibrary(TestScenes.Registry)).Find("entity.shade")!.World;
        for (var i = 0; i < 16; i++)
            Assert.Equal(before[i / 4, i % 4], after[i / 4, i % 4], 1e-4f);
    }

    [Fact]
    public void ARegionAndAnEntityAlreadyThereStay()
    {
        var (scene, a, b) = Compose(RoomA, RoomB);
        var text = a.ToText() + b.ToText();
        Assert.Throws<ArgumentException>(() => RegionMove.Move(scene, "entity.a", b));
        Assert.Throws<ArgumentException>(() => RegionMove.Move(scene, "entity.lamp", a));
        Assert.Throws<KeyNotFoundException>(() => RegionMove.Move(scene, "entity.none", b));
        Assert.Equal(text, a.ToText() + b.ToText());
    }

    [Fact]
    public void CellsFloorTowardsNegativeAndRoundTripAsText()
    {
        Assert.Equal(new CellId(-1, 0, 1), CellId.Of(new Vector3(-0.1f, 0f, 16f), 16f));
        Assert.True(CellId.TryParse(new CellId(-1, 0, 12).ToString(), out var cell));
        Assert.Equal(new CellId(-1, 0, 12), cell);
        Assert.Equal(0f, cell.Distance(new Vector3(-1f, 1f, 193f), 16f));
        Assert.Equal(4f, cell.Distance(new Vector3(4f, 1f, 193f), 16f));
    }
}
