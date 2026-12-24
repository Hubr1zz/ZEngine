using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Which part of a <see cref="Ui.Picture"/> is seen; owned by the panel. The default shows all of it.</summary>
public struct UiPictureView
{
    /// <summary>Screen pixels per picture pixel chosen with the wheel; 0 = as large as the room allows, at most 1.</summary>
    public float Zoom;

    /// <summary>The picture's pixel in the middle of the room while <see cref="Zoom"/> is set.</summary>
    internal Vector2 Center;

    /// <summary>Screen pixels per picture pixel of the last frame; multiply positions of marks with it.</summary>
    public float Shown { get; internal set; }
}

/// <summary>A picture inside a panel that is looked at and clicked on, without a camera.</summary>
public sealed unsafe partial class Ui
{
    private const float MostZoom = 4f;

    private uint _pictureHeld;
    private (Vector2 Start, Vector2 Size) _pictureRoom;

    /// <summary>
    /// Shows a picture in the middle of the room left in the panel, made smaller when it does not fit. The wheel zooms, the
    /// right button moves it. Until another picture is drawn, marks (<see cref="MarkLine"/>, <see cref="MarkFrame"/> ...) count from its top left corner.
    /// </summary>
    /// <param name="size">Size of the picture in its own pixels.</param>
    /// <param name="wheelZooms">False when the wheel belongs to what the picture shows.</param>
    /// <returns>The mouse in the picture's own pixels.</returns>
    public UiViewportInput Picture(UiText id, UiImage image, Vector2 size, ref UiPictureView view, bool wheelZooms = true)
    {
        var room = ViewportRoom;
        var start = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id.Pointer, room, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var item = ImGui.GetItemID();
        var io = ImGui.GetIO();
        var fit = MathF.Min(MathF.Min(room.X / size.X, room.Y / size.Y), 1f);
        var over = ImGui.IsItemHovered();
        if (over && wheelZooms && io.MouseWheel != 0f)
            Zoom(ref view, io.MousePos - start - room * 0.5f, size, fit, io.MouseWheel);
        if (view.Zoom > 0f && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Right, 0f))
            view.Center = Vector2.Clamp(view.Center - io.MouseDelta / view.Zoom, Vector2.Zero, size);
        var zoom = view.Zoom > 0f ? view.Zoom : fit;
        view.Shown = zoom;
        var shown = Vector2.Max(Vector2.Round(size * zoom), Vector2.One);
        var min = start + Vector2.Round(view.Zoom > 0f ? room * 0.5f - view.Center * zoom : (room - shown) * 0.5f);
        _viewportMin = min;
        _viewportSize = shown;
        _pictureRoom = (start, room);
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(start, start + room, Color(Theme.Sunken));
        list.PushClipRect(start, start + room, true);
        list.AddImage(image.Texture, min, min + shown);
        list.PopClipRect();
        var mouse = (io.MousePos - min) / zoom;
        var hovered = over && mouse.X >= 0f && mouse.Y >= 0f && mouse.X < size.X && mouse.Y < size.Y;
        var pressed = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        if (pressed)
            _pictureHeld = item;
        var held = _pictureHeld == item;
        var down = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        if (held && !down)
            _pictureHeld = 0;
        return new UiViewportInput
        {
            Hovered = hovered,
            Mouse = mouse,
            Pressed = pressed,
            Held = held && down,
            Released = held && !down,
            DoubleClicked = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left),
            Ctrl = io.KeyCtrl,
            Shift = io.KeyShift,
            Alt = io.KeyAlt,
            Wheel = hovered ? io.MouseWheel : 0f,
        };
    }

    /// <summary>Ends with <see cref="EndMarks"/>; like <see cref="BeginMarks"/>, but for a zoomed <see cref="Picture"/>: nothing is drawn over the rest of the panel.</summary>
    public void BeginPictureMarks() => ImGui.GetWindowDrawList().PushClipRect(_pictureRoom.Start, _pictureRoom.Start + _pictureRoom.Size, true);

    // Keeps the pixel under the mouse where it is.
    private static void Zoom(ref UiPictureView view, Vector2 mouse, Vector2 size, float fit, float wheel)
    {
        var old = view.Zoom > 0f ? view.Zoom : fit;
        var center = view.Zoom > 0f ? view.Center : size * 0.5f;
        var zoom = Math.Clamp(old * MathF.Pow(1.2f, wheel), fit, MostZoom);
        view.Center = Vector2.Clamp(center + mouse / old - mouse / zoom, Vector2.Zero, size);
        view.Zoom = zoom <= fit ? 0f : zoom;
    }

    /// <summary>A thin frame over the picture around something, without the fill of <see cref="MarkRectangle"/>.</summary>
    public void MarkFrame(Vector2 from, Vector2 to, Vector4 color, float width = 1f) => ImGui.GetWindowDrawList().AddRect(from + _viewportMin, to + _viewportMin, Color(color), 0f, ImDrawFlags.None, ThemeStyle.Line(width, Scale));
}
