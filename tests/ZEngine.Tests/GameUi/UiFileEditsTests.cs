#if DEBUG
using ZEngine.Editor;
using ZEngine.UI;

namespace ZEngine.Tests.GameUi;

/// <summary>The file behind the 界面 panel (docs/编辑器.md): every change is in the file and on the undo stack, and nothing written elsewhere is lost.</summary>
public sealed class UiFileEditsTests : IDisposable
{
    private const string Menu = """
        # A menu.
        control.root.type = column

        control.play.type = button
        control.play.parent = control.root
        control.play.text = Play
        control.play.action = resume

        """;

    private readonly UiBench _bench = new();
    private CommandStack _history = new();
    private readonly List<string> _told = [];
    private readonly UiFileEdits _edits;

    public UiFileEditsTests()
    {
        _bench.Write("menu.ui", Menu);
        _edits = new UiFileEdits(Assert.Single(_bench.Screens.List()), _bench.Screens, () => _history, _told.Add);
    }

    private string Written => File.ReadAllText(_edits.File.Path);

    public void Dispose() => _bench.Dispose();

    [Fact]
    public void AnEditIsInTheFileAndCanBeUndone()
    {
        Assert.True(_edits.Edit("text", document => document.Set("play", "text", "Go")));

        Assert.Contains("control.play.text = Go", Written);
        Assert.False(_history.HasSceneChanges);
        _history.Undo();
        Assert.Equal(Menu, Written);
        _edits.Poll(0, now: true);
        Assert.Equal("Play", _edits.Screen.Find("play")!.Text);
        _history.Redo();
        Assert.Contains("control.play.text = Go", Written);
    }

    [Fact]
    public void DraggingIsOneStep()
    {
        for (var width = 100; width <= 300; width += 50)
            Assert.True(_edits.Preview("width", document => document.Set("play", "width", $"{width}")));

        Assert.Equal(Menu, Written);
        Assert.Empty(_history.Commands);
        Assert.True(_edits.Commit());
        Assert.Contains("control.play.width = 300", Written);
        Assert.Single(_history.Commands);
        _history.Undo();
        Assert.Equal(Menu, Written);
    }

    [Theory]
    [InlineData("action", "fly")]
    [InlineData("width", "wide")]
    [InlineData("text", "a # comment")]
    public void AChangeTheGameCouldNotLoadIsRefused(string property, string value)
    {
        Assert.False(_edits.Edit("wrong", document => document.Set("play", property, value)));

        Assert.Equal(Menu, Written);
        Assert.Empty(_history.Commands);
        Assert.Single(_told);
    }

    [Fact]
    public void UndoLeavesAFileAloneThatWasChangedElsewhere()
    {
        _edits.Edit("text", document => document.Set("play", "text", "Go"));
        var other = Written + "# a note\n";
        _bench.Write("menu.ui", other);

        _history.Undo();

        Assert.Equal(other, Written);
        Assert.Single(_told);
    }

    [Fact]
    public void AnEditDoesNotOverwriteAFileThatWasChangedElsewhere()
    {
        var other = Menu + "# a note\n";
        _bench.Write("menu.ui", other);

        Assert.False(_edits.Edit("text", document => document.Set("play", "text", "Go")));

        Assert.Equal(other, Written);
        Assert.Equal("Play", _edits.Screen.Find("play")!.Text);
        Assert.Single(_told);
        // The new text has been read by now, so the next try works.
        Assert.True(_edits.Edit("text", document => document.Set("play", "text", "Go")));
        Assert.Contains("# a note", Written);
    }

    [Fact]
    public void ABrokenFileStopsEditingUntilItIsGoodAgain()
    {
        _bench.Write("menu.ui", Menu + "control.play.colour = red\n");
        _edits.Poll(0, now: true);

        Assert.StartsWith("ui/menu.ui:", _edits.Error);
        Assert.Equal("Play", _edits.Screen.Find("play")!.Text);
        Assert.False(_edits.Edit("text", document => document.Set("play", "text", "Go")));

        _bench.Write("menu.ui", Menu.Replace("Play", "Start"));
        _edits.Poll(0, now: true);
        Assert.Null(_edits.Error);
        Assert.Equal("Start", _edits.Screen.Find("play")!.Text);
    }

    [Fact]
    public void AStyleThatLosesATokenIsToldUntilItIsBack()
    {
        _bench.Write("game.style", "space.mine = 8\n");
        _bench.Screens.Poll(1);
        Assert.True(_edits.Edit("width", document => document.Set("play", "width", "space.mine")));

        _bench.Write("game.style", "space.other = 8\n");
        _bench.Screens.Poll(1);
        _edits.Rebuild();
        Assert.Contains("space.mine", _edits.Error);

        _bench.Write("game.style", "space.mine = 8\n");
        _bench.Screens.Poll(1);
        _edits.Rebuild();
        Assert.Null(_edits.Error);
        Assert.True(_edits.Edit("text", document => document.Set("play", "text", "Go")));
    }

    [Fact]
    public void AfterAnotherSceneIsOpenEditsGoOnItsUndoStack()
    {
        var before = _history;
        _history = new CommandStack();

        Assert.True(_edits.Edit("text", document => document.Set("play", "text", "Go")));

        Assert.Empty(before.Commands);
        Assert.Single(_history.Commands);
    }

    [Fact]
    public void ADeletedFileIsToldAndNotWrittenAgain()
    {
        File.Delete(_edits.File.Path);

        Assert.False(_edits.Edit("text", document => document.Set("play", "text", "Go")));

        Assert.False(File.Exists(_edits.File.Path));
        Assert.Single(_told);
    }

    [Fact]
    public void EveryNewControlLoadsInEveryContainer()
    {
        var containers = Enum.GetValues<UiControlType>().Where(UiSchema.IsContainer);
        foreach (var container in containers)
        {
            Assert.True(_edits.Edit("container", document => document.AddControl($"in_{UiSchema.Word(container)}", container, "root", null, UiTemplates.Start(container, UiControlType.Column))), string.Join('\n', _told));
            foreach (var type in Enum.GetValues<UiControlType>())
                Assert.True(_edits.Edit("control", document => document.AddControl(document.FreeName(UiSchema.Word(type)), type, $"in_{UiSchema.Word(container)}", null, UiTemplates.Start(type, container))), string.Join('\n', _told));
        }
    }

    [Fact]
    public void NewScreensLoad()
    {
        foreach (var text in new[] { UiTemplates.Blank("fresh"), UiTemplates.Menu("fresh") })
            UiScreen.Load("fresh", UiDocument.Parse("fresh.ui", text), UiStyle.CreateDefault(), PlayerSettings.Create());
    }
}
#endif
