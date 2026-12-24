using System.Numerics;

namespace ZEngine.UI;

/// <summary>A rectangle in pixels of the target, y down.</summary>
public readonly record struct UiRect(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;

    public float Bottom => Y + Height;

    public Vector2 Center => new(X + Width / 2f, Y + Height / 2f);

    public bool Contains(Vector2 point) => point.X >= X && point.X < Right && point.Y >= Y && point.Y < Bottom;

    public UiRect Inset(in UiInsets insets) => new(X + insets.Left, Y + insets.Top, MathF.Max(Width - insets.Horizontal, 0f), MathF.Max(Height - insets.Vertical, 0f));

    public UiRect Intersect(in UiRect other)
    {
        var x = MathF.Max(X, other.X);
        var y = MathF.Max(Y, other.Y);
        return new UiRect(x, y, MathF.Max(MathF.Min(Right, other.Right) - x, 0f), MathF.Max(MathF.Min(Bottom, other.Bottom) - y, 0f));
    }
}

/// <summary>Distances from the four edges.</summary>
public readonly record struct UiInsets(float Top, float Right, float Bottom, float Left)
{
    public float Horizontal => Left + Right;

    public float Vertical => Top + Bottom;
}

/// <summary>Where a child sits across its container's direction, or a text in its control.</summary>
public enum UiAlign
{
    Auto,
    Fill,
    Start,
    Center,
    End,
}

/// <summary>Where a child of a layered container sits.</summary>
public enum UiPlace
{
    Fill,
    Center,
    Top,
    Bottom,
    Left,
    Right,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    TopWide,
    BottomWide,
    LeftWide,
    RightWide,
}

/// <summary>What a button does when it is pressed.</summary>
public enum UiAction
{
    None,

    /// <summary>Opens the screen <see cref="UiControl.Target"/> on top of this one.</summary>
    Open,

    /// <summary>Closes this screen.</summary>
    Back,

    /// <summary>Closes every screen; the game goes on.</summary>
    Resume,

    /// <summary>Asks the host to end the game.</summary>
    Quit,
}

public enum UiFit
{
    Contain,
    Cover,
    Stretch,
}

/// <summary>
/// One control of an open screen. The values come from the <c>.ui</c> file (sizes in points); <see cref="Rect"/> is where
/// the last layout put it, in pixels. Code may change <see cref="Text"/>, <see cref="Visible"/> and <see cref="Value"/>.
/// </summary>
public sealed class UiControl
{
    private readonly List<UiControl> _children = [];
    private string _text = "";
    private bool _visible = true;
    private float _value;

    internal UiControl(string name, UiControlType type)
    {
        Name = name;
        Type = type;
    }

    public string Name { get; }

    public UiControlType Type { get; }

    public UiControl? Parent { get; private set; }

    public IReadOnlyList<UiControl> Children => _children;

    /// <summary><see cref="Children"/> for loops that must not allocate an enumerator.</summary>
    internal List<UiControl> ChildList => _children;

    /// <summary>Where the last layout put it, in pixels; empty while hidden.</summary>
    public UiRect Rect { get; internal set; }

    /// <summary>The part of <see cref="Rect"/> that is not cut off by a scroll container.</summary>
    public UiRect Clip { get; internal set; }

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value)
                return;
            _text = value;
            LineWidth = -1f;
            Changed = true;
        }
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value)
                return;
            _visible = value;
            Changed = true;
        }
    }

    /// <summary>The value shown: a slider's number, 0 or 1 of a toggle, the index of a dropdown's choice.</summary>
    public float Value
    {
        get => _value;
        set
        {
            if (_value == value)
                return;
            _value = value;
            Changed = true;
        }
    }

    /// <summary>Whether it takes the focus.</summary>
    public bool IsInteractive => Type >= UiControlType.Button;

    /// <summary>Set by changes the next layout has to see.</summary>
    internal bool Changed { get; set; } = true;

    internal float Width { get; init; }

    internal float Height { get; init; }

    internal float MinWidth { get; init; }

    internal float MaxWidth { get; init; }

    internal float MinHeight { get; init; }

    internal float MaxHeight { get; init; }

    internal float Grow { get; init; }

    internal UiAlign Align { get; init; }

    internal UiPlace Place { get; init; }

    internal UiInsets Margin { get; init; }

    internal UiInsets Padding { get; init; }

    internal float Gap { get; init; }

    internal int Columns { get; init; } = 1;

    internal UiAlign AlignItems { get; init; } = UiAlign.Fill;

    /// <summary>Start, center, end, or <see cref="UiAlign.Fill"/> for spread.</summary>
    internal UiAlign Justify { get; init; } = UiAlign.Start;

    internal float Font { get; init; }

    internal bool Strong { get; init; }

    internal Vector4 Color { get; init; }

    internal UiAlign TextAlign { get; init; } = UiAlign.Start;

    internal bool Wrap { get; init; } = true;

    internal Vector4 Background { get; init; }

    internal Vector4 Border { get; init; }

    internal float Radius { get; init; }

    internal float Shadow { get; init; }

    /// <summary>Picture file of an image.</summary>
    public string Image { get; internal init; } = "";

    internal UiFit Fit { get; init; }

    internal float Slice { get; init; }

    internal Vector4 Tint { get; init; } = Vector4.One;

    public UiAction Action { get; internal init; }

    /// <summary>Name of the screen <see cref="UiAction.Open"/> opens.</summary>
    public string Target { get; internal init; } = "";

    /// <summary>Id of the player setting it shows and changes; empty when it only holds <see cref="Value"/>.</summary>
    public string Setting { get; internal init; } = "";

    public float Min { get; internal init; }

    public float Max { get; internal init; } = 1f;

    public float Step { get; internal init; } = 0.1f;

    /// <summary>Choices of a dropdown.</summary>
    public IReadOnlyList<string> Options { get; internal init; } = [];

    // ---- state of the last layout and of the animation ------------------------------------------------------

    internal List<UiLine> Lines { get; } = [];

    /// <summary>Width and font size <see cref="Lines"/> were broken for; width -1 = not yet.</summary>
    internal float LineWidth { get; set; } = -1f;

    internal int LineFont { get; set; }

    /// <summary>Height of everything inside a scroll container, and how far it is scrolled.</summary>
    internal float ContentHeight { get; set; }

    internal float Scroll { get; set; }

    /// <summary>0..1: how far the focus highlight has faded in.</summary>
    internal float FocusAmount { get; set; }

    /// <summary>0..1: where a toggle's knob stands.</summary>
    internal float KnobAmount { get; set; }

    internal void Add(UiControl child)
    {
        child.Parent = this;
        _children.Add(child);
    }
}

/// <summary>One line of a broken text: a range of the string and its width in pixels.</summary>
internal readonly record struct UiLine(int Start, int Length, float Width);
