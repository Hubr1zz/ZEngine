using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The editor's document without any window (docs/编辑器.md): commands, undo, tuned marks, files, prefabs, outside changes.</summary>
public sealed class SceneDocumentTests : IDisposable
{
    // Edited as text below, so its line ends must not depend on the checkout.
    private static readonly string Room = """
        # A room.

        entity.floor.transform.position = 0 -0.1 0
        entity.floor.box.size = 8 0.2 8
        entity.table.transform.position = 2 0.5 0
        entity.table.transform.rotation = 0 90 0
        entity.table.box.size = 1 1 1
        entity.cup.parent = entity.table
        entity.cup.transform.position = 0 0.6 0
        entity.cup.box.size = 0.1 0.2 0.1
        entity.lamp.prefab = prefab.lamp
        entity.lamp.transform.position = 0 2 0
        """.ReplaceLineEndings("\n");

    private const string Lamp = "entity.lamp.box.size = 0.2 0.2 0.2\nentity.bulb.parent = entity.lamp\nentity.bulb.transform.position = 0 -0.2 0\nentity.bulb.light.intensity = 100\n";

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-editor-").FullName;

    private string ScenePath => Path.Combine(_folder, "room.scene");

    public SceneDocumentTests()
    {
        File.WriteAllText(ScenePath, SceneFile.Parse(Room, "room.scene", TestScenes.Registry).ToText());
        File.WriteAllText(Path.Combine(_folder, "lamp.prefab"), SceneFile.Parse(Lamp, "lamp.prefab", TestScenes.Registry).ToText());
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SceneDocument Open() => SceneDocument.Load(ScenePath, TestScenes.Registry, _folder);

    private static Vector3 PositionOf(SceneDocument document, string id) => document.Composed.Find(id)!.Position;

    private static string TakeMessage(SceneDocument document) => document.TryTakeMessage(out var message) ? message.Text : "";

    [Fact]
    public void EditsAreUndoneAndRedone()
    {
        var document = Open();
        Assert.False(document.IsDirty);
        Assert.True(document.Edit("移动 杯子", edit => edit.SetWorld("entity.cup", Matrix4x4.CreateTranslation(1f, 1f, 1f))));
        Assert.Equal(new Vector3(1f, 1f, 1f), PositionOf(document, "entity.cup"), (a, b) => Vector3.Distance(a, b) < 1e-3f);
        Assert.Contains("entity.cup.transform.position = -1 0.5 -1 @tuned", document.Main.ToText());
        Assert.True(document.IsDirty);
        Assert.Equal("移动 杯子", document.History.NextUndo!.Name);
        Assert.True(document.Undo());
        Assert.DoesNotContain("@tuned", document.Main.ToText());
        Assert.False(document.IsDirty);
        Assert.True(document.Redo());
        Assert.Contains("@tuned", document.Main.ToText());
        Assert.False(document.Redo());
    }

    [Fact]
    public void NothingChangesOutsideACommand()
    {
        var document = Open();
        Assert.Throws<InvalidOperationException>(() => document.Main.RemoveEntity("entity.cup"));
        Assert.Throws<InvalidOperationException>(() => document.Prefabs.Get("prefab.lamp").AddEntity("entity.x"));
        Assert.Throws<InvalidOperationException>(() => document.Composed.Files[0].Set("entity.cup", new FieldPath("", "box", "size"), "1 1 1"));
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void ARefusedEditLeavesNoTrace()
    {
        var document = Open();
        var text = document.Main.ToText();
        Assert.False(document.Edit("坏", edit =>
        {
            edit.Set("entity.cup", "box", "size", "2 2 2");
            edit.SetParent("entity.table", "entity.cup");
        }));
        Assert.Contains("不能把物体挂到它自己下面", TakeMessage(document));
        Assert.False(document.Edit("坏", edit => edit.Set("entity.cup", "box", "size", "big")));
        Assert.Contains("没有生效", TakeMessage(document));
        Assert.Equal((text, 0), (document.Main.ToText(), document.History.Commands.Count));
    }

    [Fact]
    public void ADragIsOneStepAndCanBeCancelled()
    {
        var document = Open();
        document.Selection.Set("entity.cup");
        using (var drag = document.Begin("移动"))
        {
            for (var x = 1; x <= 3; x++)
                Assert.True(drag.Apply(edit => edit.SetWorld("entity.table", Matrix4x4.CreateTranslation(x, 0f, 0f))));
            Assert.Equal(new Vector3(3f, 0f, 0f), PositionOf(document, "entity.table"));
            drag.Commit();
        }
        Assert.Single(document.History.Commands);
        using (var drag = document.Begin("移动"))
            drag.Apply(edit => edit.Remove("entity.table"));
        Assert.Equal(new Vector3(3f, 0f, 0f), PositionOf(document, "entity.table"));
        Assert.Single(document.History.Commands);
        Assert.Equal(["entity.cup"], document.Selection.Ids);
    }

    [Fact]
    public void CopiesKeepTheirPlaceAndGetNewNames()
    {
        var document = Open();
        var cup = PositionOf(document, "entity.cup");
        IReadOnlyList<string> created = [];
        Assert.True(document.Edit("原地复制", edit => created = edit.Duplicate("entity.table", "entity.cup", "entity.lamp.bulb")));
        Assert.Equal(["entity.table_2", "entity.lamp_bulb"], created);
        Assert.Equal(cup, PositionOf(document, "entity.cup_2"));
        Assert.Equal("entity.table_2", document.Composed.Find("entity.cup_2")!.Parent!.Id);
        Assert.Equal(100f, document.Composed.Find("entity.lamp_bulb")!.Get<LightComponent>().Intensity);
        var clip = SceneClip.Copy(document.Composed, ["entity.cup"])!;
        var parsed = SceneClip.Parse(clip.Text, TestScenes.Registry)!;
        Assert.True(document.Edit("粘贴", edit => created = edit.Paste(parsed)));
        Assert.Equal(["entity.cup_3"], created);
        Assert.Null(document.Composed.Find("entity.cup_3")!.Parent);
        Assert.Equal(cup, PositionOf(document, "entity.cup_3"), (a, b) => Vector3.Distance(a, b) < 1e-3f);
        Assert.Null(SceneClip.Parse("hello", TestScenes.Registry));
    }

    [Fact]
    public void RemovingReachesPartsOfInstances()
    {
        var document = Open();
        Assert.True(document.Edit("删除", edit => edit.Remove("entity.table", "entity.lamp.bulb")));
        Assert.Equal(["entity.floor", "entity.lamp"], document.Composed.Entities.Select(entity => entity.Id));
        Assert.Contains("entity.lamp.removed.bulb = 1", document.Main.ToText());
        Assert.True(document.Edit("恢复部件", edit => edit.RestorePart("entity.lamp", "bulb")));
        Assert.NotNull(document.Composed.Find("entity.lamp.bulb"));
    }

    [Fact]
    public void SetParentKeepsThePlaceInTheWorld()
    {
        var document = Open();
        var cup = document.Composed.Find("entity.cup")!.World;
        Assert.True(document.Edit("换父物体", edit => edit.SetParent("entity.cup", "entity.lamp.bulb")));
        var moved = document.Composed.Find("entity.cup")!;
        Assert.Equal("entity.lamp.bulb", moved.Parent!.Id);
        Assert.Equal(cup.Translation, moved.Position, (a, b) => Vector3.Distance(a, b) < 1e-3f);
        Assert.DoesNotContain("@tuned", document.Main.ToText());
    }

    [Fact]
    public void AnEditedPrefabReachesTheSceneAndUndoGoesBackThere()
    {
        var document = Open();
        Assert.True(document.OpenPrefab("prefab.lamp"));
        Assert.Equal(["entity.bulb", "entity.lamp"], document.Composed.Entities.Select(entity => entity.Id));
        Assert.True(document.Edit("改亮度", edit => edit.Set("entity.bulb", "light", "intensity", "300")));
        Assert.True(document.Edit("改名", edit => edit.Rename("entity.bulb", "shine")));
        Assert.True(document.Return(0));
        Assert.Equal(300f, document.Composed.Find("entity.lamp.shine")!.Get<LightComponent>().Intensity);
        Assert.Equal([Path.Combine(_folder, "lamp.prefab")], document.DirtyFiles);
        document.Undo();
        Assert.Equal(2, document.Open.Count);
        Assert.NotNull(document.Composed.Find("entity.bulb"));
    }

    [Fact]
    public void APrefabIsCreatedRenamedSavedAndUndone()
    {
        var document = Open();
        var old = Path.Combine(_folder, "lamp.prefab");
        File.WriteAllText(Path.Combine(_folder, "other.scene"), "entity.l.prefab = prefab.lamp\n");
        Assert.True(document.Edit("存为预制体", edit => edit.CreatePrefab("entity.table", Path.Combine(_folder, "table.prefab"))));
        Assert.NotNull(document.Composed.Find("entity.table.cup"));
        Assert.True(document.Edit("改名", edit => edit.RenamePrefab("prefab.lamp", "wall_lamp")));
        Assert.False(document.Edit("改名", edit => edit.RenamePrefab("prefab.table", "wall_lamp")));
        document.Save();
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(_folder, "wall_lamp.prefab")));
        Assert.Equal("entity.l.prefab = prefab.wall_lamp\n", File.ReadAllText(Path.Combine(_folder, "other.scene")));
        var again = Open();
        Assert.Equal(document.Composed.Entities.Select(entity => (entity.Id, entity.World)), again.Composed.Entities.Select(entity => (entity.Id, entity.World)));
        document.Undo();
        document.Undo();
        document.Save();
        Assert.Equal(SceneFile.Parse(Room, "room.scene", TestScenes.Registry).ToText(), File.ReadAllText(ScenePath));
        Assert.Equal(["lamp.prefab", "other.scene", "room.scene"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void OverridesAreAppliedAndReverted()
    {
        var document = Open();
        document.Edit("改亮度", edit => edit.Set("entity.lamp.bulb", "light", "intensity", "250"));
        Assert.Contains("entity.lamp.override.bulb.light.intensity = 250 @tuned", document.Main.ToText());
        Assert.True(document.Edit("恢复", edit => edit.Revert("entity.lamp.bulb", "light", "intensity")));
        Assert.Equal(100f, document.Composed.Find("entity.lamp.bulb")!.Get<LightComponent>().Intensity);
        document.Undo();
        Assert.True(document.Edit("应用", edit => edit.Apply("entity.lamp.bulb", "light", "intensity")));
        Assert.DoesNotContain("override", document.Main.ToText());
        Assert.Contains("entity.bulb.light.intensity = 250 @tuned", document.Prefabs.Get("prefab.lamp").ToText());
        Assert.False(document.Edit("删组件", edit => edit.RemoveComponent("entity.lamp.bulb", "light")));
    }

    [Fact]
    public void OutsideChangesAreMergedFieldByField()
    {
        var document = Open();
        document.Edit("改盒子", edit => edit.Set("entity.cup", "box", "size", "0.3 0.3 0.3"));
        Change("entity.floor.box.size = 8 0.2 8", "entity.floor.box.size = 9 0.2 9");
        Assert.Empty(document.PollDisk());
        Assert.Equal(new Vector3(9f, 0.2f, 9f), document.Composed.Find("entity.floor")!.Get<BoxComponent>().Size);
        Assert.Equal(new Vector3(0.3f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
        Assert.Contains("已载入 room.scene 的外部改动", TakeMessage(document));
        // The same field on both sides: the unsaved edit stays until the person decides.
        Change("entity.cup.box.size = 0.1 0.2 0.1", "entity.cup.box.size = 5 5 5");
        var conflict = Assert.Single(document.PollDisk());
        Assert.Equal(new MergeConflict(ScenePath, "entity.cup", "box.size", "0.3 0.3 0.3", "5 5 5"), conflict);
        Assert.Equal(new Vector3(0.3f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
        Assert.True(document.TakeTheirs([conflict]));
        Assert.Equal(new Vector3(5f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
        Assert.False(document.IsDirty);

        void Change(string from, string to)
        {
            var text = File.ReadAllText(ScenePath);
            Assert.Contains(from, text);
            File.WriteAllText(ScenePath, text.Replace(from, to));
            File.SetLastWriteTimeUtc(ScenePath, File.GetLastWriteTimeUtc(ScenePath).AddSeconds(2));
        }
    }

    [Fact]
    public void ANewSceneIsBuiltSavedAndReadBack()
    {
        var path = Path.Combine(_folder, "new", "den.scene");
        var document = SceneDocument.CreateNew(path, TestScenes.Registry, _folder);
        Assert.True(document.IsDirty);
        document.Edit("放置", edit =>
        {
            var id = edit.Add("Crate 1", world: Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(1f, 2f, 3f));
            edit.AddComponent(id, "box");
            edit.AddInstance("prefab.lamp", id);
        });
        document.Save();
        var again = SceneDocument.Load(path, TestScenes.Registry, _folder);
        Assert.Equal(["entity.crate_1", "entity.lamp", "entity.lamp.bulb"], again.Composed.Entities.Select(entity => entity.Id));
        Assert.Equal(new Vector3(1f, 2f, 3f), PositionOf(again, "entity.crate_1"));
    }

    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(30f, -120f, 45f)]
    [InlineData(-80f, 170f, -20f)]
    [InlineData(10f, 300f, 400f)]
    public void AnglesSurviveTheWayThroughAMatrix(float x, float y, float z)
    {
        var transform = new TransformComponent { Position = new Vector3(1f, 2f, 3f), Rotation = new Vector3(x, y, z), Scale = new Vector3(1f, 2f, 0.5f) };
        var back = SceneTransform.FromMatrix(transform.Matrix, transform);
        Assert.Equal(transform.Rotation, back.Rotation, (a, b) => Vector3.Distance(a, b) < 0.02f);
        Assert.Equal(transform.Scale, back.Scale, (a, b) => Vector3.Distance(a, b) < 1e-3f);
    }

    [Fact]
    public void AnOutsideChangeMayBringItsOwnPrefab()
    {
        var document = Open();
        document.Edit("改盒子", edit => edit.Set("entity.cup", "box", "size", "0.3 0.3 0.3"));
        WriteOutside(Path.Combine(_folder, "chair.prefab"), "entity.chair.box.size = 1 1 1\n");
        WriteOutside(Path.Combine(_folder, "lamp.prefab"), Lamp + "entity.shade.parent = entity.lamp\nentity.shade.box.size = 1 1 1\n");
        WriteOutside(ScenePath, Room.Replace("# A room.", "# Their room.") + "\nentity.seat.prefab = prefab.chair\nentity.lamp.override.shade.box.size = 2 2 2\n");
        Assert.Empty(document.PollDisk());
        Assert.NotNull(document.Composed.Find("entity.seat"));
        Assert.Equal(new Vector3(2f), document.Composed.Find("entity.lamp.shade")!.Get<BoxComponent>().Size);
        Assert.Equal(new Vector3(0.3f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
        Assert.StartsWith("# Their room.", document.Main.ToText());
        Assert.Equal(ScenePath, Assert.Single(document.DirtyFiles));
        Assert.True(document.Undo());
        Assert.Null(document.Composed.Find("entity.seat"));
    }

    [Fact]
    public void OutsideChangesThatDoNotFitAreAskedAboutAsAWhole()
    {
        var document = Open();
        document.Edit("删桌子", edit => edit.Remove("entity.table"));
        WriteOutside(ScenePath, Room + "\nentity.plate.parent = entity.table\nentity.plate.box.size = 1 1 1\n");
        var conflict = Assert.Single(document.PollDisk());
        Assert.True(conflict.IsWholeFile);
        Assert.Null(document.Composed.Find("entity.plate"));
        Assert.True(document.TakeTheirs([conflict]));
        Assert.NotNull(document.Composed.Find("entity.plate"));
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void AConflictBelongsToItsFileAndCoversAWholeRemovedComponent()
    {
        var document = Open();
        document.OpenPrefab("prefab.lamp");
        document.Edit("改灯", edit => edit.Set("entity.lamp", "transform", "position", "0 7 0"));
        document.Return(0);
        document.Edit("改", edit =>
        {
            edit.Set("entity.lamp", "transform", "position", "0 5 0");
            edit.Set("entity.cup", "box", "size", "0.3 0.3 0.3");
        });
        WriteOutside(ScenePath, Room.Replace("position = 0 2 0", "position = 0 3 0").Replace("entity.cup.box.size = 0.1 0.2 0.1\n", ""));
        var conflicts = document.PollDisk();
        Assert.Equal(["entity.cup|box", "entity.lamp|transform.position"], conflicts.Select(conflict => $"{conflict.Entity}|{conflict.Key}").Order(StringComparer.Ordinal));
        Assert.Equal(new Vector3(0.3f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
        Assert.True(document.TakeTheirs(conflicts));
        Assert.False(document.Composed.Find("entity.cup")!.Source.Has("box"));
        Assert.Equal(new Vector3(0f, 3f, 0f), PositionOf(document, "entity.lamp"));
        Assert.Contains("0 7 0", document.Prefabs.Get("prefab.lamp").ToText());
    }

    private static void WriteOutside(string path, string text)
    {
        var known = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, known.AddSeconds(2));
    }

    [Fact]
    public void AMistakeInAnEditLeavesNoTrace()
    {
        var document = Open();
        var text = document.Main.ToText();
        Assert.Throws<IndexOutOfRangeException>(() => document.Edit("扩展", edit =>
        {
            edit.Set("entity.cup", "box", "size", "2 2 2");
            throw new IndexOutOfRangeException();
        }));
        Assert.Equal((text, 0, false), (document.Main.ToText(), document.History.Commands.Count, document.IsInGesture));
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.1f), document.Composed.Find("entity.cup")!.Get<BoxComponent>().Size);
    }

    [Fact]
    public void RemovingAPartOfANestedInstanceReachesTheUsersOfThePrefab()
    {
        WriteOutside(Path.Combine(_folder, "corner.prefab"), "entity.corner.box.size = 1 1 1\nentity.light.parent = entity.corner\nentity.light.prefab = prefab.lamp\n");
        WriteOutside(ScenePath, Room + "\nentity.nook.prefab = prefab.corner\nentity.nook.override.light.bulb.light.intensity = 5\nentity.cable.parent = entity.nook.light.bulb\nentity.cable.box.size = 1 1 1\n");
        var document = Open();
        document.OpenPrefab("prefab.corner");
        Assert.True(document.Edit("删", edit => edit.Remove("entity.light.bulb")), TakeMessage(document));
        document.Return(0);
        Assert.Null(document.Composed.Find("entity.nook.light.bulb"));
        Assert.Equal("entity.nook", document.Composed.Find("entity.cable")!.Parent!.Id);
    }

    [Fact]
    public void AComponentAddedWhilePlayingStaysWhole()
    {
        var document = Open();
        var snapshot = new PlaySnapshot(document);
        document.Edit("加灯", edit => edit.AddComponent("entity.cup", "light"));
        document.Edit("调亮", edit => edit.Set("entity.cup", "light", "intensity", "3"));
        var change = Assert.Single(snapshot.Changes());
        Assert.Equal(("light", true), (change.Key, change.IsComponent));
        Assert.True(snapshot.Finish([change]));
        Assert.Equal(3f, document.Composed.Find("entity.cup")!.Get<LightComponent>().Intensity);
        Assert.Empty(SceneFile.Parse(document.Main.ToText(), ScenePath, TestScenes.Registry).MissingFields);
    }

    [Fact]
    public void StoppingPlayGoesBackExceptForWhatIsKept()
    {
        var document = Open();
        document.Edit("前", edit => edit.Set("entity.floor", "box", "size", "9 0.2 9"));
        var before = document.Main.ToText();
        var snapshot = new PlaySnapshot(document);
        Assert.False(document.Undo());
        document.Edit("移动", edit => edit.Set("entity.cup", "transform", "position", "0 1 0"));
        document.Edit("改大", edit => edit.Set("entity.table", "box", "size", "2 2 2"));
        document.Edit("删", edit => edit.Remove("entity.lamp"));
        document.Edit("加", edit => edit.Add("crate"));
        var changes = snapshot.Changes();
        Assert.Equal(["entity.crate|", "entity.cup|transform.position", "entity.lamp|", "entity.table|box.size"], changes.Select(change => $"{change.Entity}|{change.Key}").Order(StringComparer.Ordinal));
        var moved = changes.Single(change => change.Entity == "entity.cup");
        Assert.Equal(("0 0.6 0", "0 1 0"), (moved.Before, moved.After));

        Assert.True(snapshot.Finish([moved, changes.Single(change => change.Entity == "entity.crate")]));
        var after = document.Main.ToText();
        Assert.Contains("entity.cup.transform.position = 0 1 0 @tuned", after);
        Assert.Contains("entity.crate.", after);
        Assert.Contains("entity.lamp.prefab", after);
        Assert.DoesNotContain("2 2 2", after);
        // One step back takes away what was kept, the next what was done before playing.
        Assert.Equal("保留试玩中的改动", document.History.NextUndo!.Name);
        Assert.True(document.Undo());
        Assert.Equal(before, document.Main.ToText());
        Assert.True(document.Undo());
        Assert.False(document.IsDirty);
    }

    [Fact]
    public void KeepingPartOfWhatBelongsTogetherIsRefused()
    {
        var document = Open();
        var snapshot = new PlaySnapshot(document);
        document.Edit("加", edit => edit.SetParent("entity.cup", edit.Add("shelf")));
        var playing = document.Main.ToText();
        var parentOnly = snapshot.Changes().Where(change => change.Entity == "entity.cup").ToArray();
        Assert.NotEmpty(parentOnly);
        Assert.False(snapshot.Finish(parentOnly));
        Assert.True(document.IsPlaying);
        Assert.Equal(playing, document.Main.ToText());
        Assert.NotEqual("", TakeMessage(document));
        Assert.True(snapshot.Finish([]));
        Assert.False(document.IsPlaying);
        Assert.False(document.IsDirty);
    }
}
