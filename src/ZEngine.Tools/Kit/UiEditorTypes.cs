using System.Numerics;

namespace ZEngine.Tools.Kit;

/// <summary>Where a docked panel first appears; afterwards the human's own layout counts.</summary>
public enum UiDockSide
{
    Left,
    Right,
    Bottom,

    /// <summary>The middle, behind the viewport's tab.</summary>
    Center,
}

/// <summary>Keys a panel may use for shortcuts (<see cref="Ui.Pressed"/>).</summary>
public enum UiKey
{
    A,
    C,
    D,
    E,
    F,
    G,
    L,
    N,
    O,
    Q,
    R,
    S,
    V,
    W,
    X,
    Y,
    Z,
    Delete,
    Enter,
    Escape,
    Up,
    Down,
    F2,
    F5,
    F6,
    F7,
}

/// <summary>What the human did to a row of <see cref="Ui.TreeRow"/> or a <see cref="Ui.Tile"/> this frame.</summary>
public readonly record struct UiRow(bool Clicked, bool DoubleClicked, bool ContextMenu, bool Toggled)
{
    /// <summary>The red dot of <see cref="UiRowLook.Problem"/> was clicked; the row itself was not.</summary>
    public bool ProblemClicked { get; init; }

    /// <summary>Clicked or asked for its menu: the row becomes the selected one.</summary>
    public bool Picked => Clicked || ContextMenu;
}

/// <summary>How a row of <see cref="Ui.TreeRow"/> looks.</summary>
public readonly record struct UiRowLook(UiIcon Icon)
{
    /// <summary>Steps the row is indented.</summary>
    public int Depth { get; init; }

    public bool Selected { get; init; }

    /// <summary>Shows the arrow; null for a row without children.</summary>
    public bool? Open { get; init; }

    public UiTone Tone { get; init; } = UiTone.Primary;

    public UiTone IconTone { get; init; } = UiTone.Secondary;

    /// <summary>Grey text at the right end.</summary>
    public string? Note { get; init; }

    /// <summary>Colors side by side left of the note.</summary>
    public Vector4[]? Colors { get; init; }

    /// <summary>A red dot after the label with this tooltip.</summary>
    public string? Problem { get; init; }
}

/// <summary>What a transform handle changes.</summary>
public enum UiHandle
{
    Move,
    Rotate,
    Scale,
}

/// <summary>Mouse and keys over the viewport this frame; positions are in pixels from its top left corner.</summary>
public readonly record struct UiViewportInput
{
    /// <summary>The mouse is over the picture and no panel, menu or button covers it.</summary>
    public bool Hovered { get; init; }

    public Vector2 Mouse { get; init; }

    /// <summary>Top left corner of the picture in window pixels.</summary>
    public Vector2 Origin { get; init; }

    /// <summary>The left button went down on the picture.</summary>
    public bool Pressed { get; init; }

    /// <summary>The left button that went down on the picture is held.</summary>
    public bool Held { get; init; }

    /// <summary>The left button that went down on the picture was let go.</summary>
    public bool Released { get; init; }

    public bool DoubleClicked { get; init; }

    /// <summary>The right button was pressed and let go without moving: asks for the menu.</summary>
    public bool ContextMenu { get; init; }

    /// <summary>The right button is held since it went down on the picture (camera).</summary>
    public bool Looking { get; init; }

    public bool Ctrl { get; init; }

    public bool Shift { get; init; }

    public bool Alt { get; init; }

    public float Wheel { get; init; }
}
