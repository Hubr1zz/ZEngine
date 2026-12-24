using System.Numerics;

namespace ZEngine.UI;

/// <summary>
/// Places the controls of a screen: every container asks its children how big they want to be at a given width, then gives
/// them their rectangles. Works in whole pixels of the target; sizes in points are multiplied by the scale. A screen that
/// does not fit shrinks its scroll containers first. Allocates nothing once the lines of the texts exist.
/// </summary>
internal sealed class UiLayout
{
    private const int MinFontPx = 12;

    private readonly IUiFonts _fonts;
    private UiStyle _style;
    private Func<string, Vector2>? _imageSize;
    private float _scale = 1f;

    public UiLayout(IUiFonts fonts, UiStyle style, Func<string, Vector2>? imageSize)
    {
        _fonts = fonts;
        _style = style;
        _imageSize = imageSize;
    }

    public UiStyle Style
    {
        get => _style;
        set => _style = value;
    }

    public float Scale => _scale;

    public void Run(UiControl root, float width, float height, float scale)
    {
        _scale = scale;
        var window = new UiRect(0f, 0f, width, height);
        Hide(root);
        if (root.Visible)
            Arrange(root, window.Inset(Px(root.Margin)), window);
    }

    /// <summary>Points to whole pixels; anything above zero stays visible.</summary>
    public float Px(float points) => points <= 0f ? 0f : MathF.Max(MathF.Round(points * _scale), 1f);

    /// <summary>Like <see cref="Px(float)"/> for text, which stays large enough to read at any scale.</summary>
    public int FontPx(float points) => Math.Max((int)MathF.Round(points * _scale), MinFontPx);

    public UiInsets Px(in UiInsets insets) => new(Px(insets.Top), Px(insets.Right), Px(insets.Bottom), Px(insets.Left));

    /// <summary>The right part of a row with a value (slider, toggle, dropdown); the rest is its label.</summary>
    public UiRect ControlPart(UiControl control)
    {
        var inner = control.Rect.Inset(new UiInsets(0f, Px(_style.RowPadding), 0f, Px(_style.RowPadding)));
        if (control.Text.Length == 0)
            return inner;
        // In a narrow row the label keeps at least two fifths.
        var width = MathF.Min(Px(_style.ControlWidth), MathF.Round(inner.Width * 0.6f));
        return new UiRect(inner.Right - width, inner.Y, width, inner.Height);
    }

    private static void Hide(UiControl control)
    {
        control.Rect = default;
        control.Clip = default;
        control.Changed = false;
        foreach (var child in control.ChildList)
            Hide(child);
    }

    // ---- wanted size -------------------------------------------------------------------------------------

    /// <summary>The size a control wants when it may be at most <paramref name="available"/> wide; without its margin.</summary>
    private Vector2 Measure(UiControl control, float available)
    {
        var limit = MathF.Max(available, 0f);
        if (control.MaxWidth > 0f)
            limit = MathF.Min(limit, Px(control.MaxWidth));
        if (control.Width > 0f)
            limit = MathF.Min(limit, Px(control.Width));
        var padding = Px(control.Padding);
        var content = MeasureContent(control, MathF.Max(limit - padding.Horizontal, 0f));
        var width = control.Width > 0f ? limit : MathF.Min(MathF.Max(content.X + padding.Horizontal, Px(control.MinWidth)), limit);
        var height = control.Height > 0f ? Px(control.Height) : MathF.Max(content.Y + padding.Vertical, Px(control.MinHeight));
        if (control.MaxHeight > 0f)
            height = MathF.Min(height, Px(control.MaxHeight));
        return new Vector2(width, height);
    }

    private Vector2 MeasureContent(UiControl control, float width)
    {
        switch (control.Type)
        {
            case UiControlType.Column:
            case UiControlType.Scroll:
                return MeasureColumn(control, width);
            case UiControlType.Row:
                return MeasureRow(control, width);
            case UiControlType.Grid:
                return MeasureGrid(control, width);
            case UiControlType.Margin:
            case UiControlType.Stack:
                return MeasureLayers(control, width);
            case UiControlType.Text:
                return MeasureText(control, width);
            case UiControlType.Image:
                return MeasureImage(control, width);
            case UiControlType.Button:
                var text = TextBreaker.Measure(control.Text, _fonts, control.Strong, FontPx(control.Font));
                return new Vector2(MathF.Ceiling(text) + 2f * Px(_style.ButtonPadding), Px(_style.ButtonHeight));
            default:
                var label = control.Text.Length == 0 ? 0f : MathF.Ceiling(TextBreaker.Measure(control.Text, _fonts, false, FontPx(control.Font))) + Px(_style.RowPadding);
                return new Vector2(label + Px(_style.ControlWidth) + 2f * Px(_style.RowPadding), Px(_style.RowHeight));
        }
    }

