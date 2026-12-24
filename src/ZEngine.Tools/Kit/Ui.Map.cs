using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>A rectangle on <see cref="Ui.Map"/> in the map's units; with a label it is drawn as an outline with the name in its corner, else filled.</summary>
public readonly record struct UiMapBox(Vector2 Min, Vector2 Max, Vector4 Color, string Label = "");

/// <summary>A dot on <see cref="Ui.Map"/>; <paramref name="Facing"/> (unit vector, or zero) draws a line the way it looks.</summary>
/// <param name="Size">Times the usual size.</param>
public readonly record struct UiMapMark(Vector2 Position, Vector4 Color, Vector2 Facing = default, float Size = 1f);

/// <summary>A thin line on <see cref="Ui.Map"/> in the map's units.</summary>
public readonly record struct UiMapLine(Vector2 From, Vector2 To, Vector4 Color);

/// <summary>The outline of a circle on <see cref="Ui.Map"/> in the map's units.</summary>
public readonly record struct UiMapRing(Vector2 Center, float Radius, Vector4 Color);

/// <summary>A plan seen from above.</summary>
public sealed unsafe partial class Ui
{
    private readonly List<(Vector2 Min, Vector2 Max)> _mapLabels = [];

    /// <summary>
    /// Draws <paramref name="boxes"/> in order, then <paramref name="marks"/>, across the width of the panel and
    /// <paramref name="height"/> points high. First axis to the right, second one down. Display only.
    /// </summary>
    /// <param name="center">What is in the middle.</param>
    /// <param name="span">Units from the left to the right edge.</param>
    public void Map(string id, float height, Vector2 center, float span, List<UiMapBox> boxes, List<UiMapMark> marks) => Map(id, height, center, span, boxes, marks, null, null);

    /// <summary>The same with <paramref name="lines"/> and <paramref name="rings"/> drawn over the boxes and under the marks.</summary>
    public void Map(string id, float height, Vector2 center, float span, List<UiMapBox> boxes, List<UiMapMark> marks, List<UiMapLine>? lines, List<UiMapRing>? rings)
    {
        var size = new Vector2(ImGui.GetContentRegionAvail().X, Points(height));
        ImGui.Dummy(size);
        var min = ImGui.GetItemRectMin();
        var max = min + size;
        Anchor(id);
        var scale = size.X / span;
        var origin = (min + max) * 0.5f - center * scale;
        var line = ThemeStyle.Line(Theme.BorderWidth, Scale);
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, max, Color(Theme.Sunken));
        ImGui.PushClipRect(min, max, true);
        _mapLabels.Clear();
        foreach (var box in CollectionsMarshal.AsSpan(boxes))
        {
            var from = origin + box.Min * scale;
            var to = origin + box.Max * scale;
            if (box.Label.Length == 0)
            {
                list.AddRectFilled(from, to, Color(box.Color with { W = box.Color.W * 0.45f }));
                list.AddRect(from, to, Color(box.Color), 0f, ImDrawFlags.None, line);
                continue;
            }
            list.AddRect(from, to, Color(box.Color), 0f, ImDrawFlags.None, 2f * line);
            UiText label = box.Label;
            list.AddText(PlaceMapLabel(Vector2.Max(from, min) + new Vector2(Points(4f), Points(2f)), ImGui.CalcTextSize(label.Pointer)), Color(box.Color), label.Pointer);
        }
        foreach (var segment in CollectionsMarshal.AsSpan(lines))
            list.AddLine(origin + segment.From * scale, origin + segment.To * scale, Color(segment.Color), line);
        foreach (var ring in CollectionsMarshal.AsSpan(rings))
            list.AddCircle(origin + ring.Center * scale, ring.Radius * scale, Color(ring.Color), 0, 2f * line);
        foreach (var mark in CollectionsMarshal.AsSpan(marks))
        {
            var at = origin + mark.Position * scale;
            if (mark.Facing != Vector2.Zero)
                list.AddLine(at, at + mark.Facing * Points(14f), Color(mark.Color), 2f * line);
            DrawDot(at, Points(5.5f * mark.Size), Color(Theme.Sunken), false);
            DrawDot(at, Points(4f * mark.Size), Color(mark.Color), false);
        }
        ImGui.PopClipRect();
        list.AddRect(min, max, Color(Theme.Border), 0f, ImDrawFlags.None, line);
    }

    /// <summary>Below the names that are there already where boxes begin at the same corner.</summary>
    private Vector2 PlaceMapLabel(Vector2 at, Vector2 size)
    {
        for (var i = 0; i < _mapLabels.Count; i++)
        {
            var other = _mapLabels[i];
            if (at.X >= other.Max.X || at.X + size.X <= other.Min.X || at.Y >= other.Max.Y || at.Y + size.Y <= other.Min.Y)
                continue;
            at.Y = other.Max.Y;
            i = -1;
        }
        _mapLabels.Add((at, at + size));
        return at;
    }
}
