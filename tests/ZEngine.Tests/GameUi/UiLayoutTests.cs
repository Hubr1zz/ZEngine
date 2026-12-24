using System.Numerics;
using ZEngine.UI;

namespace ZEngine.Tests.GameUi;

/// <summary>Where containers, anchors and scaling put controls (docs/界面格式.md section 3).</summary>
public sealed class UiLayoutTests : IDisposable
{
    private const string Centered = """
        control.root.type = stack
        control.box.type = column
        control.box.parent = control.root
        control.box.anchor = center
        control.box.width = 200
        control.box.padding = 10
        control.box.gap = 4
        control.a.type = button
        control.a.parent = control.box
        control.a.text = 一
        control.b.type = button
        control.b.parent = control.box
        control.b.text = 二
        """;

    private readonly UiBench _bench = new();

    public void Dispose() => _bench.Dispose();

    [Fact]
    public void AColumnIsCenteredAndStretchesItsChildren()
    {
        _bench.Open(Centered);
        Assert.Equal(new UiRect(0f, 0f, 1000f, 800f), _bench.Rect("root"));
        Assert.Equal(new UiRect(400f, 340f, 200f, 120f), _bench.Rect("box"));
        Assert.Equal(new UiRect(410f, 350f, 180f, 48f), _bench.Rect("a"));
        Assert.Equal(new UiRect(410f, 402f, 180f, 48f), _bench.Rect("b"));
    }

    [Fact]
    public void ScaleMultipliesSizesAndKeepsTheCenter()
    {
        _bench.Scale = 1.5f;
        _bench.Open(Centered);
        Assert.Equal(new UiRect(350f, 310f, 300f, 180f), _bench.Rect("box"));
        Assert.Equal(72f, _bench.Rect("a").Height);
    }

    [Fact]
    public void AResizedWindowMovesWhatIsAnchored()
    {
        _bench.Open(Centered);
        (_bench.Width, _bench.Height) = (500, 400);
        _bench.Frame();
        Assert.Equal(new UiRect(150f, 140f, 200f, 120f), _bench.Rect("box"));
    }

    [Theory]
    [InlineData("top_left", 0f, 0f)]
    [InlineData("top", 450f, 0f)]
    [InlineData("top_right", 900f, 0f)]
    [InlineData("left", 0f, 375f)]
    [InlineData("right", 900f, 375f)]
    [InlineData("bottom_left", 0f, 750f)]
    [InlineData("bottom", 450f, 750f)]
    [InlineData("bottom_right", 900f, 750f)]
    public void AnchorsPlaceInAStack(string anchor, float x, float y)
    {
        _bench.Open($"""
            control.root.type = stack
            control.box.type = stack
            control.box.parent = control.root
            control.box.width = 100
            control.box.height = 50
            control.box.anchor = {anchor}
            """);
        Assert.Equal(new UiRect(x, y, 100f, 50f), _bench.Rect("box"));
    }

    [Fact]
    public void GrowingChildrenShareTheRestOfARowByWeight()
    {
        _bench.Open("""
            control.root.type = row
            control.root.gap = 10
            control.a.type = stack
            control.a.parent = control.root
            control.a.width = 180
            control.b.type = stack
            control.b.parent = control.root
            control.b.grow = 1
            control.c.type = stack
            control.c.parent = control.root
            control.c.grow = 3
            """);
        Assert.Equal((0f, 180f), (_bench.Rect("a").X, _bench.Rect("a").Width));
        Assert.Equal((190f, 200f), (_bench.Rect("b").X, _bench.Rect("b").Width));
        Assert.Equal((400f, 600f), (_bench.Rect("c").X, _bench.Rect("c").Width));
    }

    [Fact]
    public void AGridFillsRowsWithEqualColumns()
    {
        var text = "control.root.type = grid\ncontrol.root.columns = 3\ncontrol.root.gap = 20\n";
        for (var i = 1; i <= 4; i++)
            text += $"control.c{i}.type = button\ncontrol.c{i}.parent = control.root\n";
        _bench.Open(text);
        Assert.Equal(320f, _bench.Rect("c1").Width);
        Assert.Equal((340f, 0f), (_bench.Rect("c2").X, _bench.Rect("c2").Y));
        Assert.Equal((0f, 68f), (_bench.Rect("c4").X, _bench.Rect("c4").Y));
    }

