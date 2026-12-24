using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Interaction state the gallery shows without a mouse on the widget.</summary>
internal enum UiPreview
{
    None,
    Hovered,
    Pressed,
}

/// <summary>
/// The editor UI kit (<c>引擎内表现设计.md</c> 第 23 条): what panels and extensions draw with. Immediate mode: call the widgets
/// every frame from the panel's draw method. All looks come from the theme tokens (<see cref="UiTheme"/>) and all sizes
/// follow the display scale, so callers name a tone, a kind or a gap, never a color or a pixel. No ImGui type appears in
/// the public interface. Design brief: the user is one author tuning a scene next to the picture, for hours. So panels
/// are dense but ordered (names in one column, values in the next), normal states stay grey, color only says something
/// (accent: selected; success, warning, error; tuned by a human; changed by the AI), and every color has a second cue
/// (shape, icon or text).
/// </summary>
public sealed unsafe partial class Ui
{
    private readonly UiFonts _fonts;
    private readonly ImGuiStyle _pristine;
    private readonly Dictionary<string, (Vector2 Position, int Frame)> _anchors = new(StringComparer.Ordinal);
    private int _frame;
    private float _deltaSeconds;
    private UiPreview _preview;
    private bool _bareFields;
    private bool _alignedToFields;

    internal Ui(UiTheme theme, UiFonts fonts, float scale)
    {
        _fonts = fonts;
        _pristine = *ImGui.GetStyle().Handle;
        Theme = theme;
        Scale = scale;
        ThemeStyle.Apply(theme, fonts, _pristine, scale);
    }

    public UiTheme Theme { get; private set; }

    /// <summary>Display scale: 1 at 100 %, 1.5 at 150 %.</summary>
    public float Scale { get; private set; }

    /// <summary>Seconds since the tools started, for texts that disappear by themselves.</summary>
    public double Time { get; private set; }

    /// <summary>True when the mouse is over the widget drawn last (also when it is disabled).</summary>
    public bool Hovered => ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

    /// <summary>Width left in the current row, in pixels.</summary>
    public float AvailableWidth => ImGui.GetContentRegionAvail().X;

    /// <summary>Size of the whole view in pixels.</summary>
    public Vector2 ViewSize => ImGui.GetMainViewport().WorkSize;

    /// <summary>True in the frame in which the panel being drawn appeared, e.g. to put the caret into its text field.</summary>
    public bool Appearing => ImGui.IsWindowAppearing();

    /// <summary>Distance of the next row from the top of the panel's contents, in pixels; assign to start the row further down.</summary>
    public float RowTop
    {
        get => ImGui.GetCursorPosY();
        set => ImGui.SetCursorPosY(value);
    }

    /// <summary>True while a menu, list or picker is open; Esc then belongs to it and not to the game window.</summary>
    internal bool PopupOpen => ImGui.IsPopupOpen(""u8, ImGuiPopupFlags.AnyPopup);

    internal bool EscapePressed => ImGui.IsKeyPressed(ImGuiKey.Escape, false);

