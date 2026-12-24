using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// What an <see cref="IGizmo{T}"/> draws with. Shapes are in meters in the space of the entity without its scale (position
/// and rotation apply); colors come from <see cref="Theme"/>. Outlines of things that are not selected are dashed.
/// </summary>
public sealed class GizmoContext
{
    private const int CircleSegments = 40;
    private const float Dash = 5f;

    private readonly List<(string Id, Vector2 Position, float Depth)> _icons = [];
    private Ui _ui = null!;
    private EditorCamera _camera = null!;
    private Matrix4x4 _frame;
    private string? _hovered;
    private EditorContext _editor = null!;
    private UiViewportInput _input;
    private bool _handleHovered;
    private Grip? _grip;

    /// <summary>A face of a box being dragged.</summary>
    private sealed record Grip(string Entity, string Component, int Axis, float Sign, Vector3 Size, float Scale, Matrix4x4 World, Vector3 Normal, Vector3 Point, float Start);

    internal GizmoContext()
    {
    }

    public ComposedEntity Entity { get; private set; } = null!;

    /// <summary>The entity or something above it is selected: show more than the icon.</summary>
    public bool Selected { get; private set; }

    public UiTheme Theme => _ui.Theme;

    /// <summary>
    /// How much the entity stretches along its own axes. Shapes are drawn without it; multiply the sizes of those that the
    /// engine scales with the entity.
    /// </summary>
    public Vector3 Scale { get; private set; }

    /// <summary>The scale tool (R) is chosen: the time for size handles that would be in the way otherwise.</summary>
    public bool IsScaling { get; private set; }

    /// <summary>Icons drawn this frame, for picking.</summary>
    internal List<(string Id, Vector2 Position, float Depth)> Icons => _icons;

    /// <summary>A face of <see cref="SizeHandles"/> is being dragged.</summary>
    internal bool IsDragging => _grip != null;

    /// <summary>The mouse is on one of <see cref="SizeHandles"/> or drags it, so a click there is no selection.</summary>
    internal bool IsBusy => _grip != null || _handleHovered;

    internal void BeginFrame(Ui ui, EditorContext editor, in UiViewportInput input, string? hovered, bool scaling)
    {
        IsScaling = scaling;
        _ui = ui;
        _editor = editor;
        _input = input;
        _camera = editor.Camera;
        _handleHovered = false;
        _hovered = hovered;
        _icons.Clear();
    }

    internal void EndFrame()
    {
        if (!_input.Held)
            _grip = null;
    }

    internal void Begin(ComposedEntity entity, bool selected)
    {
        Entity = entity;
        Selected = selected;
        _frame = SceneTransform.WithoutScale(entity.World);
        var world = entity.World;
        Scale = new Vector3(new Vector3(world.M11, world.M12, world.M13).Length(), new Vector3(world.M21, world.M22, world.M23).Length(), new Vector3(world.M31, world.M32, world.M33).Length());
    }

    /// <summary>An icon at the entity that can be clicked like an object; for things without a mesh.</summary>
    public void Icon(UiIcon icon, Vector4 color) => Icon(icon, color, Vector3.Zero);

    /// <summary>The icon at a point in the entity's space.</summary>
    public void Icon(UiIcon icon, Vector4 color, Vector3 point)
    {
        var place = Vector3.Transform(point, _frame);
        if (!_camera.TryProject(place, out var position))
            return;
        // Two components of one entity stand side by side.
        foreach (var (id, taken, _) in _icons)
        {
            if (id == Entity.Id && taken == position)
                position.X += _ui.Points(2f * Ui.MarkIconRadius);
        }
        _icons.Add((Entity.Id, position, Vector3.DistanceSquared(place, _camera.Position)));
        _ui.MarkIcon(icon, position, color, Selected, _hovered == Entity.Id);
    }

    public void Line(Vector3 from, Vector3 to, Vector4 color, bool? dashed = null) => WorldLine(Vector3.Transform(from, _frame), Vector3.Transform(to, _frame), color, dashed ?? !Selected);

