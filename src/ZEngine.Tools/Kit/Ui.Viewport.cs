using System.Numerics;
using Hexa.NET.ImGui;
#if DEBUG
using Hexa.NET.ImGuizmo;
#endif

namespace ZEngine.Tools.Kit;

/// <summary>The picture inside a panel, and the marks, icons and handles drawn over it. Positions are in pixels from its top left corner, sizes in points.</summary>
public sealed unsafe partial class Ui
{
    private bool _viewportPressed;
    private bool _looking;
    private float _lookMoved;
    private Vector2 _viewportMin;
    private Vector2 _viewportSize;
    private uint _pictureId;

    /// <summary>The mouse is over the picture or moves its camera; it then belongs to the host, not to the panels.</summary>
    internal bool ViewportHasMouse { get; private set; }

    /// <summary>The viewport's panel was used last, so keys belong to it.</summary>
    internal bool ViewportHasKeys { get; private set; }

    /// <summary>Size in pixels of the room for a picture in the panel being drawn.</summary>
    public Vector2 ViewportRoom => Vector2.Max(ImGui.GetContentRegionAvail(), Vector2.One);

    /// <summary>Fills the rest of the panel with a picture and reports what the mouse does on it. Widgets drawn afterwards in a <see cref="ViewportCorner"/> lie over it.</summary>
    public UiViewportInput Viewport(UiImage image)
    {
        var size = ViewportRoom;
        var min = ImGui.GetCursorScreenPos();
        _viewportMin = min;
        _viewportSize = size;
        ImGui.SetNextItemAllowOverlap();
        ImGui.InvisibleButton("##picture"u8, size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        _pictureId = ImGui.GetItemID();
        ImGui.GetWindowDrawList().AddImage(image.Texture, min, min + size);
        var io = ImGui.GetIO();
        var hovered = ImGui.IsItemHovered();
        var pressed = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        _viewportPressed |= pressed;
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            _looking = true;
            _lookMoved = 0f;
            ImGui.SetWindowFocus();
        }
        if (_looking)
            _lookMoved += io.MouseDelta.Length();
        var down = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        var lookEnded = _looking && !ImGui.IsMouseDown(ImGuiMouseButton.Right);
        var input = new UiViewportInput
        {
            Hovered = hovered,
            Mouse = io.MousePos - min,
            Origin = min,
            Pressed = pressed,
            Held = _viewportPressed && down,
            Released = _viewportPressed && !down,
            DoubleClicked = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left),
            ContextMenu = lookEnded && _lookMoved < Points(4f),
            Looking = _looking && !lookEnded,
            Ctrl = io.KeyCtrl,
            Shift = io.KeyShift,
            Alt = io.KeyAlt,
            Wheel = hovered ? io.MouseWheel : 0f,
        };
        _looking &= !lookEnded;
        _viewportPressed &= down;
        ViewportHasMouse = hovered || _looking;
        ViewportHasKeys = PanelFocused;
        return input;
    }

    /// <summary>Adds camera movement the host read while the mouse was hidden, which tells a look from a click.</summary>
    internal void AddLook(float pixels) => _lookMoved += pixels;

    /// <summary>A strip of widgets over the picture, at its top left or (with <paramref name="width"/> of the contents in pixels) its top right corner.</summary>
    public UiScope ViewportCorner(string id, float width = 0f)
    {
        var margin = Gap(UiSpace.Sm);
        var padding = Gap(UiSpace.Xs);
        var position = _viewportMin + new Vector2(margin);
        if (width > 0f)
            position.X = _viewportMin.X + _viewportSize.X - margin - width - 2f * padding;
        ImGui.SetCursorScreenPos(position);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(padding));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Window with { W = Theme.OverlayOpacity });
        UiText name = id;
        var visible = ImGui.BeginChild(name.Pointer, Vector2.Zero, ImGuiChildFlags.AutoResizeX | ImGuiChildFlags.AutoResizeY | ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        return new UiScope(this, UiScope.Kind.Child, visible);
    }

    // ---- marks over the picture --------------------------------------------------------------------------------

    /// <summary>Limits the marks that follow to the picture; end with <see cref="EndMarks"/>.</summary>
    public void BeginMarks() => ImGui.GetWindowDrawList().PushClipRect(_viewportMin, _viewportMin + _viewportSize, true);

    public void EndMarks() => ImGui.GetWindowDrawList().PopClipRect();

    /// <summary>A line; <paramref name="dash"/> is the length of its dashes (0 = solid).</summary>
    public void MarkLine(Vector2 from, Vector2 to, Vector4 color, float width = 1.5f, float dash = 0f)
    {
        var list = ImGui.GetWindowDrawList();
        var line = ThemeStyle.Line(width, Scale);
        var packed = Color(color);
        from += _viewportMin;
        to += _viewportMin;
        var length = Vector2.Distance(from, to);
        if (dash <= 0f || length < 1f)
        {
            list.AddLine(from, to, packed, line);
            return;
        }
        // A long line (its end may lie far outside the picture) gets longer dashes instead of thousands of them.
        var step = MathF.Max(Points(dash), length / 200f);
        var direction = (to - from) / length;
        for (var at = 0f; at < length; at += step * 2f)
            list.AddLine(from + direction * at, from + direction * MathF.Min(at + step, length), packed, line);
    }

    /// <summary>A filled surface with four corners in order, such as a side of a box.</summary>
    public void MarkSurface(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector4 color) => ImGui.GetWindowDrawList().AddQuadFilled(a + _viewportMin, b + _viewportMin, c + _viewportMin, d + _viewportMin, Color(color));

    /// <summary>A filled four-sided face whose color runs from the edge a–b to the edge d–c.</summary>
    public void MarkGradient(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector4 from, Vector4 to)
    {
        // One mesh of its own: neighboring faces of MarkSurface would show their smoothed edges as lines.
        var list = ImGui.GetWindowDrawList();
        var white = ImGui.GetFontTexUvWhitePixel();
        list.PrimReserve(6, 4);
        var first = (ushort)list.VtxCurrentIdx;
        list.PrimWriteIdx(first);
        list.PrimWriteIdx((ushort)(first + 1));
        list.PrimWriteIdx((ushort)(first + 2));
        list.PrimWriteIdx(first);
        list.PrimWriteIdx((ushort)(first + 2));
        list.PrimWriteIdx((ushort)(first + 3));
        list.PrimWriteVtx(a + _viewportMin, white, Color(from));
        list.PrimWriteVtx(b + _viewportMin, white, Color(from));
        list.PrimWriteVtx(c + _viewportMin, white, Color(to));
        list.PrimWriteVtx(d + _viewportMin, white, Color(to));
    }

    public void MarkCircle(Vector2 center, float radius, Vector4 color, bool filled = false, float width = 1.5f)
    {
        var list = ImGui.GetWindowDrawList();
        if (filled)
            list.AddCircleFilled(center + _viewportMin, Points(radius), Color(color));
        else
            list.AddCircle(center + _viewportMin, Points(radius), Color(color), 0, ThemeStyle.Line(width, Scale));
    }

    /// <summary>The frame of a selection being dragged open.</summary>
    public void MarkRectangle(Vector2 from, Vector2 to)
    {
        var list = ImGui.GetWindowDrawList();
        var min = Vector2.Min(from, to) + _viewportMin;
        var max = Vector2.Max(from, to) + _viewportMin;
        list.AddRectFilled(min, max, Color(Theme.Accent with { W = 0.12f }));
        list.AddRect(min, max, Color(Theme.Accent), 0f, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
    }

    /// <summary>A frame around the whole picture (the game runs).</summary>
    public void MarkBorder(Vector4 color, float width)
    {
        var line = ThemeStyle.Line(width, Scale);
        var inset = new Vector2(line * 0.5f);
        ImGui.GetWindowDrawList().AddRect(_viewportMin + inset, _viewportMin + _viewportSize - inset, Color(color), 0f, ImDrawFlags.None, line);
    }

    /// <summary>An icon on a dark disc, for things without a shape of their own (lights, sounds).</summary>
    public void MarkIcon(UiIcon icon, Vector2 center, Vector4 color, bool selected, bool hovered = false)
    {
        var list = ImGui.GetWindowDrawList();
        center += _viewportMin;
        var radius = Points(MarkIconRadius);
        list.AddCircleFilled(center, radius, Color(Theme.Sunken with { W = hovered || selected ? 0.95f : 0.7f }));
        if (selected || hovered)
            list.AddCircle(center, radius, Color(selected ? Theme.Accent : Theme.TextSecondary), 0, ThemeStyle.Line(Theme.FocusWidth, Scale));
        DrawIcon(icon, center, 13f, Color(color));
    }

    /// <summary>Radius of a <see cref="MarkIcon"/> in points.</summary>
    public const float MarkIconRadius = 12f;

    /// <summary>A short text on a dark strip.</summary>
    public void MarkText(Vector2 position, UiText text, UiTone tone = UiTone.Primary)
    {
        var padding = new Vector2(Gap(UiSpace.Xs), Gap(UiSpace.Xs) * 0.5f);
        var min = position + _viewportMin;
        ImGui.GetWindowDrawList().AddRectFilled(min, min + Measure(text) + 2f * padding, Color(Theme.Sunken with { W = 0.8f }), ImGui.GetStyle().FrameRounding);
        DrawText(min + padding, Color(Theme.Tone(tone)), text);
    }

    /// <summary>Names a place on the picture for UI scripts, like <see cref="Anchor"/>.</summary>
    public void MarkAnchor(string name, Vector2 position) => _anchors[name] = (position + _viewportMin, _frame);

#if DEBUG
    private int _handleFrame = -1;

    /// <summary>
    /// Handles to move, turn or scale <paramref name="matrix"/> (<c>Hexa.NET.ImGuizmo</c>); returns true while they change it.
    /// </summary>
    /// <param name="snap">Step in meters, degrees or scale factor; 0 = free.</param>
    /// <param name="enabled">False draws them without taking clicks: something else under the mouse does.</param>
    /// <param name="busy">The mouse is on the handles or drags them, so a click there is no selection.</param>
    internal bool TransformHandle(in Matrix4x4 view, in Matrix4x4 projection, ref Matrix4x4 matrix, UiHandle handle, bool world, float snap, bool enabled, out bool busy, out bool dragging)
    {
        if (_handleFrame != _frame)
        {
            _handleFrame = _frame;
            ImGuizmo.SetImGuiContext(ImGui.GetCurrentContext());
            StyleHandles();
            ImGuizmo.BeginFrame();
        }
        ImGuizmo.SetOrthographic(false);
        // The arrows keep pointing along the positive axes, whatever side the camera is on.
        ImGuizmo.AllowAxisFlip(false);
        ImGuizmo.SetDrawlist(ImGui.GetWindowDrawList());
        ImGuizmo.SetRect(_viewportMin.X, _viewportMin.Y, _viewportSize.X, _viewportSize.Y);
        ImGuizmo.SetGizmoSizeClipSpace(Math.Clamp(Points(90f) / _viewportSize.X * 2f, 0.05f, 0.4f));
        var operation = handle switch
        {
            UiHandle.Move => ImGuizmoOperation.Translate,
            UiHandle.Rotate => ImGuizmoOperation.Rotate,
            _ => ImGuizmoOperation.Scale,
        };
        var viewMatrix = view;
        var projectionMatrix = projection;
        var model = matrix;
        var steps = stackalloc float[3] { snap, snap, snap };
        var mode = world && handle != UiHandle.Scale ? ImGuizmoMode.World : ImGuizmoMode.Local;
        // ImGuizmo takes no click while any widget is hovered or pressed; below the handles that widget is the picture itself.
        var context = ImGui.GetCurrentContext();
        var (hoveredId, hoveredBefore, activeId) = (context.HoveredId, context.HoveredIdPreviousFrame, context.ActiveId);
        if (enabled && hoveredId == _pictureId)
            context.HoveredId = context.HoveredIdPreviousFrame = 0;
        if (enabled && activeId == _pictureId)
            context.ActiveId = 0;
        var changed = ImGuizmo.Manipulate((float*)&viewMatrix, (float*)&projectionMatrix, operation, mode, (float*)&model, null, snap > 0f ? steps : null, null, null);
        (context.HoveredId, context.HoveredIdPreviousFrame, context.ActiveId) = (hoveredId, hoveredBefore, activeId);
        dragging = ImGuizmo.IsUsing();
        busy = dragging || ImGuizmo.IsOver();
        if (changed)
            matrix = model;
        return changed;
    }

    /// <summary>ImGuizmo frees its memory through ImGui when the process ends; it must not look at a context that is gone by then.</summary>
    internal void ForgetHandles()
    {
        if (_handleFrame >= 0)
            ImGuizmo.SetImGuiContext(default);
    }

    private void StyleHandles()
    {
        var style = ImGuizmo.GetStyle();
        style.TranslationLineThickness = Points(3f);
        style.TranslationLineArrowSize = Points(6f);
        style.RotationLineThickness = Points(2.5f);
        style.RotationOuterLineThickness = Points(2f);
        style.ScaleLineThickness = Points(3f);
        style.ScaleLineCircleSize = Points(6f);
        style.CenterCircleSize = Points(5f);
        SetHandleColor(style, ImGuizmoColor.DirectionX, Theme.AxisX);
        SetHandleColor(style, ImGuizmoColor.DirectionY, Theme.AxisY);
        SetHandleColor(style, ImGuizmoColor.DirectionZ, Theme.AxisZ);
        SetHandleColor(style, ImGuizmoColor.PlaneX, Theme.AxisX with { W = 0.4f });
        SetHandleColor(style, ImGuizmoColor.PlaneY, Theme.AxisY with { W = 0.4f });
        SetHandleColor(style, ImGuizmoColor.PlaneZ, Theme.AxisZ with { W = 0.4f });
        SetHandleColor(style, ImGuizmoColor.Selection, Theme.Accent);
        SetHandleColor(style, ImGuizmoColor.Text, Theme.TextPrimary);
        SetHandleColor(style, ImGuizmoColor.TextShadow, Theme.Sunken);
    }

    private static void SetHandleColor(StylePtr style, ImGuizmoColor part, Vector4 color) => style.Colors[(int)part] = color;
#endif
}
