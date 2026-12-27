using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Tree rows, tiles, check boxes, paths, right click menus, and dragging things between panels.</summary>
public sealed unsafe partial class Ui
{
    private const float TilePoints = 92f;
    private const string DragKind = "zengine.item";

    private static readonly string[] _crumbAnchors = ["crumbs.0", "crumbs.1", "crumbs.2", "crumbs.3"];

    private string _dragged = "";
    private string _draggedKind = "";
    private bool _tileRow;

    /// <summary>One row of a tree or list over the full width. The arrow only reports <see cref="UiRow.Toggled"/>; the caller keeps what is open.</summary>
    public UiRow TreeRow(UiText id, UiText label, in UiRowLook look)
    {
        var height = ImGui.GetFrameHeight();
        var size = new Vector2(MathF.Max(AvailableWidth, 1f), height);
        var min = ImGui.GetCursorScreenPos();
        var left = Gap(UiSpace.Xs) + look.Depth * Points(14f);
        var arrow = Points(16f);
        var mouse = ImGui.GetMousePos().X - min.X;
        var overArrow = look.Open != null && mouse >= left && mouse < left + arrow;
        ImGui.PushID(id.Pointer);
        var clicked = ImGui.InvisibleButton("##row"u8, size, ImGuiButtonFlags.MouseButtonLeft);
        ImGui.PopID();
        var hovered = ImGui.IsItemHovered();
        if (!ImGui.IsItemVisible())
            return default;
        var list = ImGui.GetWindowDrawList();
        var radius = ImGui.GetStyle().FrameRounding;
        if (look.Selected)
            list.AddRectFilled(min, min + size, Color(Theme.Accent with { W = 0.28f }), radius);
        else if (hovered)
            list.AddRectFilled(min, min + size, Color(Theme.TextPrimary with { W = 0.07f }), radius);
        if (look.Open is { } open)
            DrawIcon(open ? UiIcon.Collapse : UiIcon.Expand, min + new Vector2(left + arrow * 0.5f, height * 0.5f), 9f, Color(overArrow && hovered ? Theme.TextPrimary : Theme.TextSecondary));
        left += arrow;
        if (look.Icon != UiIcon.None)
        {
            DrawIcon(look.Icon, min + new Vector2(left + Points(IconPoints) * 0.5f, height * 0.5f), IconPoints, Color(Theme.Tone(look.IconTone)));
            left += Points(IconPoints) + Gap(UiSpace.Xs) * 1.5f;
        }
        var text = ImGui.GetStyle().FramePadding.Y;
        var right = Gap(UiSpace.Xs);
        if (look.Note != null)
        {
            UiText note = look.Note;
            var width = Measure(note).X;
            DrawText(min + new Vector2(size.X - width - right, text), Color(Theme.TextMuted), note);
            right += width + Gap(UiSpace.Sm);
        }
        if (look.Colors is { Length: > 0 } colors)
        {
            var end = min + new Vector2(size.X - right, height);
            DrawColors(end - new Vector2(Points(ColorsPoints), height), end, colors);
            right += Points(ColorsPoints) + Gap(UiSpace.Sm);
        }
        var overDot = false;
        var labelWidth = Measure(label).X;
        if (look.Problem != null)
        {
            var place = min + new Vector2(MathF.Min(left + labelWidth, size.X - right - Points(14f)) + Points(9f), height * 0.5f);
            ImGui.GetWindowDrawList().AddCircleFilled(place, Points(4f), Color(Theme.Error));
            overDot = hovered && Vector2.Distance(ImGui.GetMousePos(), place) < Points(8f);
            right += Points(14f);
            if (overDot)
                Tooltip(look.Problem);
        }
        if (DrawClipped(min + new Vector2(left, text), size.X - left - right, label, labelWidth, Color(Theme.Tone(look.Tone)), false) && !overDot)
            Tooltip(label);
        var doubled = hovered && !overArrow && !overDot && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        return new UiRow(clicked && !overArrow && !overDot, doubled, hovered && ImGui.IsMouseReleased(ImGuiMouseButton.Right), clicked && overArrow) { ProblemClicked = clicked && overDot };
    }

