using ZEngine.UI;

namespace ZEngine.Tests.GameUi;

/// <summary>The .ui text: what it says, what is wrong with it, and edits that touch only their own lines.</summary>
public sealed class UiDocumentTests : IDisposable
{
    private const string Text = """
        # The file.

        screen.focus = control.b

        control.root.type = column

        # First
        control.a.type = button
        control.a.parent = control.root
        control.a.text = 甲

        control.b.type = button
        control.b.parent = control.root

        control.group.type = row
        control.group.parent = control.root

        control.c.type = button
        control.c.parent = control.group

        """;

    private readonly UiBench _bench = new();

    public void Dispose() => _bench.Dispose();

    private static UiDocument Doc => UiDocument.Parse("t.ui", Text.Replace("\r", ""));

    private static string[] Children(string text, string parent) => [.. UiDocument.Parse("t.ui", text).ChildrenOf(parent).Select(node => node.Name)];

    private static string Crlf(string text) => text.Replace("\r", "").Replace("\n", "\r\n");

    [Fact]
    public void ReadsTheTreeInFileOrder()
    {
        Assert.Equal("root", Doc.Root.Name);
        Assert.Equal("b", Doc.Focus);
        Assert.Equal(["a", "b", "group"], Children(Doc.Text, "root"));
        Assert.Equal("甲", Doc.Find("a")!.Get("text"));
        Assert.True(Doc.IsInside("c", "root"));
    }

    [Theory]
    [InlineData("control.a.type = buton", "t.ui:1: unknown type 'buton'")]
    [InlineData("control.a.text = x", "t.ui:1: 'a' has no type")]
    [InlineData("control.a.type = button\ncontrol.a.colour = red", "t.ui:2: unknown property 'colour'")]
    [InlineData("control.a.type = button\ncontrol.a.columns = 2", "t.ui:2: a button has no 'columns'")]
    [InlineData("control.a.type = stack\ncontrol.b.type = text", "t.ui:2: 'b' has no parent")]
    [InlineData("control.a.type = stack\ncontrol.b.type = text\ncontrol.b.parent = control.x", "t.ui:3: 'b': there is no control 'x'")]
    [InlineData("control.a.type = text\ncontrol.b.type = text\ncontrol.b.parent = control.a", "t.ui:3: 'b': 'a' is a text")]
    [InlineData("control.r.type = stack\ncontrol.a.type = stack\ncontrol.a.parent = control.b\ncontrol.b.type = stack\ncontrol.b.parent = control.a", "is inside itself")]
    [InlineData("control.A.type = stack", "t.ui:1:")]
    [InlineData("menu = 1", "t.ui:1: unknown key")]
    [InlineData("control.a.type = stack\nscreen.focus = control.z", "t.ui:2: screen.focus: there is no control 'z'")]
    [InlineData("control.a.type = stack\noops", "t.ui:2:")]
    [InlineData("", "no controls")]
    public void ProblemsNameFileAndLine(string text, string expected) => Assert.Contains(expected, Assert.Throws<FormatException>(() => UiDocument.Parse("t.ui", text)).Message);

    [Theory]
    [InlineData("control.a.width = wide", ":2: 'a': width:")]
    [InlineData("control.a.background = color.nope", ":2: 'a': background:")]
    [InlineData("control.a.anchor = middle", ":2: 'a': anchor: must be one of")]
    [InlineData("control.a.visible = yes", ":2: 'a': visible: must be true or false")]
    [InlineData("control.a.padding = 1 2 3", ":2: 'a': padding:")]
    [InlineData("control.b.type = button\ncontrol.b.parent = control.a\ncontrol.b.action = open", ":4: 'b' opens a screen")]
    [InlineData("control.b.type = button\ncontrol.b.parent = control.a\ncontrol.b.action = open\ncontrol.b.target = nowhere", ":5: 'b': there is no screen 'nowhere'")]
    [InlineData("control.b.type = slider\ncontrol.b.parent = control.a\ncontrol.b.setting = setting.window.mode", ":4: a slider cannot set")]
    [InlineData("control.b.type = slider\ncontrol.b.parent = control.a\ncontrol.b.setting = setting.nope", ":4: unknown setting")]
    [InlineData("control.b.type = dropdown\ncontrol.b.parent = control.a", "needs options or a setting")]
    public void WrongValuesNameFileAndLine(string lines, string expected)
    {
        _bench.Write("bad.ui", "control.a.type = stack\n" + lines);
        var message = Assert.Throws<FormatException>(() => _bench.Screens.Open("bad")).Message;
        Assert.Contains(expected, message);
        Assert.StartsWith("ui/bad.ui:", message);
    }

