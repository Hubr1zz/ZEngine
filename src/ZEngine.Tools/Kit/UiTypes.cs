using System.Numerics;

namespace ZEngine.Tools.Kit;

/// <summary>What a colored text, dot or notice means (one meaning, one color; the colors are theme tokens).</summary>
public enum UiTone
{
    /// <summary>Third text level: hints, metadata.</summary>
    Muted,

    /// <summary>Second text level: labels.</summary>
    Secondary,

    /// <summary>First text level: values and content.</summary>
    Primary,

    /// <summary>Selected, active, just applied.</summary>
    Accent,
    Success,

    /// <summary>Needs attention, unsaved edits included.</summary>
    Warning,
    Error,

    /// <summary>Set or confirmed by a human (<c>@tuned</c>).</summary>
    Tuned,

    /// <summary>A human-tuned value the AI has changed since; a human has to look at it.</summary>
    AiChanged,
}

/// <summary>Who set a field's value (D19), shown as the mark left of its name. Shapes differ too, not only colors.</summary>
public enum UiMark
{
    /// <summary>The field has no mark (its data carries no <c>@tuned</c>).</summary>
    None,

    /// <summary>Hollow ring: not confirmed by a human.</summary>
    Unmarked,

    /// <summary>Filled dot.</summary>
    Tuned,

    /// <summary>Filled diamond.</summary>
    AiChanged,
}

/// <summary>What the human did to a field this frame.</summary>
public struct UiEdit
{
    /// <summary>The value was changed (by the widget or by 恢复默认).</summary>
    public bool Changed { get; internal set; }

    /// <summary>恢复默认 was chosen in the context menu; the value already is the default and <see cref="Changed"/> is true too.</summary>
    public bool Reset { get; internal set; }

    /// <summary>The mark was clicked, or the menu's 标为人调过 / 取消人调标记 was chosen.</summary>
    public bool MarkToggled { get; internal set; }

    /// <summary>恢复为预制体的值 was chosen (<see cref="UiField.Overridden"/>).</summary>
    public bool Reverted { get; internal set; }

    /// <summary>应用到预制体 was chosen (<see cref="UiField.Overridden"/>).</summary>
    public bool Applied { get; internal set; }

    /// <summary><see cref="Ui.Asset"/>: the asset under the mouse in the open list, not chosen yet; else null.</summary>
    public string? Pointed { get; internal set; }
}

public enum UiButtonKind
{
    /// <summary>Ordinary action.</summary>
    Secondary,

    /// <summary>The one main action of a panel: accent fill.</summary>
    Primary,

    /// <summary>Least prominent: no background until hovered.</summary>
    Quiet,

    /// <summary>Asks for action in a warning state (restart needed).</summary>
    Attention,

    /// <summary>Cannot be undone.</summary>
    Danger,
}

/// <summary>Gap sizes, from the <c>space.*</c> tokens.</summary>
public enum UiSpace
{
    /// <summary>Between an icon and its text.</summary>
    Xs,

    /// <summary>Between items of one group.</summary>
    Sm,

    Md,

    /// <summary>Between groups.</summary>
    Lg,

    Xl,
}

public enum UiAnchor
{
    TopLeft,
    TopRight,
    BottomCenter,
    BottomRight,
    BottomLeft,
    Center,
}

/// <summary>Where a panel first appears, in points: the anchor corner of the view, the size (0 = fit the contents) and the distance from the edges.</summary>
/// <param name="Offset">Moves the panel away from its anchor (towards the middle of the view) on top of the margin.</param>
/// <param name="Pinned">Keeps position and size every frame; otherwise the human can move and resize the panel.</param>
public readonly record struct UiPlacement(UiAnchor Anchor, float Width, float Height, Vector2 Offset = default, bool Pinned = false)
{
    /// <summary>As a width or height: all the room the view has.</summary>
    public const float Full = 1e6f;
}

/// <summary>A column of <see cref="Ui.Table"/>; <paramref name="Width"/> in points, 0 takes the remaining width.</summary>
public readonly record struct UiColumn(string Title, float Width = 0f);

/// <summary>
/// Everything about a property row except its value. The kit draws the name column, the mark, the hover tooltip, the right
/// click menu (复制值, 恢复默认, 标为人调过) and the disabled and error states from it.
/// </summary>
/// <example><code>
/// var edit = ui.Number(new UiField("半径") { Tooltip = "光照到达 0 的距离", Mark = UiMark.Tuned }, ref radius, 5f, new UiRange(0f, 20f, "m"));
/// if (edit.Changed)
///     Save();
/// </code></example>
public readonly record struct UiField(string Label)
{
    /// <summary>Distinguishes rows with the same label; default: the label.</summary>
    public string? Id { get; init; }

    /// <summary>Shown when hovering the name, after the full name when that is cut off.</summary>
    public string? Tooltip { get; init; }

    public UiMark Mark { get; init; }

    /// <summary>Edited but not saved: the name turns to the warning color with a trailing *.</summary>
    public bool Edited { get; init; }

    /// <summary>The value differs from the prefab: bold name, a line at the left edge and two more menu entries.</summary>
    public bool Overridden { get; init; }

    /// <summary>Red outline and this text below the widget.</summary>
    public string? Error { get; init; }

    /// <summary>When set, the field is greyed out and the tooltip tells this reason.</summary>
    public string? DisabledReason { get; init; }

    /// <summary>Menu text of the reset entry; default 恢复默认.</summary>
    public string? ResetLabel { get; init; }
}

/// <summary>Limits and appearance of a number. With both limits the field shows a fill bar.</summary>
/// <param name="Unit">Shown after the number, e.g. <c>m</c>.</param>
/// <param name="Decimals">Shown decimals.</param>
/// <param name="Speed">Change per pixel dragged when there are no limits; 0 = 0.01.</param>
public readonly record struct UiRange(float Min, float Max, string Unit = "", int Decimals = 2, float Speed = 0f)
{
    /// <summary>No limits.</summary>
    public static UiRange Free(int decimals = 2, float speed = 0.01f, string unit = "") => new(0f, 0f, unit, decimals, speed);

    public bool Limited => Max > Min;

    internal float DragSpeed => Speed > 0f ? Speed : 0.01f;
}