    private const float ColorsPoints = 44f;

    /// <summary>A strip of colors side by side, a little lower than the row it is in.</summary>
    private void DrawColors(Vector2 min, Vector2 max, Vector4[] colors)
    {
        var inset = MathF.Round((max.Y - min.Y) * 0.25f);
        min.Y += inset;
        max.Y -= inset;
        var list = ImGui.GetWindowDrawList();
        for (var i = 0; i < colors.Length; i++)
        {
            var from = MathF.Round(float.Lerp(min.X, max.X, i / (float)colors.Length));
            var to = MathF.Round(float.Lerp(min.X, max.X, (i + 1) / (float)colors.Length));
            list.AddRectFilled(min with { X = from }, max with { X = to }, Color(colors[i]));
        }
        list.AddRect(min, max, Color(Theme.Border), 0f, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
    }

    /// <summary>The empty area below the last row; true when it was clicked. Takes drops like a row.</summary>
    public bool RestOfPanel(UiText id) => ImGui.InvisibleButton(id.Pointer, Vector2.Max(ImGui.GetContentRegionAvail(), new Vector2(1f, ImGui.GetFrameHeight())));

    /// <summary>The widget drawn last was right clicked: show its <see cref="ContextMenu"/>.</summary>
    public bool RightClicked => ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right);

    /// <summary>A part of the panel beside others, as high as the panel; width 0 takes the rest.</summary>
    public UiScope Side(UiText id, float widthPoints) => new(this, UiScope.Kind.Child, ImGui.BeginChild(id.Pointer, new Vector2(Points(widthPoints), 0f)));

    /// <summary>Scrolls the list so that the row drawn last is in view.</summary>
    public void ScrollToHere() => ImGui.SetScrollHereY(0.5f);

    /// <summary>Starts a new grid of <see cref="Tile"/>s.</summary>
    public void BeginTiles() => _tileRow = false;