    [Fact]
    public void SetChangesAddsAndRemovesOneLine()
    {
        Assert.Equal(Doc.Text.Replace("甲", "乙"), Doc.Set("a", "text", "乙"));
        Assert.Equal(Doc.Text.Replace("control.a.text = 甲\n", ""), Doc.Set("a", "text", null));
        Assert.Equal(Doc.Text.Replace("control.b.parent = control.root\n", "control.b.parent = control.root\ncontrol.b.text = 乙\n"), Doc.Set("b", "text", "乙"));
    }

    [Fact]
    public void AddPutsAControlAtTheEndOfItsContainer()
    {
        var text = Doc.AddControl("d", UiControlType.Slider, "group", null, ("text", "音量"));
        Assert.Equal(["c", "d"], Children(text, "group"));
        Assert.Equal(["a", "x", "b", "group"], Children(Doc.AddControl("x", UiControlType.Text, "root", "a"), "root"));
        Assert.Throws<ArgumentException>(() => Doc.AddControl("a", UiControlType.Text, "root", null));
    }

    [Fact]
    public void RemoveTakesTheContentAndTheFocusAlong()
    {
        var text = Doc.Remove("group");
        Assert.Equal(["a", "b"], Children(text, "root"));
        Assert.DoesNotContain("control.c.", text);
        Assert.DoesNotContain("First", Doc.Remove("a"));
        Assert.Equal("", UiDocument.Parse("t.ui", Doc.Remove("b")).Focus);
        Assert.Throws<ArgumentException>(() => Doc.Remove("root"));
    }

    [Fact]
    public void MoveChangesOrderAndContainer()
    {
        Assert.Equal(["b", "a", "group"], Children(Doc.Move("b", "root", "a"), "root"));
        Assert.Equal(["b", "group", "a"], Children(Doc.Move("a", "root", null), "root"));
        Assert.Equal(["group", "a", "b"], Children(Doc.Move("group", "root", "a"), "root"));
        var text = Doc.Move("a", "group", "c");
        Assert.Equal(["a", "c"], Children(text, "group"));
        Assert.Contains("# First\ncontrol.a.type", text);
        Assert.Throws<ArgumentException>(() => Doc.Move("root", "group", null));
        Assert.Throws<ArgumentException>(() => Doc.Move("group", "group", null));
    }

    [Fact]
    public void DuplicateCopiesEverythingInsideRightBehind()
    {
        var document = UiDocument.Parse("t.ui", "control.root.type = column\ncontrol.box.type = row\ncontrol.box.parent = control.root\ncontrol.box.gap = 4\ncontrol.a.type = text\ncontrol.a.parent = control.box\ncontrol.a.text = x\ncontrol.last.type = text\ncontrol.last.parent = control.root\n");

        var copied = UiDocument.Parse("t.ui", document.Duplicate("box", out var copy));

        Assert.Equal("box_2", copy);
        Assert.Equal(["box", "box_2", "last"], copied.ChildrenOf("root").Select(node => node.Name));
        Assert.Equal("4", copied.Find("box_2")!.Get("gap"));
        Assert.Equal("x", Assert.Single(copied.ChildrenOf("box_2")).Get("text"));
        Assert.Equal("a_2", Assert.Single(copied.ChildrenOf("box_2")).Name);
    }

