using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>The curve field: a small preview in the row that opens a larger editor.</summary>
public sealed unsafe partial class Ui
{
    private int _curvePoint = -1;

    /// <summary>
    /// A curve over 0..1 with values 0..1, given as control points sorted by x and joined by straight lines
    /// (<see cref="UiCurve.Evaluate"/>). Clicking opens the editor: drag a point, double click to add one, right click
    /// a point to remove it. The list is changed in place.
    /// </summary>
    public UiEdit Curve(in UiField field, List<Vector2> points, IReadOnlyList<Vector2>? defaultPoints = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        var size = new Vector2(ImGui.CalcItemWidth(), MathF.Round(ImGui.GetFrameHeight() * 1.6f));
        if (ImGui.InvisibleButton("##value"u8, size))
            ImGui.OpenPopup("##curve"u8);
        var min = ImGui.GetItemRectMin();
        DrawCurve(points, min, min + size, false);
        FieldFrame(min, min + size, ImGui.IsItemHovered(), ImGui.IsItemActive());
        Tooltip("点击编辑曲线");
        if (BeginPopup("##curve"))
        {
            edit.Changed = EditCurve(points);
            ImGui.EndPopup();
        }
        UiText text = new(0, 0);
        foreach (var point in points)
        {
            text.AppendFormatted(point.X, "0.000");
            text.AppendLiteral(" ");
            text.AppendFormatted(point.Y, "0.000");
            text.AppendLiteral("  ");
        }
        if (!EndField(field, text, defaultPoints != null && !UiCurve.Same(points, defaultPoints), ref edit))
            return edit;
        points.Clear();
        points.AddRange(defaultPoints!);
        return edit;
    }

    private void DrawCurve(List<Vector2> points, Vector2 min, Vector2 max, bool grid)
    {
        var list = ImGui.GetWindowDrawList();
        var line = ThemeStyle.Line(Theme.BorderWidth, Scale);
        var radius = ImGui.GetStyle().FrameRounding;
        list.AddRectFilled(min, max, Color(Theme.Sunken), radius);
        for (var i = 1; grid && i < 4; i++)
        {
            var at = Vector2.Lerp(min, max, i / 4f);
            list.AddLine(at with { Y = min.Y }, at with { Y = max.Y }, Color(Theme.Border with { W = 0.5f }), line);
            list.AddLine(at with { X = min.X }, at with { X = max.X }, Color(Theme.Border with { W = 0.5f }), line);
        }
        list.AddRect(min, max, Color(Theme.Border), radius, ImDrawFlags.None, line);
        if (points.Count == 0)
            return;
        CurveArea(min, max, out var low, out var high);
        if (points[0].X > 0f)
            list.PathLineTo(OnScreen(points[0] with { X = 0f }, low, high));
        foreach (var point in points)
            list.PathLineTo(OnScreen(point, low, high));
        if (points[^1].X < 1f)
            list.PathLineTo(OnScreen(points[^1] with { X = 1f }, low, high));
        list.PathStroke(Color(Theme.Accent), ImDrawFlags.None, ThemeStyle.Line(Theme.FocusWidth, Scale));
    }

    /// <summary>The part of the frame that values 0..1 map to; inset so lines at 0 and 1 and the end points stay visible.</summary>
    private void CurveArea(Vector2 min, Vector2 max, out Vector2 low, out Vector2 high)
    {
        var inset = new Vector2(Points(4f));
        low = min + inset;
        high = max - inset;
    }

    private static Vector2 OnScreen(Vector2 point, Vector2 low, Vector2 high) => new(float.Lerp(low.X, high.X, point.X), float.Lerp(high.Y, low.Y, Math.Clamp(point.Y, 0f, 1f)));