    /// <summary>A tile of a grid: icon or picture above its name. Tiles wrap to the next row by themselves.</summary>
    /// <param name="picture">Filled into the face, which is 0.6 times as high as wide.</param>
    public UiRow Tile(UiText id, UiText label, UiIcon icon, bool selected = false, UiImage? picture = null, UiTone iconTone = UiTone.Secondary, float widthPoints = TilePoints)
    {
        var style = ImGui.GetStyle();
        var size = new Vector2(Points(widthPoints), Points(widthPoints * 0.6f) + ImGui.GetTextLineHeight() + Gap(UiSpace.Xs));
        if (_tileRow)
        {
            ImGui.SameLine();
            if (ImGui.GetContentRegionAvail().X < size.X)
                ImGui.NewLine();
        }
        _tileRow = true;
        var min = ImGui.GetCursorScreenPos();
        ImGui.PushID(id.Pointer);
        var clicked = ImGui.InvisibleButton("##tile"u8, size, ImGuiButtonFlags.MouseButtonLeft);
        ImGui.PopID();
        if (!ImGui.IsItemVisible())
            return default;
        var hovered = ImGui.IsItemHovered();
        var list = ImGui.GetWindowDrawList();
        var face = min + size with { Y = Points(widthPoints * 0.6f) };
        list.AddRectFilled(min, face, Color(ThemeStyle.Mix(Theme.Raised, Theme.TextPrimary, hovered ? 0.08f : 0f)), style.FrameRounding);
        if (picture is { } image)
            list.AddImageRounded(image.Texture, min, face, Vector2.Zero, Vector2.One, Color(Vector4.One), style.FrameRounding);
        else
            DrawIcon(icon, (min + face) * 0.5f, 22f, Color(Theme.Tone(iconTone)));
        if (selected)
            list.AddRect(min, face, Color(Theme.Accent), style.FrameRounding, ImDrawFlags.None, ThemeStyle.Line(Theme.FocusWidth, Scale));
        var width = Measure(label).X;
        var start = new Vector2(min.X + MathF.Max(MathF.Round((size.X - width) * 0.5f), 0f), face.Y + Gap(UiSpace.Xs));
        if (DrawClipped(start, size.X, label, width, Color(selected ? Theme.TextPrimary : Theme.TextSecondary), true))
            Tooltip(label);
        return new UiRow(clicked, hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left), hovered && ImGui.IsMouseReleased(ImGuiMouseButton.Right), false);
    }

    /// <summary>A check box with its text; returns true when it was clicked.</summary>
    public bool Check(UiText label, ref bool value)
    {
        var changed = ImGui.Checkbox(label.Pointer, ref value);
        var min = ImGui.GetItemRectMin();
        FieldFrame(min, min + new Vector2(ImGui.GetFrameHeight()), ImGui.IsItemHovered(), false);
        return changed;
    }

    /// <summary>The way into nested documents; all but the last are buttons. Returns the index clicked, or -1.</summary>
    public int Breadcrumbs(IReadOnlyList<string> parts)
    {
        var clicked = -1;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                SameRow(UiSpace.Xs);
                AlignToFields();
                Icon(UiIcon.Expand, UiTone.Muted);
                SameRow(UiSpace.Xs);
            }
            if (i == parts.Count - 1)
            {
                AlignToFields();
                Text(parts[i], UiTone.Accent);
            }
            else if (Button(parts[i], UiButtonKind.Quiet))
                clicked = i;
            if (i < _crumbAnchors.Length)
                Anchor(_crumbAnchors[i]);
        }
        return clicked;
    }

    // ---- menus -----------------------------------------------------------------------------------------------

    /// <summary>A menu at the mouse. Pass true for <paramref name="show"/> in the frame it is asked for; draw <see cref="MenuItem"/>s while the result is visible.</summary>
    public UiScope ContextMenu(UiText id, bool show)
    {
        if (show)
            ImGui.OpenPopup(id.Pointer);
        return new UiScope(this, UiScope.Kind.Popup, BeginMenuPopup(id));
    }

    /// <summary>A menu entry that opens further entries beside it.</summary>
    public UiScope SubMenu(UiText label, bool enabled = true) => new(this, UiScope.Kind.Menu, ImGui.BeginMenu(label.Pointer, enabled));

    // ---- dragging --------------------------------------------------------------------------------------------

    /// <summary>Lets the widget drawn last be dragged; <paramref name="value"/> arrives at a <see cref="DropTarget"/> of the same kind.</summary>
    public bool DragSource(string kind, string value, UiIcon icon, UiText label)
    {
        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.SourceAllowNullId))
            return false;
        _dragged = value;
        _draggedKind = kind;
        UiText type = DragKind;
        byte none = 0;
        ImGui.SetDragDropPayload(type.Pointer, &none, 1);
        Icon(icon, UiTone.Accent);
        SameRow(UiSpace.Xs);
        Text(label);
        ImGui.EndDragDropSource();
        return true;
    }

    /// <summary>What is being dragged with <see cref="DragSource"/> of this kind, or null.</summary>
    public string? Dragged(string kind) => kind == _draggedKind && ImGuiP.IsDragDropActive() ? _dragged : null;

    /// <summary>Takes a drag of <paramref name="kind"/> on the widget drawn last; true in the frame it is let go there.</summary>
    /// <param name="hovering">The drag is over the widget now.</param>
    /// <param name="outline">Frames the widget while the drag is over it.</param>
    public bool DropTarget(string kind, out string value, out bool hovering, bool outline = true)
    {
        value = "";
        hovering = false;
        if (_draggedKind != kind || !ImGui.BeginDragDropTarget())
            return false;
        UiText type = DragKind;
        var payload = ImGui.AcceptDragDropPayload(type.Pointer, ImGuiDragDropFlags.AcceptBeforeDelivery | (outline ? 0 : ImGuiDragDropFlags.AcceptNoDrawDefaultRect));
        hovering = payload.Handle != null;
        var dropped = hovering && payload.IsDelivery();
        if (hovering)
            value = _dragged;
        ImGui.EndDragDropTarget();
        return dropped;
    }
}