    /// <summary>A line between points of the world.</summary>
    public void WorldLine(Vector3 from, Vector3 to, Vector4 color, bool dashed = false)
    {
        if (_camera.TryProject(from, to, out var start, out var end))
            _ui.MarkLine(start, end, color, 1.5f, dashed ? Dash : 0f);
    }

    /// <summary>The edges of a box around <paramref name="center"/>; <paramref name="size"/> is its full edge lengths.</summary>
    public void Box(Vector3 size, Vector4 color, Vector3 center = default, bool? dashed = null)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            for (var edge = 0; edge < 4; edge++)
            {
                var corner = size * -0.5f;
                if ((edge & 1) != 0)
                    corner[(axis + 1) % 3] *= -1f;
                if ((edge & 2) != 0)
                    corner[(axis + 2) % 3] *= -1f;
                var other = corner;
                other[axis] *= -1f;
                Line(center + corner, center + other, color, dashed);
            }
        }
    }

    /// <summary>The sides of a box as translucent surfaces; those that reach behind the camera are left out.</summary>
    public void BoxFaces(Vector3 size, Vector4 color)
    {
        for (var face = 0; face < 6; face++)
        {
            var axis = face / 2;
            var center = Vector3.Zero;
            center[axis] = (face & 1) == 0 ? size[axis] * 0.5f : size[axis] * -0.5f;
            var side = Vector3.Zero;
            side[(axis + 1) % 3] = size[(axis + 1) % 3] * 0.5f;
            var up = Vector3.Zero;
            up[(axis + 2) % 3] = size[(axis + 2) % 3] * 0.5f;
            if (Project(center - side - up, out var a) && Project(center + side - up, out var b) && Project(center + side + up, out var c) && Project(center - side + up, out var d))
                _ui.MarkSurface(a, b, c, d, color);
        }
    }

    private bool Project(Vector3 local, out Vector2 pixel) => _camera.TryProject(Vector3.Transform(local, _frame), out pixel);

    /// <summary>The edges of a box in the space of the world.</summary>
    internal void WorldBox(Vector3 center, Vector3 size, Vector4 color)
    {
        _frame = Matrix4x4.CreateTranslation(center);
        Box(size, color, dashed: false);
    }

    /// <summary>
    /// Handles on the six faces of a box around the entity, for the selected one: dragging a face changes the size field
    /// (full edge lengths) and leaves the opposite face where it is.
    /// </summary>
    /// <param name="scaled">The box stretches with the entity (<see cref="Scale"/>).</param>
    public void SizeHandles(string component, string field, Vector3 size, Vector4 color, bool scaled = false)
    {
        var scale = scaled ? Scale : Vector3.One;
        if (_editor.Selection.Active != Entity.Id || _editor.IsPlaying)
            return;
        if (_grip is { } grip && grip.Entity == Entity.Id && grip.Component == component)
            Drag(grip, field);
        for (var face = 0; face < 6; face++)
        {
            var axis = face / 2;
            var sign = (face & 1) == 0 ? 1f : -1f;
            var local = Vector3.Zero;
            local[axis] = sign * size[axis] * scale[axis] * 0.5f;
            var point = Vector3.Transform(local, _frame);
            if (!_camera.TryProject(point, out var pixel))
                continue;
            var hovered = _input.Hovered && Vector2.Distance(pixel, _input.Mouse) <= _ui.Points(8f);
            _handleHovered |= hovered;
            _ui.MarkCircle(pixel, hovered ? 6f : 4.5f, hovered ? Theme.Accent : color, filled: true);
            _ui.MarkAnchor(_faceAnchors[face], pixel);
            if (!hovered || !_input.Pressed || _grip != null)
                continue;
            var normal = Vector3.Normalize(point - _frame.Translation);
            if (float.IsFinite(normal.X) && scale[axis] > 0f && TryAlong(point, normal, out var start))
                _grip = new Grip(Entity.Id, component, axis, sign, size, scale[axis], Entity.World, normal, point, start);
        }
    }

    private static readonly string[] _faceAnchors = ["face.x+", "face.x-", "face.y+", "face.y-", "face.z+", "face.z-"];

    private void Drag(Grip grip, string field)
    {
        if (!TryAlong(grip.Point, grip.Normal, out var now))
            return;
        var size = grip.Size;
        size[grip.Axis] = MathF.Max(MathF.Round((size[grip.Axis] + (now - grip.Start) / grip.Scale) * 20f) / 20f, 0.05f);
        var world = grip.World;
        world.Translation += grip.Normal * (size[grip.Axis] - grip.Size[grip.Axis]) * grip.Scale * 0.5f;
        _editor.Preview("gizmo.size", $"改大小 {SceneNames.NameOf(grip.Entity)}", edit =>
        {
            edit.Set(grip.Entity, grip.Component, field, FieldText.Format(size));
            edit.SetWorld(grip.Entity, world);
        });
    }

    // How far along the axis the mouse points.
    private bool TryAlong(Vector3 point, Vector3 axis, out float distance)
    {
        var (origin, direction) = _camera.RayAt(_input.Mouse);
        var between = point - origin;
        var dot = Vector3.Dot(axis, direction);
        var divisor = 1f - dot * dot;
        distance = 0f;
        if (divisor < 1e-4f)
            return false;
        distance = (dot * Vector3.Dot(direction, between) - Vector3.Dot(axis, between)) / divisor;
        return true;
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
            // Every other piece: dashing each short piece again would fill the gaps.
            if (Selected || (i & 1) == 0)
                Line(last, next, color, dashed: false);
            last = next;
        }
    }

    /// <summary>Three circles of a sphere.</summary>
    public void Sphere(float radius, Vector4 color, Vector3 center = default)
    {
        Circle(center, Vector3.UnitX, radius, color);
        Circle(center, Vector3.UnitY, radius, color);
        Circle(center, Vector3.UnitZ, radius, color);
    }

    /// <summary>A cone along the entity's forward (-Z) with a half angle in degrees.</summary>
    public void Cone(float length, float halfAngle, Vector4 color)
    {
        var radius = MathF.Tan(Math.Clamp(halfAngle, 0f, 85f) * MathF.PI / 180f) * length;
        var end = new Vector3(0f, 0f, -length);
        Circle(end, Vector3.UnitZ, radius, color);
        Line(Vector3.Zero, end + new Vector3(radius, 0f, 0f), color);
        Line(Vector3.Zero, end - new Vector3(radius, 0f, 0f), color);
        Line(Vector3.Zero, end + new Vector3(0f, radius, 0f), color);
        Line(Vector3.Zero, end - new Vector3(0f, radius, 0f), color);
    }

    /// <summary>An arrow from the entity.</summary>
    public void Arrow(Vector3 to, Vector4 color)
    {
        var length = to.Length();
        if (length < 1e-4f)
            return;
        var direction = to / length;
        var side = Vector3.Normalize(Vector3.Cross(direction, MathF.Abs(direction.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var head = MathF.Min(length * 0.25f, 0.3f);
        Line(Vector3.Zero, to, color, dashed: false);
        Line(to, to - direction * head + side * head * 0.5f, color, dashed: false);
        Line(to, to - direction * head - side * head * 0.5f, color, dashed: false);
    }

    /// <summary>A short text next to the entity.</summary>
    public void Label(UiText text) => Label(text, Vector3.Zero);

    /// <summary>A short text at a point in the entity's space.</summary>
    public void Label(UiText text, Vector3 point, UiTone tone = UiTone.Primary)
    {
        if (Project(point, out var position))
            _ui.MarkText(position + new Vector2(_ui.Points(Ui.MarkIconRadius + 4f), -_ui.Points(8f)), text, tone);
    }
}
