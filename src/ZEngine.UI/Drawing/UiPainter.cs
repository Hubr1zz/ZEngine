using System.Numerics;

namespace ZEngine.UI;

/// <summary>Turns the open screen of a <see cref="UiSystem"/> into quads.</summary>
internal sealed class UiPainter
{
    private readonly UiFonts _fonts;
    private readonly UiImages _images;
    private UiSystem _system = null!;
    private UiDrawList _list = null!;
    private UiLayout _layout = null!;
    private UiStyle _style = null!;

    public UiPainter(UiFonts fonts, UiImages images)
    {
        _fonts = fonts;
        _images = images;
    }

    private UiRect Window => new(0f, 0f, _system.Size.X, _system.Size.Y);

    public void Paint(UiSystem system, UiDrawList list)
    {
        (_system, _list, _layout, _style) = (system, list, system.Layout, system.Screens.Style);
        // A full atlas starts over in the middle of a picture: then paint it again. The second time everything fits, unless
        // the picture needs more than the largest atlas holds; it then shows with gaps rather than not at all.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var generation = _fonts.Generation;
            list.Clear();
            if (system.Current is { } screen)
            {
                list.Opacity = screen.Shown;
                Control(screen.Root);
                if (screen.OpenList != null)
                    OpenList(screen);
                list.Opacity = 1f;
            }
            if (system.Notice.Length > 0)
                Notice(system.Notice);
            if (generation == _fonts.Generation)
                break;
        }
        list.Finish();
    }

    private void Control(UiControl control)
    {
        if (!control.Visible || control.Clip.Width <= 0f || control.Clip.Height <= 0f)
            return;
        var radius = _layout.Px(control.Radius);
        if (control.Shadow > 0f)
            _list.Shadow(control.Rect with { Y = control.Rect.Y + _layout.Px(control.Shadow) / 4f }, Window, radius, _layout.Px(control.Shadow));
        _list.Box(control.Rect, control.Clip, control.Background, radius, _layout.Px(1f), control.Border);
        switch (control.Type)
        {
            case UiControlType.Text:
                TextLines(control);
                return;
            case UiControlType.Image:
                Image(control, radius);
                return;
            case UiControlType.Button:
                Button(control);
                return;
            case UiControlType.Slider:
                Row(control);
                Slider(control);
                return;
            case UiControlType.Toggle:
                Row(control);
                Toggle(control);
                return;
            case UiControlType.Dropdown:
                Row(control);
                Dropdown(control);
                return;
        }
        foreach (var child in control.ChildList)
            Control(child);
        if (control.Type == UiControlType.Scroll)
            Scrollbar(control);
    }

    private void TextLines(UiControl control)
    {
        var size = _layout.FontPx(control.Font);
        if (!control.Wrap)
        {
            Line(control.Text, control.Strong, size, control.Rect, control.Clip, control.TextAlign, control.Color);
            return;
        }
        var height = _fonts.LineHeight(control.Strong, size);
        for (var i = 0; i < control.Lines.Count; i++)
        {
            var line = control.Lines[i];
            var x = Along(control.Rect.X, control.Rect.Width, line.Width, control.TextAlign);
            Glyphs(control.Text.AsSpan(line.Start, line.Length), control.Strong, size, x, control.Rect.Y + i * height, control.Clip, control.Color);
        }
    }

    private void Image(UiControl control, float radius)
    {
        if (control.Image.Length == 0)
            return;
        var size = _images.SizeOf(control.Image);
        if (size.X <= 0f)
            return;
        if (control.Slice > 0f)
        {
            Slices(control, size);
            return;
        }
        var rect = control.Rect;
        var uv = new Vector4(0f, 0f, 1f, 1f);
        var scale = new Vector2(rect.Width / size.X, rect.Height / size.Y);
        if (control.Fit == UiFit.Contain)
        {
            var shown = size * MathF.Min(scale.X, scale.Y);
            rect = new UiRect(MathF.Round(rect.X + (rect.Width - shown.X) / 2f), MathF.Round(rect.Y + (rect.Height - shown.Y) / 2f), MathF.Round(shown.X), MathF.Round(shown.Y));
        }
        if (control.Fit == UiFit.Cover)
        {
            var part = scale / MathF.Max(scale.X, scale.Y);
            uv = new Vector4((1f - part.X) / 2f, (1f - part.Y) / 2f, part.X, part.Y);
        }
        _list.Picture(control.Image, rect, control.Clip, uv, control.Tint, radius);
    }

    // Nine parts: the corners keep their size, edges and middle stretch.
    private void Slices(UiControl control, Vector2 size)
    {
        var rect = control.Rect;
        var edge = MathF.Min(_layout.Px(control.Slice), MathF.Min(rect.Width, rect.Height) / 2f);
        var part = new Vector2(MathF.Min(control.Slice / size.X, 0.5f), MathF.Min(control.Slice / size.Y, 0.5f));
        for (var row = 0; row < 3; row++)
        {
            var (y, height, v, vh) = Cut(row, rect.Y, rect.Height, edge, part.Y);
            for (var column = 0; column < 3; column++)
            {
                var (x, width, u, uw) = Cut(column, rect.X, rect.Width, edge, part.X);
                if (width > 0f && height > 0f)
                    _list.Picture(control.Image, new UiRect(x, y, width, height), control.Clip, new Vector4(u, v, uw, vh), control.Tint, 0f);
            }
        }

        static (float Start, float Length, float Uv, float UvLength) Cut(int index, float start, float length, float edge, float part) => index switch
        {
            0 => (start, edge, 0f, part),
            1 => (start + edge, length - 2f * edge, part, 1f - 2f * part),
            _ => (start + length - edge, edge, 1f - part, part),
        };
    }

    private void Button(UiControl control)
    {
        var focus = control.FocusAmount;
        _list.Box(control.Rect, control.Clip, Vector4.Lerp(_style.ButtonBackground, _style.ButtonBackgroundFocus, focus), _layout.Px(_style.ButtonRadius));
        var padding = _layout.Px(_style.ButtonPadding);
        Line(control.Text, control.Strong, _layout.FontPx(control.Font), control.Rect.Inset(new UiInsets(0f, padding, 0f, padding)), control.Clip, control.TextAlign, Vector4.Lerp(_style.ButtonText, _style.ButtonTextFocus, focus));
    }

    /// <summary>Highlight and label of a row with a value.</summary>
    private void Row(UiControl control)
    {
        var focus = control.FocusAmount;
        if (focus > 0f)
            _list.Box(control.Rect, control.Clip, Faded(_style.RowBackgroundFocus, focus), _layout.Px(_style.RowRadius), _layout.Px(_style.FocusWidth), Faded(_style.FocusColor, focus));
        if (control.Text.Length == 0)
            return;
        var padding = _layout.Px(_style.RowPadding);
        var left = control.Rect.X + padding;
        var label = new UiRect(left, control.Rect.Y, _layout.ControlPart(control).X - padding - left, control.Rect.Height);
        Line(control.Text, false, _layout.FontPx(control.Font), label, control.Clip, UiAlign.Start, _style.RowText);
    }

    private void Slider(UiControl control)
    {
        var track = _system.SliderTrack(control);
        var (min, max) = _system.Range(control);
        var amount = max > min ? Math.Clamp((control.Value - min) / (max - min), 0f, 1f) : 0f;
        _list.Box(track, control.Clip, _style.Track, track.Height / 2f);
        if (amount > 0f)
            _list.Box(track with { Width = MathF.Round(track.Width * amount) }, control.Clip, _style.Fill, track.Height / 2f);
        var knob = _layout.Px(_style.SliderKnobSize);
        _list.Box(new UiRect(MathF.Round(track.X + track.Width * amount - knob / 2f), MathF.Round(track.Y + (track.Height - knob) / 2f), knob, knob), control.Clip, _style.Knob, knob / 2f);
        Line(_system.ValueText(control), false, _layout.FontPx(control.Font), _layout.ControlPart(control), control.Clip, UiAlign.End, _style.RowValue);
    }

    private void Toggle(UiControl control)
    {
        var part = _layout.ControlPart(control);
        var width = _layout.Px(_style.ToggleWidth);
        var height = _layout.Px(_style.ToggleHeight);
        var box = new UiRect(part.Right - width, part.Y + MathF.Round((part.Height - height) / 2f), width, height);
        _list.Box(box, control.Clip, Vector4.Lerp(_style.Track, _style.Fill, control.KnobAmount), height / 2f);
        var edge = MathF.Max(MathF.Round(height / 8f), 1f);
        var knob = height - 2f * edge;
        _list.Box(new UiRect(MathF.Round(box.X + edge + (width - height) * control.KnobAmount), box.Y + edge, knob, knob), control.Clip, _style.Knob, knob / 2f);
        // The state in words too: not everyone can tell a switch by its color.
        var label = part with { Width = part.Width - width - _layout.Px(_style.RowPadding) };
        Line(control.Value > 0.5f ? "开" : "关", false, _layout.FontPx(control.Font), label, control.Clip, UiAlign.End, _style.RowValue);
    }

    private void Dropdown(UiControl control)
    {
        var box = _system.DropdownBox(control);
        _list.Box(box, control.Clip, _style.DropdownBackground, _layout.Px(_style.RowRadius), _layout.Px(1f), _style.DropdownBorder);
        var padding = _layout.Px(_style.RowPadding);
        var arrow = _layout.Px(10f);
        Line(_system.ValueText(control), false, _layout.FontPx(control.Font), box with { X = box.X + padding, Width = box.Width - 3f * padding - arrow }, control.Clip, UiAlign.Start, _style.RowText);
        Arrow(new Vector2(box.Right - padding - arrow / 2f, box.Center.Y), arrow, control.Clip);
    }

    // A small triangle from boxes, one row of pixels each: fonts differ in which arrows they have.
    private void Arrow(Vector2 center, float width, in UiRect clip)
    {
        var rows = (int)(width / 2f);
        var top = MathF.Round(center.Y - rows / 2f);
        for (var i = 0; i < rows; i++)
            _list.Box(new UiRect(MathF.Round(center.X - width / 2f) + i, top + i, width - 2f * i, 1f), clip, _style.RowValue, 0f);
    }

    private void OpenList(UiScreen screen)
    {
        var control = screen.OpenList!;
        var (rect, first, count) = _system.ListRect(screen);
        var radius = _layout.Px(_style.RowRadius);
        _list.Shadow(rect, Window, radius, _layout.Px(16f));
        _list.Box(rect, Window, _style.ListBackground, radius, _layout.Px(1f), _style.DropdownBorder);
        var height = rect.Height / count;
        var padding = _layout.Px(_style.RowPadding);
        var dot = _layout.Px(6f);
        for (var i = 0; i < count; i++)
        {
            var index = first + i;
            var row = new UiRect(rect.X, rect.Y + i * height, rect.Width, height);
            var marked = index == screen.ListIndex;
            if (marked)
                _list.Box(row, Window, _style.ListFocus, radius);
            var color = marked ? _style.ButtonTextFocus : _style.RowText;
            Line(_system.ChoiceText(control, index), false, _layout.FontPx(control.Font), row with { X = row.X + padding, Width = row.Width - 3f * padding - dot }, Window, UiAlign.Start, color);
            // A dot marks the choice in use.
            if (index == (int)control.Value)
                _list.Box(new UiRect(row.Right - padding - dot, row.Y + MathF.Round((row.Height - dot) / 2f), dot, dot), Window, color, dot / 2f);
        }
    }

    private void Scrollbar(UiControl control)
    {
        var view = control.Rect.Inset(_layout.Px(control.Padding));
        if (control.ContentHeight <= view.Height + 0.5f)
            return;
        var width = _layout.Px(_style.ScrollbarWidth);
        var length = MathF.Min(MathF.Max(MathF.Round(view.Height * view.Height / control.ContentHeight), 4f * width), view.Height);
        var y = view.Y + MathF.Round((view.Height - length) * control.Scroll / (control.ContentHeight - view.Height));
        _list.Box(new UiRect(control.Rect.Right - width, y, width, length), control.Clip, _style.ScrollbarColor, width / 2f);
    }

    private void Notice(string text)
    {
        var size = _layout.FontPx(_style.Tokens.Numbers["font.body"]);
        var padding = _layout.Px(_style.RowPadding);
        var mark = _layout.Px(8f);
        var width = MathF.Min(MathF.Ceiling(TextBreaker.Measure(text, _fonts, false, size)) + 3f * padding + mark, _system.Size.X - 2f * padding);
        var height = _layout.Px(_style.RowHeight);
        var rect = new UiRect(MathF.Round((_system.Size.X - width) / 2f), _system.Size.Y - height - 2f * padding, width, height);
        var radius = _layout.Px(_style.RowRadius);
        _list.Shadow(rect, Window, radius, _layout.Px(12f));
        _list.Box(rect, Window, _style.NoticeBackground, radius, _layout.Px(1f), _style.DropdownBorder);
        _list.Box(new UiRect(rect.X + padding, rect.Y + MathF.Round((height - mark) / 2f), mark, mark), Window, _style.NoticeMark, mark / 2f);
        Line(text, false, size, rect.Inset(new UiInsets(0f, padding, 0f, 2f * padding + mark)), Window, UiAlign.Start, _style.NoticeText);
    }

    /// <summary>One line in the middle of a rectangle's height, ending in an ellipsis when it does not fit.</summary>
    private void Line(string text, bool strong, int size, in UiRect rect, in UiRect clip, UiAlign align, Vector4 color)
    {
        if (text.Length == 0 || rect.Width <= 0f)
            return;
        var line = TextBreaker.Fit(text, _fonts, strong, size, rect.Width, out var cut);
        var width = line.Width;
        if (cut)
            width += _fonts.Advance(strong, size, TextBreaker.Ellipsis, 0);
        var x = Along(rect.X, rect.Width, width, align);
        var y = rect.Y + MathF.Round((rect.Height - _fonts.LineHeight(strong, size)) / 2f);
        x = Glyphs(text.AsSpan(line.Start, line.Length), strong, size, x, y, clip, color);
        if (cut)
            Glyphs("…", strong, size, x, y, clip, color);
    }

    private static float Along(float start, float room, float length, UiAlign align) => align switch
    {
        UiAlign.Center => MathF.Round(start + (room - length) / 2f),
        UiAlign.End => MathF.Round(start + room - length),
        _ => start,
    };

    private float Glyphs(ReadOnlySpan<char> text, bool strong, int size, float x, float top, in UiRect clip, Vector4 color)
    {
        var previous = 0;
        for (var i = 0; i < text.Length;)
        {
            i += TextBreaker.Decode(text, i, out var rune);
            var glyph = _fonts.Glyph(strong, size, rune);
            var advance = _fonts.Advance(strong, size, rune, previous);
            // Kerning moves the character itself closer.
            var pen = x + advance - glyph.Advance;
            if (glyph.Width > 0)
                _list.Glyph(new UiRect(pen + glyph.Left, top + glyph.Top, glyph.Width, glyph.Height), clip, new Vector4(glyph.X, glyph.Y, glyph.Width, glyph.Height) / _fonts.AtlasSize, color);
            x += advance;
            previous = rune;
        }
        return x;
    }

    private static Vector4 Faded(Vector4 color, float amount) => color with { W = color.W * amount };
}