    internal bool SavePressed => ImGui.GetIO().KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.S, false);

    /// <summary>Converts points (pixels at 100 %) to pixels.</summary>
    public float Points(float points) => MathF.Round(points * Scale);

    // ---- host side -------------------------------------------------------------------------------------------

    /// <summary>Takes over a theme or scale; call between frames.</summary>
    internal void Restyle(UiTheme theme, float scale)
    {
        Theme = theme;
        Scale = scale;
        ThemeStyle.Apply(theme, _fonts, _pristine, scale);
    }

    /// <summary>Call before <see cref="ImGui.NewFrame"/>.</summary>
    internal void BeginFrame(double deltaSeconds)
    {
        UiText.NextFrame();
        _frame++;
        _deltaSeconds = (float)deltaSeconds;
        Time += deltaSeconds;
    }

    /// <summary>Names the widget drawn last, so UI scripts can find it on screen (<see cref="ToolsHost.TryGetAnchor"/>).</summary>
    public void Anchor(string name) => _anchors[name] = ((ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f, _frame);

    /// <summary>Names the whole panel being drawn, like <see cref="Anchor"/>.</summary>
    internal void AnchorPanel(string name) => _anchors[name] = (ImGui.GetWindowPos() + ImGui.GetWindowSize() * 0.5f, _frame);

    /// <summary>Center of a part named with <see cref="Anchor"/>, when it was drawn in the last frame.</summary>
    internal bool TryGetAnchor(string name, out Vector2 position)
    {
        var found = _anchors.TryGetValue(name, out var anchor) && anchor.Frame == _frame;
        position = anchor.Position;
        return found;
    }

    // ---- scopes and layout -----------------------------------------------------------------------------------

    /// <summary>Separates widgets with the same labels, e.g. the rows of a list.</summary>
    public UiScope Scope(UiText id)
    {
        ImGui.PushID(id.Pointer);
        return new UiScope(this, UiScope.Kind.Id);
    }

    /// <summary>Greys out and blocks everything inside while <paramref name="disabled"/> is true.</summary>
    public UiScope Disabled(bool disabled = true)
    {
        ImGui.BeginDisabled(disabled);
        return new UiScope(this, UiScope.Kind.Disabled);
    }

    /// <summary>Treats the widgets inside as one, e.g. a column next to an image.</summary>
    public UiScope Block()
    {
        ImGui.BeginGroup();
        return new UiScope(this, UiScope.Kind.Group);
    }

    /// <summary>Shows the widgets inside as if hovered or pressed, and fields without their name column (gallery).</summary>
    internal UiScope Preview(UiPreview preview)
    {
        _preview = preview;
        _bareFields = true;
        var background = preview switch
        {
            UiPreview.Hovered => ImGuiCol.FrameBgHovered,
            UiPreview.Pressed => ImGuiCol.FrameBgActive,
            _ => ImGuiCol.FrameBg,
        };
        ImGui.PushStyleColor(ImGuiCol.FrameBg, ImGui.GetStyle().Colors[(int)background]);
        return new UiScope(this, UiScope.Kind.Preview);
    }

    internal void EndPreview()
    {
        ImGui.PopStyleColor();
        _bareFields = false;
        _preview = UiPreview.None;
    }

    /// <summary>Puts the next widget on the same row.</summary>
    public void SameRow(UiSpace gap = UiSpace.Sm) => ImGui.SameLine(0f, Gap(gap));

    /// <summary>Left edge of the next row in pixels, for <see cref="SameRowAt"/>.</summary>
    internal static float RowLeft => ImGui.GetCursorPosX();

    /// <summary>Puts the next widget on the same row at a position counted from the panel's left edge, in pixels.</summary>
    internal static void SameRowAt(float left) => ImGui.SameLine(left);

    /// <summary>Adds vertical space.</summary>
    public void Space(UiSpace gap = UiSpace.Sm) => ImGui.Dummy(new Vector2(0f, MathF.Max(Gap(gap) - ImGui.GetStyle().ItemSpacing.Y, 0f)));

    /// <summary>A horizontal line between groups.</summary>
    public void Line() => ImGui.Separator();

    /// <summary>A token gap in pixels.</summary>
    public float Gap(UiSpace gap) => Points(gap switch
    {
        UiSpace.Xs => Theme.SpaceXs,
        UiSpace.Sm => Theme.SpaceSm,
        UiSpace.Md => Theme.SpaceMd,
        UiSpace.Lg => Theme.SpaceLg,
        _ => Theme.SpaceXl,
    });

    // ---- text ------------------------------------------------------------------------------------------------

    public void Text(UiText text, UiTone tone = UiTone.Primary)
    {
        _alignedToFields = false;
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Tone(tone));
        ImGui.TextUnformatted(text.Pointer, text.Pointer + text.Length);
        ImGui.PopStyleColor();
    }

    /// <summary>Grey text for hints and metadata.</summary>
    public void Muted(UiText text) => Text(text, UiTone.Muted);

    /// <summary>Smallest text size, for metadata below a value.</summary>
    public void Small(UiText text, UiTone tone = UiTone.Muted)
    {
        ImGui.PushFont(_fonts.Body, Theme.FontSmall * _fonts.LineRatio);
        Text(text, tone);
        ImGui.PopFont();
    }

    /// <summary>Largest text size, bold: the heading of a page.</summary>
    public void Title(UiText text)
    {
        ImGui.PushFont(_fonts.Strong, Theme.FontTitle * _fonts.LineRatio);
        Text(text);
        ImGui.PopFont();
    }

    /// <summary>Bold text in the normal size: the heading of a part.</summary>
    public void Heading(UiText text)
    {
        ImGui.PushFont(_fonts.Strong, 0f);
        Text(text);
        ImGui.PopFont();
    }

    /// <summary>Text that breaks into lines at the edge of the panel, or after <paramref name="width"/> pixels.</summary>
    public void Wrapped(UiText text, UiTone tone = UiTone.Primary, float width = 0f)
    {
        ImGui.PushTextWrapPos(width > 0f ? ImGui.GetCursorPosX() + width : 0f);
        Text(text, tone);
        ImGui.PopTextWrapPos();
    }

    /// <summary>One line cut with … where the room ends; hovering then shows all of it. <paramref name="middle"/> keeps both ends (paths).</summary>
    public void Clipped(UiText text, UiTone tone = UiTone.Primary, bool middle = false, float width = 0f)
    {
        if (width <= 0f)
            width = AvailableWidth;
        var needed = Measure(text).X;
        var position = ImGui.GetCursorScreenPos() + new Vector2(0f, TakeFieldOffset());
        ImGui.Dummy(new Vector2(MathF.Min(needed, width), ImGui.GetTextLineHeight()));
        if (DrawClipped(position, width, text, needed, Color(Theme.Tone(tone)), middle))
            Tooltip(text);
    }

    /// <summary>Lines the next text up with buttons and fields on its row.</summary>
    public void AlignToFields()
    {
        ImGui.AlignTextToFramePadding();
        _alignedToFields = true;
    }

    /// <summary>How much lower a self-drawn text-sized item goes after <see cref="AlignToFields"/>; ImGui moves only its own texts.</summary>
    private float TakeFieldOffset()
    {
        var offset = _alignedToFields ? ImGui.GetStyle().FramePadding.Y : 0f;
        _alignedToFields = false;
        return offset;
    }

    /// <summary>Clickable text in the accent color; returns true when clicked.</summary>
    public bool Link(UiText text, UiText tooltip = default)
    {
        Text(text, UiTone.Accent);
        if (!ImGui.IsItemHovered())
            return false;
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddLine(min with { Y = max.Y }, max, Color(Theme.Accent), ThemeStyle.Line(Theme.BorderWidth, Scale));
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Tooltip(tooltip);
        return ImGui.IsMouseClicked(ImGuiMouseButton.Left);
    }

    /// <summary>A filled rectangle of a color, in points, centered on the text beside it (gallery).</summary>
    internal void Sample(Vector4 color, float widthPoints, float heightPoints)
    {
        var size = new Vector2(Points(widthPoints), Points(heightPoints));
        var row = MathF.Max(size.Y, ImGui.GetTextLineHeight() + 2f * TakeFieldOffset());
        var min = ImGui.GetCursorScreenPos() + new Vector2(0f, MathF.Round((row - size.Y) * 0.5f));
        ImGui.Dummy(size with { Y = row });
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, min + size, Color(color), ImGui.GetStyle().FrameRounding);
        list.AddRect(min, min + size, Color(Theme.Border), ImGui.GetStyle().FrameRounding, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
    }

    /// <summary>An icon as a text-sized item.</summary>
    public void Icon(UiIcon icon, UiTone tone = UiTone.Primary)
    {
        var size = ImGui.GetTextLineHeight();
        var min = ImGui.GetCursorScreenPos() + new Vector2(0f, TakeFieldOffset());
        ImGui.Dummy(new Vector2(size));
        DrawIcon(icon, min + new Vector2(size * 0.5f), Theme.FontBody, Color(Theme.Tone(tone)));
    }

    /// <summary>Explains the widget drawn last while the mouse rests on it; works on disabled widgets too. An empty text shows nothing.</summary>
    public void Tooltip(UiText text)
    {
        if (text.IsEmpty || !ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip | ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        using var tooltip = TooltipArea();
        Text(text);
    }

    /// <summary>A tooltip with several widgets; open it only while <see cref="Hovered"/>.</summary>
    public UiScope TooltipArea()
    {
        // Inside a disabled block the tooltip itself must stay readable.
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Gap(UiSpace.Sm)));
        var shown = ImGui.BeginTooltip();
        if (shown)
            ImGui.PushTextWrapPos(Points(420f));
        return new UiScope(this, UiScope.Kind.Tooltip, shown);
    }

    internal void EndTooltip(bool shown)
    {
        if (shown)
        {
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        ImGui.PopStyleVar(2);
    }

    // ---- drawing helpers -------------------------------------------------------------------------------------

    /// <summary>A color as ImGui packs it, with the current (disabled, fading) opacity.</summary>
    private static uint Color(Vector4 color) => ImGui.GetColorU32(color);

    /// <summary>Height of a text broken into lines of <paramref name="width"/> pixels.</summary>
    internal static float WrappedHeight(UiText text, float width) => ImGui.CalcTextSize(text.Pointer, text.Pointer + text.Length, width).Y;

    private static Vector2 Measure(UiText text) => ImGui.CalcTextSize(text.Pointer, text.Pointer + text.Length);

    private static void DrawText(Vector2 position, uint color, UiText text) => ImGui.GetWindowDrawList().AddText(position, color, text.Pointer, text.Pointer + text.Length);

    /// <summary>Draws one line within <paramref name="width"/>; returns true when it had to be cut.</summary>
    private static bool DrawClipped(Vector2 position, float width, UiText text, float needed, uint color, bool middle)
    {
        // Half a pixel of tolerance: measured widths are fractional, rows are not.
        if (needed <= width + 0.5f)
        {
            DrawText(position, color, text);
            return false;
        }
        UiText dots = "…";
        var room = width - Measure(dots).X;
        var list = ImGui.GetWindowDrawList();
        var start = text.Pointer;
        var head = FitHead(start, text.Length, middle ? room * 0.4f : room, out var headWidth);
        list.AddText(position, color, start, start + head);
        position.X += headWidth;
        DrawText(position, color, dots);
        if (!middle || room <= 0f)
            return true;
        position.X += width - room;
        var tail = FitTail(start, text.Length, room - headWidth);
        list.AddText(position, color, start + tail, start + text.Length);
        return true;
    }

    /// <summary>Number of leading bytes (whole characters) that fit into <paramref name="width"/>.</summary>
    private static int FitHead(byte* text, int length, float width, out float used)
    {
        var low = 0;
        var high = length;
        used = 0f;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            while (middle < high && (text[middle] & 0xC0) == 0x80)
                middle++;
            var size = ImGui.CalcTextSize(text, text + middle).X;
            if (size <= width)
            {
                low = middle;
                used = size;
                continue;
            }
            high = middle - 1;
            while (high > low && (text[high] & 0xC0) == 0x80)
                high--;
        }
        return low;
    }

    /// <summary>Offset of the first byte of the longest end that fits into <paramref name="width"/>.</summary>
    private static int FitTail(byte* text, int length, float width)
    {
        var low = 0;
        var high = length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            while (middle > low && (text[middle] & 0xC0) == 0x80)
                middle--;
            if (ImGui.CalcTextSize(text + middle, text + length).X <= width)
            {
                high = middle;
                continue;
            }
            low = middle + 1;
            while (low < high && (text[low] & 0xC0) == 0x80)
                low++;
        }
        return high;
    }

    /// <summary>Draws an icon centered at a point; <paramref name="points"/> is its em size.</summary>
    private void DrawIcon(UiIcon icon, Vector2 center, float points, uint color)
    {
        if (icon == UiIcon.None)
            return;
        var em = points * Scale;
        var line = em * _fonts.IconRatio;
        UiText glyph = new(0, 1);
        glyph.AppendFormatted(UiIcons.Glyph(icon));
        var position = center - new Vector2(em, line) * 0.5f;
        ImGui.GetWindowDrawList().AddText(_fonts.Icons.Handle, line, new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), color, glyph.Pointer, glyph.Pointer + glyph.Length);
    }

    /// <summary>Hover amount 0..1 of the item drawn last (eased over <c>motion.hover</c>) and whether it is pressed.</summary>
    private float HoverAmount(uint id, out bool pressed)
    {
        pressed = _preview == UiPreview.Pressed || (ImGui.IsItemActive() && ImGui.IsItemHovered());
        var hovered = _preview != UiPreview.None || ImGui.IsItemHovered();
        var target = hovered ? 1f : 0f;
        if (_preview != UiPreview.None)
            return target;
        var amount = ImGui.GetStateStorage().GetFloatRef(id ^ 0x5A17u, 0f);
        var step = Theme.HoverSeconds > 0f ? _deltaSeconds / Theme.HoverSeconds : 1f;
        *amount = target > *amount ? MathF.Min(*amount + step, 1f) : MathF.Max(*amount - step, 0f);
        return *amount;
    }
}
