using System.Numerics;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// Something drawn over the viewport that belongs to no component: the state of the running game, a measurement. Listed
/// in the 窗口 menu, where it is switched on and off; <see cref="Draw"/> runs every frame while it is on, also during
/// play. Mark the class with <see cref="OverlayAttribute"/>.
/// </summary>
/// <example><code>
/// [Overlay("focus", "焦点")]
/// public sealed class FocusOverlay : EditorOverlay
/// {
///     public override void Draw(EditorContext editor, OverlayContext overlay)
///     {
///         if (editor.Play?.Focus is { } focus)
///             overlay.Circle(focus, Vector3.UnitY, 1f, overlay.Theme.Accent);
///     }
/// }
/// </code></example>
public abstract class EditorOverlay
{
    public abstract void Draw(EditorContext editor, OverlayContext overlay);
}

/// <summary>Id (for the saved choice) and title of an <see cref="EditorOverlay"/>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class OverlayAttribute(string id, string title) : Attribute
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    /// <summary>Shown from the start, not only after choosing it in the 窗口 menu.</summary>
    public bool Open { get; set; }
}

/// <summary>What an <see cref="EditorOverlay"/> draws with. Everything is in meters in the space of the world; colors come from <see cref="Theme"/>.</summary>
public sealed class OverlayContext
{
    private const int CircleSegments = 64;
    private const float Dash = 5f;

    private Ui _ui = null!;
    private EditorCamera _camera = null!;

    internal OverlayContext()
    {
    }

    public UiTheme Theme => _ui.Theme;

    internal void BeginFrame(Ui ui, EditorCamera camera)
    {
        _ui = ui;
        _camera = camera;
    }

    public void Line(Vector3 from, Vector3 to, Vector4 color, bool dashed = false)
    {
        if (_camera.TryProject(from, to, out var start, out var end))
            _ui.MarkLine(start, end, color, 1.5f, dashed ? Dash : 0f);
    }

    /// <summary>A circle around <paramref name="center"/> across <paramref name="normal"/>.</summary>
    public void Circle(Vector3 center, Vector3 normal, float radius, Vector4 color)
    {
        if (radius <= 0f || normal == Vector3.Zero)
            return;
        normal = Vector3.Normalize(normal);
        var side = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var up = Vector3.Cross(normal, side);
        var last = center + side * radius;
        for (var i = 1; i <= CircleSegments; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / CircleSegments);
            var next = center + (side * cos + up * sin) * radius;
            Line(last, next, color);
            last = next;
        }
    }

    /// <summary>A dot of <paramref name="radius"/> points at a place of the world; nothing when it is behind the camera.</summary>
    public void Dot(Vector3 point, Vector4 color, float radius = 4f, bool filled = true)
    {
        if (_camera.TryProject(point, out var pixel))
            _ui.MarkCircle(pixel, radius, color, filled);
    }

    /// <summary>A short text beside a place of the world.</summary>
    public void Label(Vector3 point, UiText text, UiTone tone = UiTone.Primary)
    {
        if (_camera.TryProject(point, out var pixel))
            _ui.MarkText(pixel + new Vector2(_ui.Points(8f), -_ui.Points(8f)), text, tone);
    }
}