    private Vector2 MeasureColumn(UiControl control, float width)
    {
        var size = Vector2.Zero;
        var count = 0;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var margin = Px(child.Margin);
            var wanted = Measure(child, width - margin.Horizontal);
            size.X = MathF.Max(size.X, wanted.X + margin.Horizontal);
            size.Y += wanted.Y + margin.Vertical;
            count++;
        }
        size.Y += Px(control.Gap) * Math.Max(count - 1, 0);
        return size;
    }

    private Vector2 MeasureRow(UiControl control, float width)
    {
        var size = new Vector2(Px(control.Gap) * Math.Max(Count(control) - 1, 0), 0f);
        // Children that take the rest of the space are asked last, when it is known how much that is.
        for (var growing = 0; growing < 2; growing++)
        {
            foreach (var child in control.ChildList)
            {
                if (!child.Visible || child.Grow > 0f != (growing == 1))
                    continue;
                var margin = Px(child.Margin);
                var wanted = Measure(child, width - size.X - margin.Horizontal);
                size.X += wanted.X + margin.Horizontal;
                size.Y = MathF.Max(size.Y, wanted.Y + margin.Vertical);
            }
        }
        return size;
    }

    private Vector2 MeasureGrid(UiControl control, float width)
    {
        var gap = Px(control.Gap);
        var cell = CellWidth(control, width, gap);
        var widest = 0f;
        var height = 0f;
        var row = 0f;
        var index = 0;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var margin = Px(child.Margin);
            var wanted = Measure(child, cell - margin.Horizontal);
            widest = MathF.Max(widest, wanted.X + margin.Horizontal);
            if (index % control.Columns == 0 && index > 0)
            {
                height += row + gap;
                row = 0f;
            }
            row = MathF.Max(row, wanted.Y + margin.Vertical);
            index++;
        }
        return new Vector2(widest * control.Columns + gap * (control.Columns - 1), height + row);
    }

    private static float CellWidth(UiControl control, float width, float gap) => MathF.Max(MathF.Floor((width - gap * (control.Columns - 1)) / control.Columns), 0f);

    private Vector2 MeasureLayers(UiControl control, float width)
    {
        var size = Vector2.Zero;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var margin = Px(child.Margin);
            size = Vector2.Max(size, Measure(child, width - margin.Horizontal) + new Vector2(margin.Horizontal, margin.Vertical));
        }
        return size;
    }

    private Vector2 MeasureText(UiControl control, float width)
    {
        var font = FontPx(control.Font);
        BreakLines(control, width, font);
        var widest = 0f;
        foreach (var line in control.Lines)
            widest = MathF.Max(widest, line.Width);
        return new Vector2(MathF.Ceiling(widest), MathF.Ceiling(control.Lines.Count * _fonts.LineHeight(control.Strong, font)));
    }

    /// <summary>Breaks the text for a width, unless it already is.</summary>
    private void BreakLines(UiControl control, float width, int font)
    {
        if (control.LineWidth == width && control.LineFont == font)
            return;
        control.LineWidth = width;
        control.LineFont = font;
        if (control.Wrap)
        {
            TextBreaker.Break(control.Text, _fonts, control.Strong, font, width, control.Lines);
            return;
        }
        control.Lines.Clear();
        control.Lines.Add(new UiLine(0, control.Text.Length, TextBreaker.Measure(control.Text, _fonts, control.Strong, font)));
    }

    private Vector2 MeasureImage(UiControl control, float width)
    {
        var size = control.Image.Length == 0 ? Vector2.Zero : _imageSize?.Invoke(control.Image) ?? Vector2.Zero;
        if (size.X <= 0f || size.Y <= 0f)
            return new Vector2(Px(control.Width), Px(control.Height));
        // One picture pixel is one point; a fixed side sets the other one.
        var wanted = new Vector2(Px(size.X), Px(size.Y));
        if (control.Height > 0f)
            wanted = new Vector2(Px(control.Height) * size.X / size.Y, Px(control.Height));
        if (control.Width > 0f)
            wanted = new Vector2(width, control.Height > 0f ? wanted.Y : width * size.Y / size.X);
        if (wanted.X > width)
            wanted = new Vector2(width, control.Height > 0f ? wanted.Y : width * size.Y / size.X);
        return new Vector2(MathF.Round(wanted.X), MathF.Round(wanted.Y));
    }

    // ---- final rectangles --------------------------------------------------------------------------------

    private void Arrange(UiControl control, in UiRect rect, in UiRect clip)
    {
        control.Rect = rect;
        control.Clip = rect.Intersect(clip);
        var inner = rect.Inset(Px(control.Padding));
        switch (control.Type)
        {
            case UiControlType.Column:
                ArrangeColumn(control, inner, clip);
                break;
            case UiControlType.Scroll:
                ArrangeScroll(control, inner, clip);
                break;
            case UiControlType.Row:
                ArrangeRow(control, inner, clip);
                break;
            case UiControlType.Grid:
                ArrangeGrid(control, inner, clip);
                break;
            case UiControlType.Margin:
            case UiControlType.Stack:
                ArrangeLayers(control, inner, clip);
                break;
            case UiControlType.Text:
                BreakLines(control, inner.Width, FontPx(control.Font));
                break;
        }
    }

    private void ArrangeColumn(UiControl control, in UiRect inner, in UiRect clip)
    {
        var gap = Px(control.Gap);
        var wanted = MeasureColumn(control, inner.Width).Y;
        var free = inner.Height - wanted;
        var grow = 0f;
        var scrolls = 0f;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            grow += child.Grow;
            if (child.Type == UiControlType.Scroll)
                scrolls += Measure(child, inner.Width - Px(child.Margin).Horizontal).Y;
        }
        var (offset, spread) = Justify(control, free, grow);
        var y = inner.Y + offset;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var margin = Px(child.Margin);
            var size = Measure(child, inner.Width - margin.Horizontal);
            if (free > 0f && child.Grow > 0f)
                size.Y += MathF.Floor(free * child.Grow / grow);
            if (free < 0f && child.Type == UiControlType.Scroll)
                size.Y = MathF.Max(MathF.Ceiling(size.Y + free * size.Y / scrolls), Px(child.MinHeight));
            var (x, width) = Across(control, child, inner.X + margin.Left, inner.Width - margin.Horizontal, size.X, Px(child.MaxWidth));
            Arrange(child, new UiRect(x, y + margin.Top, width, size.Y), clip);
            y += size.Y + margin.Vertical + gap + spread;
        }
    }

    private void ArrangeRow(UiControl control, in UiRect inner, in UiRect clip)
    {
        var gap = Px(control.Gap);
        var wanted = MeasureRow(control, inner.Width).X;
        var free = inner.Width - wanted;
        var grow = 0f;
        var growing = 0f;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible || child.Grow <= 0f)
                continue;
            grow += child.Grow;
            growing += Px(child.Margin).Horizontal;
        }
        var fixedWidth = gap * Math.Max(Count(control) - 1, 0);
        foreach (var child in control.ChildList)
        {
            if (child.Visible && child.Grow <= 0f)
                fixedWidth += Measure(child, inner.Width - fixedWidth - Px(child.Margin).Horizontal).X + Px(child.Margin).Horizontal;
        }
        var share = MathF.Max(inner.Width - fixedWidth - growing, 0f);
        var (offset, spread) = Justify(control, free, grow);
        var x = inner.X + offset;
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var margin = Px(child.Margin);
            // Growing children share what the others leave by their weights, whatever they contain: columns line up across rows.
            var width = child.Grow > 0f ? MathF.Floor(share * child.Grow / grow) : Measure(child, inner.Right - x - margin.Horizontal).X;
            var height = Measure(child, width).Y;
            var (y, stretched) = Across(control, child, inner.Y + margin.Top, inner.Height - margin.Vertical, height, Px(child.MaxHeight));
            Arrange(child, new UiRect(x + margin.Left, y, width, stretched), clip);
            x += width + margin.Horizontal + gap + spread;
        }
    }

    private void ArrangeGrid(UiControl control, in UiRect inner, in UiRect clip)
    {
        var gap = Px(control.Gap);
        var cell = CellWidth(control, inner.Width, gap);
        var y = inner.Y;
        for (var first = 0; first < control.ChildList.Count;)
        {
            var next = first;
            var row = 0f;
            for (var count = 0; next < control.ChildList.Count && count < control.Columns; next++)
            {
                var child = control.ChildList[next];
                if (!child.Visible)
                    continue;
                row = MathF.Max(row, Measure(child, cell - Px(child.Margin).Horizontal).Y + Px(child.Margin).Vertical);
                count++;
            }
            var column = 0;
            for (var i = first; i < next; i++)
            {
                var child = control.ChildList[i];
                if (!child.Visible)
                    continue;
                var margin = Px(child.Margin);
                var size = Measure(child, cell - margin.Horizontal);
                var (x, width) = Across(control, child, inner.X + column * (cell + gap) + margin.Left, cell - margin.Horizontal, size.X, Px(child.MaxWidth));
                Arrange(child, new UiRect(x, y + margin.Top, width, row - margin.Vertical), clip);
                column++;
            }
            y += row + gap;
            first = next;
        }
    }

    private void ArrangeLayers(UiControl control, in UiRect inner, in UiRect clip)
    {
        foreach (var child in control.ChildList)
        {
            if (!child.Visible)
                continue;
            var area = inner.Inset(Px(child.Margin));
            var size = Vector2.Min(Measure(child, area.Width), new Vector2(area.Width, area.Height));
            if (child.Place is UiPlace.Fill or UiPlace.TopWide or UiPlace.BottomWide)
                size.X = child.MaxWidth > 0f ? MathF.Min(Px(child.MaxWidth), area.Width) : area.Width;
            if (child.Place is UiPlace.Fill or UiPlace.LeftWide or UiPlace.RightWide)
                size.Y = child.MaxHeight > 0f ? MathF.Min(Px(child.MaxHeight), area.Height) : area.Height;
            var along = child.Place switch
            {
                UiPlace.Left or UiPlace.TopLeft or UiPlace.BottomLeft or UiPlace.LeftWide => 0f,
                UiPlace.Right or UiPlace.TopRight or UiPlace.BottomRight or UiPlace.RightWide => 1f,
                _ => 0.5f,
            };
            var down = child.Place switch
            {
                UiPlace.Top or UiPlace.TopLeft or UiPlace.TopRight or UiPlace.TopWide => 0f,
                UiPlace.Bottom or UiPlace.BottomLeft or UiPlace.BottomRight or UiPlace.BottomWide => 1f,
                _ => 0.5f,
            };
            Arrange(child, new UiRect(area.X + MathF.Round((area.Width - size.X) * along), area.Y + MathF.Round((area.Height - size.Y) * down), size.X, size.Y), clip);
        }
    }

    private void ArrangeScroll(UiControl control, in UiRect inner, in UiRect clip)
    {
        control.ContentHeight = MeasureColumn(control, inner.Width).Y;
        control.Scroll = Math.Clamp(control.Scroll, 0f, MathF.Max(control.ContentHeight - inner.Height, 0f));
        ArrangeColumn(control, inner with { Y = inner.Y - MathF.Round(control.Scroll), Height = MathF.Max(control.ContentHeight, inner.Height) }, inner.Intersect(clip));
    }

    /// <summary>Position and extent of a child across its container's direction.</summary>
    private static (float Start, float Extent) Across(UiControl control, UiControl child, float start, float room, float wanted, float most)
    {
        var align = child.Align == UiAlign.Auto ? control.AlignItems : child.Align;
        if (align == UiAlign.Fill)
            return (start, most > 0f ? MathF.Min(room, most) : room);
        var extent = MathF.Min(wanted, room);
        var offset = align switch
        {
            UiAlign.Center => (room - extent) / 2f,
            UiAlign.End => room - extent,
            _ => 0f,
        };
        return (start + MathF.Round(offset), extent);
    }

    private static (float Offset, float Spread) Justify(UiControl control, float free, float grow)
    {
        if (free <= 0f || grow > 0f)
            return default;
        return control.Justify switch
        {
            UiAlign.Center => (MathF.Round(free / 2f), 0f),
            UiAlign.End => (free, 0f),
            UiAlign.Fill when Count(control) > 1 => (0f, MathF.Floor(free / (Count(control) - 1))),
            _ => default,
        };
    }

    private static int Count(UiControl control)
    {
        var count = 0;
        foreach (var child in control.ChildList)
        {
            if (child.Visible)
                count++;
        }
        return count;
    }
}