    private bool EditCurve(List<Vector2> points)
    {
        var size = new Vector2(Points(320f), Points(180f));
        ImGui.InvisibleButton("##canvas"u8, size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var min = ImGui.GetItemRectMin();
        var hovered = ImGui.IsItemHovered();
        DrawCurve(points, min, min + size, true);
        CurveArea(min, min + size, out var low, out var high);
        var mouse = ImGui.GetMousePos();
        var position = Vector2.Clamp(new Vector2((mouse.X - low.X) / (high.X - low.X), (high.Y - mouse.Y) / (high.Y - low.Y)), Vector2.Zero, Vector2.One);
        var near = Nearest(points, mouse, low, high);
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            _curvePoint = -1;
        var changed = false;
        if (hovered && near < 0 && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            _curvePoint = near = UiCurve.Insert(points, position);
            changed = true;
        }
        else if (hovered && near >= 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _curvePoint = near;
        }
        else if (hovered && near >= 0 && points.Count > 1 && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            points.RemoveAt(near);
            near = -1;
            changed = true;
        }
        if (_curvePoint >= 0 && _curvePoint < points.Count)
            near = _curvePoint;
        if (near >= 0 && near == _curvePoint && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 1f))
            changed |= UiCurve.Move(points, near, position);
        for (var i = 0; i < points.Count; i++)
        {
            var at = OnScreen(points[i], low, high);
            DrawDot(at, Points(i == near ? 6.5f : 5f), Color(Theme.Sunken), false);
            DrawDot(at, Points(i == near ? 5f : 3.5f), Color(Theme.Accent), false);
        }
        if (near >= 0)
            Small($"x {points[near].X:0.00}  y {points[near].Y:0.00}", UiTone.Secondary);
        else
            Small("拖动控制点；双击空白处添加；右键删除");
        return changed;
    }

    private int Nearest(List<Vector2> points, Vector2 mouse, Vector2 low, Vector2 high)
    {
        var best = -1;
        var distance = Points(10f);
        for (var i = 0; i < points.Count; i++)
        {
            var candidate = Vector2.Distance(OnScreen(points[i], low, high), mouse);
            if (candidate >= distance)
                continue;
            best = i;
            distance = candidate;
        }
        return best;
    }
}

/// <summary>Operations on the control points of <see cref="Ui.Curve"/>.</summary>
public static class UiCurve
{
    /// <summary>Smallest distance in x between neighbours while dragging, so the curve stays a function.</summary>
    private const float MinStep = 0.001f;

    /// <summary>Value at <paramref name="x"/>: linear between points, constant outside; 0 without points.</summary>
    public static float Evaluate(IReadOnlyList<Vector2> points, float x)
    {
        if (points.Count == 0)
            return 0f;
        if (x <= points[0].X)
            return points[0].Y;
        for (var i = 1; i < points.Count; i++)
        {
            var from = points[i - 1];
            var to = points[i];
            if (x <= to.X)
                return from.Y + (to.Y - from.Y) * (x - from.X) / MathF.Max(to.X - from.X, 1e-6f);
        }
        return points[^1].Y;
    }

    /// <summary>Adds a point at its place in x order; returns its index.</summary>
    internal static int Insert(List<Vector2> points, Vector2 point)
    {
        var index = 0;
        while (index < points.Count && points[index].X < point.X)
            index++;
        points.Insert(index, point);
        return index;
    }

    /// <summary>Moves a point without passing its neighbours; returns true when it changed.</summary>
    internal static bool Move(List<Vector2> points, int index, Vector2 position)
    {
        var low = index > 0 ? points[index - 1].X + MinStep : 0f;
        var high = index < points.Count - 1 ? points[index + 1].X - MinStep : 1f;
        // No room between the neighbours: only the value moves.
        var x = low > high ? points[index].X : Math.Clamp(position.X, low, high);
        var moved = new Vector2(x, Math.Clamp(position.Y, 0f, 1f));
        if (moved == points[index])
            return false;
        points[index] = moved;
        return true;
    }

    internal static bool Same(List<Vector2> points, IReadOnlyList<Vector2> other)
    {
        if (points.Count != other.Count)
            return false;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i] != other[i])
                return false;
        }
        return true;
    }
}