    [Fact]
    public void ScrollGivesWayWhenTheWindowIsTooLow()
    {
        var text = "control.root.type = column\ncontrol.list.type = scroll\ncontrol.list.parent = control.root\ncontrol.list.min_height = 60\n";
        for (var i = 1; i <= 20; i++)
            text += $"control.c{i}.type = button\ncontrol.c{i}.parent = control.list\n";
        text += "control.back.type = button\ncontrol.back.parent = control.root\n";
        _bench.Open(text);
        Assert.Equal(752f, _bench.Rect("back").Y);
        Assert.Equal(752f, _bench.Rect("list").Height);
        for (var i = 0; i < 19; i++)
            _bench.Press(UiButtons.Down);
        Assert.Equal("c20", _bench.Focused);
        Assert.True(_bench.Rect("c20").Bottom <= _bench.Rect("list").Bottom);
        Assert.True(_bench.Rect("c1").Bottom < 0f);
    }

    [Fact]
    public void ALongTextWrapsAndPushesWhatFollows()
    {
        _bench.Width = 100;
        _bench.Open("""
            control.root.type = column
            control.text.type = text
            control.text.parent = control.root
            control.text.wrap = true
            control.text.font = 20
            control.text.text = 一二三四五六七
            control.after.type = button
            control.after.parent = control.root
            """);
        Assert.Equal(60f, _bench.Rect("text").Height);
        Assert.Equal(60f, _bench.Rect("after").Y);
    }

    [Fact]
    public void RowsWithValuesKeepLabelAndControlApart()
    {
        (_bench.Width, _bench.Height) = (480, 600);
        Assert.True(_bench.System.Open("settings"));
        _bench.Frame();
        foreach (var control in _bench.System.Current!.Controls.Where(control => control.Type is UiControlType.Slider or UiControlType.Toggle or UiControlType.Dropdown))
        {
            var part = _bench.System.Layout.ControlPart(control);
            var label = TextBreaker.Measure(control.Text, new FixedFonts(), false, 18);
            Assert.True(control.Rect.X + label <= part.X, $"{control.Name}: label {label} from {control.Rect.X}, control at {part.X}");
        }
    }

    [Theory]
    [InlineData("pause", 1280, 720, 1f)]
    [InlineData("pause", 480, 360, 1f)]
    [InlineData("settings", 1280, 720, 1f)]
    [InlineData("settings", 1920, 1080, 1.5f)]
    [InlineData("settings", 480, 800, 1f)]
    [InlineData("settings", 640, 480, 1.5f)]
    [InlineData("settings", 3840, 2160, 2f)]
    public void TheEnginesScreensFitEveryWindow(string name, int width, int height, float scale)
    {
        var screen = _bench.Screens.Open(name);
        _bench.System.Show(screen, width, height, scale);
        var window = new UiRect(0f, 0f, width, height);
        foreach (var control in screen.Controls)
        {
            var isInList = false;
            for (var at = control.Parent; at != null; at = at.Parent)
                isInList |= at.Type == UiControlType.Scroll;
            if (!isInList)
                Assert.True(window.Intersect(control.Rect) == control.Rect, $"{control.Name} {control.Rect} is outside {window}");
            Assert.True(control.Rect.X >= 0f && control.Rect.Right <= width && control.Rect.Width > 0f, $"{control.Name} {control.Rect}");
        }
        // Nothing lies on top of its neighbour.
        foreach (var parent in screen.Controls.Where(control => control.Type is UiControlType.Column or UiControlType.Scroll))
        {
            for (var i = 1; i < parent.Children.Count; i++)
                Assert.True(parent.Children[i].Rect.Y >= parent.Children[i - 1].Rect.Bottom, $"{parent.Children[i].Name} overlaps {parent.Children[i - 1].Name}");
        }
    }

    [Fact]
    public void RectanglesAreWrittenAsText()
    {
        var screen = _bench.Open(Centered);
        Assert.Contains("control.box.rect = 400 340 200 120\n", screen.DescribeRects());
        Assert.Equal(4, screen.DescribeRects().Count(c => c == '\n'));
    }

    [Fact]
    public void InvisibleControlsTakeNoSpace()
    {
        _bench.Open(Centered + "\ncontrol.a.visible = false");
        Assert.Equal(new UiRect(400f, 366f, 200f, 68f), _bench.Rect("box"));
        Assert.Equal("b", _bench.Focused);
    }

    [Fact]
    public void ImagesKeepTheirProportions()
    {
        _bench.Open("""
            control.root.type = stack
            control.a.type = image
            control.a.parent = control.root
            control.a.anchor = top_left
            control.a.image = x.png
            control.b.type = image
            control.b.parent = control.root
            control.b.anchor = top_left
            control.b.image = x.png
            control.b.height = 100
            """);
        Assert.Equal((64f, 32f), (_bench.Rect("a").Width, _bench.Rect("a").Height));
        Assert.Equal((200f, 100f), (_bench.Rect("b").Width, _bench.Rect("b").Height));
    }
}
