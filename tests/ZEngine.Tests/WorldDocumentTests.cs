using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>The editor's document with a <c>.world</c> open: files follow the regions, undo gives back every byte, the world's text, outside changes, play mode.</summary>
public sealed class WorldDocumentTests : IDisposable
{
    private static readonly string World = Lf("""
        # Two rooms. This comment stays.
        region.a.file = a.scene
        region.b.file = b.scene

        # the door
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

    // Room a is x -4..4, room b x 4..12.
    private static readonly string RoomA = Lf("""
        entity.a.transform.position = 0 2 0
        entity.a.region.size = 8 4 8

        # stays with the lamp
        entity.lamp.transform.position = 1 3 0
        entity.lamp.light.intensity = 5 @tuned
        entity.shade.parent = entity.lamp
        entity.shade.transform.position = 0 -0.5 0
        entity.shade.box.size = 1 1 1
        entity.table.transform.position = -2 0.5 0
        entity.table.box.size = 1 1 1
        """);

    private static readonly string RoomB = Lf("""
        entity.b.transform.position = 8 2 0
        entity.b.region.size = 8 4 8
        entity.crate.transform.position = 8 0.5 0
        entity.crate.box.size = 1 1 1
        """);

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-world-").FullName;

    public WorldDocumentTests()
    {
        File.WriteAllText(PathOf("two.world"), World);
        File.WriteAllText(PathOf("a.scene"), SceneFile.Parse(RoomA, "a.scene", TestScenes.Registry).ToText());
        File.WriteAllText(PathOf("b.scene"), SceneFile.Parse(RoomB, "b.scene", TestScenes.Registry).ToText());
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    private string PathOf(string name) => Path.Combine(_folder, name);

    private SceneDocument Open() => SceneDocument.Load(PathOf("two.world"), TestScenes.Registry, _folder);

    private static string FileOf(SceneDocument document, string id) => Path.GetFileName(document.Composed.Find(id)!.Source.File.Path);

    private static string TakeMessage(SceneDocument document) => document.TryTakeMessage(out var message) ? message.Text : "";

    private static string[] Names(IEnumerable<string> paths) => [.. paths.Select(path => Path.GetFileName(path))];

    private Dictionary<string, string> OnDisk() => Directory.EnumerateFiles(_folder).ToDictionary(path => Path.GetFileName(path), File.ReadAllText);

    private static void Move(SceneEdit edit, string id, float x, float y, float z) => edit.SetWorld(id, Matrix4x4.CreateTranslation(x, y, z));

    [Fact]
    public void OpensAllRegionsTogether()
    {
        var document = Open();
        Assert.Equal(["a.scene", "b.scene"], Names(document.Regions.Select(region => region.Path)));
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
        Assert.Equal("b.scene", FileOf(document, "entity.crate"));
        Assert.Equal(PathOf("two.world"), document.Path);
        Assert.False(document.IsDirty);
        Assert.Empty(document.PollDisk());
    }

    [Fact]
    public void TheSolidOfABoxStaysAsLargeAsTheBoxUnlessItWasMadeDifferent()
    {
        var document = Open();
        Assert.True(document.Edit("固体", edit => edit.Set("entity.crate", "collider", "size", "1 1 1")));
        Assert.True(document.Edit("大小", edit => edit.Set("entity.crate", "box", "size", "2 1 1")));
        Assert.Equal(new Vector3(2f, 1f, 1f), document.Composed.Find("entity.crate")!.Get<ColliderComponent>().Size);
        Assert.True(document.Edit("固体", edit => edit.Set("entity.crate", "collider", "size", "3 3 3")));
        Assert.True(document.Edit("大小", edit => edit.Set("entity.crate", "box", "size", "1 1 1")));
        Assert.Equal(new Vector3(3f), document.Composed.Find("entity.crate")!.Get<ColliderComponent>().Size);
    }

    [Fact]
    public void WhatIsPlacedInAWorldIsSolid()
    {
        var extensions = new EditorExtensions();
        BuiltinItems.Register(extensions, new ZEngine.Render.RenderSettings());
        var document = Open();
        foreach (var item in extensions.Items.Where(item => item.Name is "box" or "ground" or "room"))
            Assert.True(document.Edit("放", edit => item.Place(edit, Matrix4x4.Identity)));
        var boxes = document.Composed.Each<ZEngine.Render.BoxComponent>().Where(box => box.Entity.Id.StartsWith("entity.box", StringComparison.Ordinal) || box.Entity.Id.StartsWith("entity.ground", StringComparison.Ordinal) || box.Entity.Parent?.Id == "entity.room").ToArray();
        Assert.Equal(9, boxes.Length);
        Assert.All(boxes, box => Assert.Equal(box.Component.Size, box.Entity.Get<ColliderComponent>().Size));
        Assert.Empty(document.Composed.Each<TerrainComponent>());
        Assert.True(document.Edit("模型", edit => new ModelImporter().Place(edit, new AssetFile("a/wall.glb", "a/wall.glb"), Matrix4x4.Identity)));
        Assert.Equal(ColliderShape.Model, document.Composed.Find("entity.wall")!.Get<ColliderComponent>().Shape);
    }

    [Fact]
    public void AnEntityMovedAcrossTheBorderChangesFilesAndUndoGivesBackEveryByte()
    {
        var before = OnDisk();
        var document = Open();
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        Assert.Equal("b.scene", FileOf(document, "entity.lamp"));
        // Children, comments and tuned marks come along.
        Assert.Equal("b.scene", FileOf(document, "entity.shade"));
        Assert.Equal(new Vector3(6f, 2.5f, 0f), document.Composed.Find("entity.shade")!.Position);
        Assert.Equal(["a.scene", "b.scene"], Names(document.DirtyFiles));
        document.Save();
        Assert.Contains("# stays with the lamp", File.ReadAllText(PathOf("b.scene")), StringComparison.Ordinal);
        Assert.Contains("entity.lamp.light.intensity = 5 @tuned", File.ReadAllText(PathOf("b.scene")), StringComparison.Ordinal);
        Assert.DoesNotContain("lamp", File.ReadAllText(PathOf("a.scene")), StringComparison.Ordinal);

        Assert.True(document.Undo());
        document.Save();
        Assert.Equal(before, OnDisk());
        Assert.True(document.Redo());
        Assert.Equal("b.scene", FileOf(document, "entity.lamp"));
    }

    [Fact]
    public void AWriteThatFailsLeavesEveryFileAsItWas()
    {
        var before = OnDisk();
        var document = Open();
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        // In the way of b.scene's new text. a.scene's is written first; the lamp must not be gone from a.scene alone.
        Directory.CreateDirectory(PathOf("b.scene.tmp"));
        Assert.Throws<UnauthorizedAccessException>(() => document.Save());
        Directory.Delete(PathOf("b.scene.tmp"));
        Assert.Equal(before, OnDisk());
        Assert.Equal(["a.scene", "b.scene"], Names(document.DirtyFiles));
        document.Save();
        Assert.DoesNotContain("lamp", File.ReadAllText(PathOf("a.scene")), StringComparison.Ordinal);
        Assert.Contains("entity.lamp.light.intensity = 5 @tuned", File.ReadAllText(PathOf("b.scene")), StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveThatStopsHalfwaySaysWhatIsOnDiskAndTheNextOneFinishes()
    {
        var document = Open();
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        PartialSaveException stopped;
        // Held open by somebody else: b.scene cannot be replaced, and a.scene already was.
        using (new FileStream(PathOf("b.scene"), FileMode.Open, FileAccess.Read, FileShare.Read))
            stopped = Assert.Throws<PartialSaveException>(() => document.Save());
        Assert.Equal(["a.scene"], Names(stopped.Written));
        Assert.Equal(["b.scene"], Names(document.DirtyFiles));
        Assert.DoesNotContain(OnDisk().Keys, name => name.EndsWith(".tmp", StringComparison.Ordinal));
        document.Save();
        Assert.False(document.IsDirty);
        Assert.Contains("entity.lamp.light.intensity = 5 @tuned", File.ReadAllText(PathOf("b.scene")), StringComparison.Ordinal);
    }

    [Fact]
    public void ADragTellsWhichFileTheEntityWillGoTo()
    {
        var document = Open();
        using (var drag = document.Begin("移动"))
        {
            Assert.True(drag.Apply(edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
            Assert.Equal([new RegionChange("entity.lamp", "a", "b")], document.Moves);
            Assert.True(drag.Apply(edit => Move(edit, "entity.lamp", 2f, 3f, 0f)));
            Assert.Empty(document.Moves);
            Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
            Assert.True(drag.Apply(edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        }
        Assert.False(document.IsDirty);
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
    }

    [Fact]
    public void NewThingsAreWrittenWhereTheyStand()
    {
        var document = Open();
        var created = new List<string>();
        Assert.True(document.Edit("新建", edit =>
        {
            created.Add(edit.Add("lamp", world: Matrix4x4.CreateTranslation(9f, 1f, 1f)));
            created.Add(edit.Add("knob", parent: "entity.crate"));
            created.AddRange(edit.Duplicate("entity.crate"));
        }));
        // The name is taken in the other region.
        Assert.Equal(["entity.lamp_2", "entity.knob", "entity.crate_2"], created);
        Assert.All(created, id => Assert.Equal("b.scene", FileOf(document, id)));
        Assert.Equal(["b.scene"], Names(document.DirtyFiles));
    }

    [Fact]
    public void HangingSomethingBelowAnEntityOfAnotherRegionMovesItThere()
    {
        var document = Open();
        Assert.True(document.Edit("换父物体", edit => edit.SetParent("entity.lamp", "entity.crate")));
        Assert.Equal("b.scene", FileOf(document, "entity.lamp"));
        Assert.Equal("b.scene", FileOf(document, "entity.shade"));
        Assert.Equal(1f, document.Composed.Find("entity.lamp")!.Position.X, 4);
        // On the top level again its place decides.
        Assert.True(document.Edit("换父物体", edit => edit.SetParent("entity.lamp", null)));
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
    }

    [Fact]
    public void ResizingARegionTakesWhatItCovers()
    {
        var document = Open();
        Assert.True(document.Edit("改边界", edit => edit.Set("entity.a", "region", "size", "2 4 8")));
        // The table is outside both now and nearest to a; nothing else changed sides.
        Assert.Equal("a.scene", FileOf(document, "entity.table"));
        Assert.True(document.Edit("改边界", edit =>
        {
            edit.Set("entity.b", "region", "size", "15 4 8");
            edit.Set("entity.b", "transform", "position", "4.5 2 0");
        }));
        Assert.Equal("b.scene", FileOf(document, "entity.table"));
        Assert.Equal("a.scene", FileOf(document, "entity.a"));
    }

    [Fact]
    public void WhatWasWrittenInTheWrongFileStaysUntilItIsTouched()
    {
        File.AppendAllText(PathOf("a.scene"), "\nentity.stray.transform.position = 9 1 0\nentity.stray.transform.rotation = 0 0 0\nentity.stray.transform.scale = 1 1 1\n");
        var document = Open();
        Assert.Equal("entity.stray", Assert.Single(document.Misplaced).Entity.Id);
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.crate", 7f, 0.5f, 0f)));
        Assert.Equal("a.scene", FileOf(document, "entity.stray"));
        Assert.True(document.Edit("整理归属", edit => edit.MoveHome()));
        Assert.Equal("b.scene", FileOf(document, "entity.stray"));
        Assert.Empty(document.Misplaced);
    }

    [Fact]
    public void RegionsAndPassagesAreAddedAndRemovedWithUndo()
    {
        var before = OnDisk();
        var document = Open();
        Assert.True(document.Edit("新建区域", edit => edit.AddRegion("c", new Vector3(16f, 2f, 0f), new Vector3(8f, 4f, 8f))));
        Assert.True(document.Edit("新建通路", edit => Assert.Equal("b_c", edit.AddPassage("entity.b", "entity.c"))));
        var passage = document.World!.Passages.Single(passage => passage.Name == "b_c");
        Assert.Equal(new Vector3(12f, 1.5f, 0f), passage.Position);
        Assert.Equal(new Vector3(0.6f, 3f, 3f), passage.Size);
        Assert.Empty(document.RegionMap!.CheckPassages(document.World));
        Assert.True(document.Edit("放东西", edit => edit.Add("bench", world: Matrix4x4.CreateTranslation(17f, 1f, 0f))));
        Assert.Equal("c.scene", FileOf(document, "entity.bench"));
        Assert.Equal(["c.scene", "two.world"], Names(document.DirtyFiles));
        document.Save();
        Assert.False(document.IsDirty);
        Assert.Contains("This comment stays.", File.ReadAllText(PathOf("two.world")), StringComparison.Ordinal);
        Assert.Contains("# the door", File.ReadAllText(PathOf("two.world")), StringComparison.Ordinal);
        Assert.Equal(3, Open().Regions.Count);

        Assert.True(document.Edit("移除区域", edit => edit.RemoveRegion("entity.b")));
        Assert.Equal(["a.scene", "c.scene"], Names(document.Regions.Select(region => region.Path)));
        Assert.Empty(document.World!.Passages);
        Assert.Null(document.Composed.Find("entity.crate"));
        document.Save();
        // Out of the world, but not deleted.
        Assert.Equal(before["b.scene"], File.ReadAllText(PathOf("b.scene")));

        while (document.Undo())
        {
        }
        document.Save();
        Assert.Equal(before["two.world"], File.ReadAllText(PathOf("two.world")));
        Assert.Equal(before["a.scene"], File.ReadAllText(PathOf("a.scene")));
        Assert.Equal(["a.scene", "b.scene"], Names(document.Regions.Select(region => region.Path)));
        while (document.Redo())
        {
        }
        Assert.Equal("c.scene", FileOf(document, "entity.bench"));
        Assert.Single(document.RegionMap!.Regions, region => region.Name == "c");
    }

    [Fact]
    public void TheFirstRegionCanGoToo()
    {
        var document = Open();
        Assert.True(document.Edit("移除区域", edit => edit.RemoveRegion("entity.a")));
        Assert.Equal("b.scene", Path.GetFileName(document.Main.Path));
        Assert.False(document.Edit("移除区域", edit => edit.RemoveRegion("entity.b")));
        Assert.Contains("至少要有一个区域", TakeMessage(document), StringComparison.Ordinal);
        Assert.True(document.Edit("新建", edit => edit.Add("thing")));
        Assert.True(document.Undo());
        Assert.True(document.Undo());
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
        Assert.False(document.IsDirty);
        // Once more: new things go into what is left, not into the file that went.
        Assert.True(document.Edit("移除区域", edit => edit.RemoveRegion("entity.a")));
        Assert.Equal("b.scene", Path.GetFileName(document.Main.Path));
        Assert.True(document.Edit("新建", edit => edit.Add("thing")));
        Assert.True(document.Undo());
        Assert.True(document.Undo());
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void ANewRegionGoesToTheFirstFreePlaceEast()
    {
        var map = Open().RegionMap!;
        Assert.Equal(new Vector3(16f, 2f, 0f), SceneEdit.FreePlaceBeside(map, map.Find("entity.a")!));
        Assert.Equal(new Vector3(16f, 2f, 0f), SceneEdit.FreePlaceBeside(map, map.Find("entity.b")!));
    }

    [Fact]
    public void APassageSetToWhatItIsMakesNoStep()
    {
        var document = Open();
        var passage = document.World!.Passages[0];
        Assert.True(document.Edit("通路", edit => edit.SetPassage(passage.Name, passage.Position, passage.Size)));
        Assert.False(document.Undo());
    }

    [Fact]
    public void TheOutsideOfSomethingDraggedToAnotherRegionCanBeTaken()
    {
        var document = Open();
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        File.WriteAllText(PathOf("a.scene"), File.ReadAllText(PathOf("a.scene")).Replace("intensity = 5", "intensity = 7"));
        File.SetLastWriteTimeUtc(PathOf("a.scene"), DateTime.UtcNow.AddSeconds(5));
        var conflicts = document.PollDisk();
        Assert.NotEmpty(conflicts);
        Assert.True(document.TakeTheirs(conflicts), TakeMessage(document));
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
        Assert.Equal("a.scene", FileOf(document, "entity.shade"));
        Assert.Equal(7f, document.Composed.Find("entity.lamp")!.Get<ZEngine.Render.LightComponent>().Intensity);
        Assert.Empty(document.PollDisk());
    }

    [Fact]
    public void RenamingARegionKeepsItsPassages()
    {
        var document = Open();
        Assert.True(document.Edit("改名", edit => edit.Rename("entity.a", "hall")));
        Assert.Equal("entity.hall", document.World!.Passages[0].From);
        document.Save();
        Assert.Equal("entity.hall", Open().World!.Passages[0].From);
        Assert.False(document.Edit("改名", edit => edit.Rename("entity.lamp", "crate")));
    }

    [Fact]
    public void ARegionCannotBeDeletedCopiedOrAddedAsAnOrdinaryEntity()
    {
        var document = Open();
        Assert.False(document.Edit("删除", edit => edit.Remove("entity.a")));
        Assert.Contains("区域面板", TakeMessage(document), StringComparison.Ordinal);
        Assert.False(document.Edit("复制", edit => edit.Duplicate("entity.a")));
        Assert.False(document.Edit("加组件", edit => edit.AddComponent("entity.lamp", "region")));
        Assert.False(document.Edit("删组件", edit => edit.RemoveComponent("entity.a", "region")));
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void ANewWorldIsWrittenWithItsFirstRegion()
    {
        var path = PathOf(Path.Combine("fresh", "fresh.world"));
        var document = SceneDocument.CreateNewWorld(path, TestScenes.Registry, _folder);
        Assert.Equal(["room_1.scene", "fresh.world"], Names(document.DirtyFiles));
        document.Save();
        var reopened = SceneDocument.Load(path, TestScenes.Registry, _folder);
        Assert.False(reopened.IsDirty);
        Assert.Equal("room_1", Assert.Single(reopened.RegionMap!.Regions).Name);
    }

    [Fact]
    public void OutsideChangesOfTheWorldAreTakenInAndConflictsAreShown()
    {
        var document = Open();
        File.WriteAllText(PathOf("c.scene"), "entity.c.transform.position = 16 2 0\nentity.c.region.size = 8 4 8\n");
        File.WriteAllText(PathOf("two.world"), World.Replace("region.b.file = b.scene", "region.b.file = b.scene\nregion.c.file = c.scene", StringComparison.Ordinal));
        Assert.Empty(document.PollDisk());
        Assert.Equal(3, document.Regions.Count);
        Assert.Empty(document.DirtyFiles);
        Assert.True(document.Undo());
        Assert.Equal(2, document.Regions.Count);
        Assert.True(document.Redo());

        Assert.True(document.Edit("改通路", edit => edit.SetPassage("door", new Vector3(4f, 1.5f, 0f), new Vector3(0.2f, 3f, 1f))));
        File.WriteAllText(PathOf("two.world"), World);
        var conflict = Assert.Single(document.PollDisk());
        Assert.Equal(PathOf("two.world"), conflict.File);
        Assert.Equal(1.5f, document.World!.Passages[0].Position.Y);
        Assert.True(document.TakeTheirs([conflict]));
        Assert.Equal(1f, document.World!.Passages[0].Position.Y);
        Assert.DoesNotContain(PathOf("two.world"), document.DirtyFiles);
    }

    [Fact]
    public void AnOutsideEditAcrossTheBorderStaysAsItWasWritten()
    {
        var document = Open();
        File.WriteAllText(PathOf("a.scene"), File.ReadAllText(PathOf("a.scene")).Replace("entity.table.transform.position = -2 0.5 0", "entity.table.transform.position = 9 0.5 0", StringComparison.Ordinal));
        Assert.Empty(document.PollDisk());
        Assert.Equal("a.scene", FileOf(document, "entity.table"));
        Assert.Single(document.Misplaced);
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void APrefabOpenedFromAWorldIsCheckedAgainstAllRegions()
    {
        var document = Open();
        Assert.True(document.Edit("存为预制体", edit => edit.CreatePrefab("entity.lamp", PathOf("lamp.prefab"))));
        Assert.True(document.Edit("放一个", edit => edit.AddInstance("prefab.lamp", world: Matrix4x4.CreateTranslation(9f, 2f, 0f))));
        Assert.Equal("b.scene", FileOf(document, "entity.lamp_2"));
        Assert.True(document.OpenPrefab("prefab.lamp"));
        Assert.Null(document.RegionMap);
        Assert.True(document.Edit("改名", edit => edit.Rename("entity.shade", "cover")));
        Assert.True(document.Return(0));
        Assert.NotNull(document.Composed.Find("entity.lamp_2.cover"));
        Assert.NotNull(document.RegionMap);
        while (document.Undo())
        {
        }
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void AMoveAcrossTheBorderWhilePlayingIsOneChangeThatCanBeKept()
    {
        var document = Open();
        var play = new PlaySnapshot(document);
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        Assert.True(document.Edit("亮度", edit => edit.Set("entity.lamp", "light", "intensity", "9")));
        Assert.False(document.Edit("新建区域", edit => edit.AddRegion("c", Vector3.Zero, Vector3.One)));
        var changes = play.Changes();
        Assert.Equal(["entity.lamp light.intensity", "entity.lamp transform.position"], changes.Select(change => $"{change.Entity} {change.Key}").Order(StringComparer.Ordinal));
        Assert.True(play.Finish([.. changes.Where(change => change.Key == "transform.position")]));
        Assert.Equal("b.scene", FileOf(document, "entity.lamp"));
        Assert.Equal("b.scene", FileOf(document, "entity.shade"));
        Assert.Equal("5", document.Composed.Find("entity.lamp")!.Source.Values[new FieldPath("", "light", "intensity")].Text);
        Assert.True(document.Undo());
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void KeepingOnlyTheValueLeavesTheEntityInItsFile()
    {
        var document = Open();
        var play = new PlaySnapshot(document);
        Assert.True(document.Edit("移动", edit => Move(edit, "entity.lamp", 6f, 3f, 0f)));
        Assert.True(document.Edit("换父物体", edit => edit.SetParent("entity.table", "entity.crate")));
        var changes = play.Changes();
        Assert.True(play.Finish([.. changes.Where(change => change.Entity == "entity.table")]));
        Assert.Equal("a.scene", FileOf(document, "entity.lamp"));
        Assert.Equal("b.scene", FileOf(document, "entity.table"));
        Assert.Equal(-2f, document.Composed.Find("entity.table")!.Position.X, 4);
    }
}