    [Fact]
    public void FocusIsAddedChangedAndRemoved()
    {
        const string text = "# Two buttons.\ncontrol.root.type = column\ncontrol.a.type = button\ncontrol.a.parent = control.root\ncontrol.b.type = button\ncontrol.b.parent = control.root\n";
        var first = UiDocument.Parse("t.ui", UiDocument.Parse("t.ui", text).SetFocus("a"));
        Assert.Equal("a", first.Focus);
        var second = UiDocument.Parse("t.ui", first.SetFocus("b"));
        Assert.Equal("b", second.Focus);
        Assert.Equal(text, second.SetFocus(""));
    }

    [Fact]
    public void RenameFollowsReferences()
    {
        Assert.Equal(["c"], Children(Doc.Rename("group", "line"), "line"));
        Assert.Equal("z", UiDocument.Parse("t.ui", Doc.Rename("b", "z")).Focus);
        Assert.Throws<ArgumentException>(() => Doc.Rename("a", "b"));
    }

    [Fact]
    public void EditsKeepWindowsLineEndings()
    {
        var document = UiDocument.Parse("t.ui", Crlf(Text));
        string[] texts = [document.Set("a", "text", "乙"), document.Set("b", "text", "乙"), document.AddControl("d", UiControlType.Text, "root", null), document.Move("b", "root", "a"), document.Move("a", "group", null), document.Remove("a"), document.Rename("a", "z")];
        Assert.All(texts, text => Assert.Equal(Crlf(text), text));
    }

    [Fact]
    public void ABrokenEditKeepsTheLastGoodScreen()
    {
        const string good = "control.root.type = column\ncontrol.a.type = button\ncontrol.a.parent = control.root\ncontrol.a.text = 甲";
        _bench.Open(good);
        _bench.Write("test.ui", "control.root.type = colum");
        _bench.Frame(seconds: 1f);
        Assert.Equal("甲", _bench.System.Current!.Find("a")!.Text);
        Assert.Contains("ui/test.ui:1:", _bench.Told[^1].Error);
        _bench.Write("test.ui", good.Replace('甲', '乙'));
        _bench.Frame(seconds: 1f);
        Assert.Null(_bench.Told[^1].Error);
        Assert.Equal("乙", _bench.System.Current!.Find("a")!.Text);
        Assert.Equal("a", _bench.Focused);
    }

    [Fact]
    public void AGamesStyleChangesOnlyItsOwnKeys()
    {
        var before = _bench.Screens.Style;
        _bench.Write("game.style", "button.height = 60");
        _bench.Frame(seconds: 1f);
        Assert.Equal((60f, before.RowHeight), (_bench.Screens.Style.ButtonHeight, _bench.Screens.Style.RowHeight));
        _bench.Write("game.style", "button.heigth = 60");
        _bench.Frame(seconds: 1f);
        Assert.Contains("ui/game.style:1:", _bench.Told[^1].Error);
        Assert.Equal(60f, _bench.Screens.Style.ButtonHeight);
    }

    [Theory]
    [InlineData("一二三，四", 20, 60f, new[] { "一二", "三，四" })]
    [InlineData("hello big world", 20, 80f, new[] { "hello", "big", "world" })]
    [InlineData("abcdefghij", 20, 50f, new[] { "abcde", "fghij" })]
    [InlineData("一\n二", 20, 500f, new[] { "一", "二" })]
    public void TextBreaksWhereItMay(string text, int size, float width, string[] expected)
    {
        var lines = new List<UiLine>();
        TextBreaker.Break(text, new FixedFonts(), false, size, width, lines);
        Assert.Equal(expected, lines.Select(line => text.Substring(line.Start, line.Length).Trim()));
    }
}
