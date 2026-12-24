using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Panels, the toolbar, toasts, modals, scroll areas and tables.</summary>
public sealed unsafe partial class Ui
{
    private readonly Dictionary<string, float> _placedScales = new(StringComparer.Ordinal);

    private const ImGuiWindowFlags OverlayFlags = ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav;

    /// <summary>A titled panel with a close button, which sets <paramref name="open"/> to false. Draws nothing while it is false.</summary>
    /// <param name="id">Stable name; the title may change.</param>
    public UiScope Panel(string id, UiText title, ref bool open, in UiPlacement placement)
    {
        if (!open)
            return default;
        var flags = ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing;
        if (placement.Pinned)
            flags |= ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove;
        // A new display scale places the panel again: sizes in pixels of the old scale do not fit anymore.
        var settled = _placedScales.TryGetValue(id, out var placedScale) && placedScale == Scale;
        _placedScales[id] = Scale;
        Place(placement, settled && !placement.Pinned ? ImGuiCond.FirstUseEver : ImGuiCond.Always);
        ImGui.SetNextWindowSizeConstraints(new Vector2(Points(200f), Points(80f)), new Vector2(float.MaxValue));
        ImGui.PushFont(_fonts.Strong, 0f);
        UiText name = $"{title}###{id}";
        var visible = ImGui.Begin(name.Pointer, ref open, flags);
        ImGui.PopFont();
        return new UiScope(this, UiScope.Kind.Window, visible);
    }

    /// <summary>The borderless strip of tools at the top left of the view; fits its contents.</summary>
    internal UiScope Toolbar(string id)
    {
        Place(new UiPlacement(UiAnchor.TopLeft, 0f, 0f), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(Theme.OverlayOpacity);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Gap(UiSpace.Xs) * 1.5f));
        UiText name = id;
        var visible = ImGui.Begin(name.Pointer, OverlayFlags);
        ImGui.PopStyleVar();
        return new UiScope(this, UiScope.Kind.Window, visible);
    }

    /// <summary>
    /// A message at the bottom right of the view with a stripe in the color of its tone, for things that happened while the
    /// human was looking elsewhere. Success fades by itself (<see cref="NoticeOpacity"/>), errors stay until resolved.
    /// </summary>
    /// <param name="interactive">False lets the mouse through to the picture.</param>
    /// <param name="anchor">Another corner for read-outs that stay, so they do not cover messages.</param>
    public UiScope Toast(string id, UiTone tone, float opacity = 1f, bool interactive = false, UiAnchor anchor = UiAnchor.BottomRight)
    {
        Place(new UiPlacement(anchor, 0f, 0f), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(Theme.OverlayOpacity);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, Math.Clamp(opacity, 0f, 1f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, ThemeStyle.Mix(Theme.Window, Theme.Tone(tone), 0.08f));
        UiText name = id;
        var visible = ImGui.Begin(name.Pointer, interactive ? OverlayFlags : OverlayFlags | ImGuiWindowFlags.NoInputs);
        ImGui.PopStyleColor();
        if (!visible)
            return new UiScope(this, UiScope.Kind.WrappedWindow, false);
        var min = ImGui.GetWindowPos();
        ImGui.GetWindowDrawList().AddRectFilled(min, min + ImGui.GetWindowSize() with { X = Points(StripePoints) }, Color(Theme.Tone(tone)), ImGui.GetStyle().WindowRounding, ImDrawFlags.RoundCornersLeft);
        // A narrow view narrows the toast instead of pushing it off the left edge.
        var view = ImGui.GetMainViewport().WorkSize.X - 2f * Gap(UiSpace.Sm) - 2f * ImGui.GetStyle().WindowPadding.X;
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + MathF.Min(Points(480f), view));
        return new UiScope(this, UiScope.Kind.WrappedWindow);
    }

    internal void EndNoticeWindow(bool shown)
    {
        if (shown)
            ImGui.PopTextWrapPos();
        ImGui.End();
        ImGui.PopStyleVar();
    }

    /// <summary>Opacity of a notice <paramref name="age"/> seconds after it appeared: full, then fading, then 0 (do not draw it anymore).</summary>
    public float NoticeOpacity(double age)
    {
        var fading = age - Theme.NoticeHoldSeconds;
        if (fading <= 0)
            return 1f;
        return Theme.NoticeFadeSeconds <= 0f ? 0f : Math.Clamp(1f - (float)fading / Theme.NoticeFadeSeconds, 0f, 1f);
    }

    /// <summary>A panel that takes all input until it is closed. Call <see cref="OpenModal"/> once before; <paramref name="open"/> turns false when it was closed.</summary>
    public UiScope Modal(string id, UiText title, ref bool open, in UiPlacement placement)
    {
        Place(placement, ImGuiCond.Always);
        ImGui.PushFont(_fonts.Strong, 0f);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, Theme.Window);
        UiText name = $"{title}###{id}";
        var visible = ImGui.BeginPopupModal(name.Pointer, ref open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleColor();
        ImGui.PopFont();
        open &= visible;
        return new UiScope(this, UiScope.Kind.Popup, visible);
    }

    /// <summary>Opens the <see cref="Modal"/> of this id.</summary>
    public void OpenModal(string id)
    {
        UiText name = $"###{id}";
        ImGui.OpenPopup(name.Pointer);
    }

    /// <summary>Closes the modal or menu being drawn.</summary>
    public void CloseModal() => ImGui.CloseCurrentPopup();

    /// <summary>A part that scrolls by itself; height 0 takes the rest of the panel.</summary>
    public UiScope Scroll(UiText id, float heightPoints = 0f)
    {
        var visible = ImGui.BeginChild(id.Pointer, new Vector2(0f, Points(heightPoints)));
        return new UiScope(this, UiScope.Kind.Child, visible);
    }

    /// <summary>
    /// A table with a header row; fill it with <see cref="NextCell"/>. It takes the rest of the panel and scrolls (when every
    /// column has a width also sideways, instead of squeezing them), or with <paramref name="scroll"/> off it is as tall as
    /// its rows.
    /// </summary>
    public UiScope Table(string id, ReadOnlySpan<UiColumn> columns, bool scroll = true)
    {
        UiText name = id;
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;
        if (scroll)
            flags |= ImGuiTableFlags.ScrollY;
        if (scroll && AllFixed(columns))
            flags ^= ImGuiTableFlags.ScrollX | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.SizingFixedFit;
        var visible = ImGui.BeginTable(name.Pointer, columns.Length, flags, Vector2.Zero);
        if (!visible)
            return new UiScope(this, UiScope.Kind.Table, false);
        foreach (var column in columns)
        {
            UiText title = column.Title;
            ImGui.TableSetupColumn(title.Pointer, column.Width > 0f ? ImGuiTableColumnFlags.WidthFixed : ImGuiTableColumnFlags.WidthStretch, column.Width > 0f ? Points(column.Width) : 1f);
        }
        if (scroll)
            ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.TextSecondary);
        ImGui.TableHeadersRow();
        ImGui.PopStyleColor();
        return new UiScope(this, UiScope.Kind.Table);
    }

    private static bool AllFixed(ReadOnlySpan<UiColumn> columns)
    {
        foreach (var column in columns)
        {
            if (column.Width <= 0f)
                return false;
        }
        return true;
    }

    /// <summary>Moves to the next cell of the table, starting a new row after the last column; false when it is scrolled out of view.</summary>
    public bool NextCell() => ImGui.TableNextColumn();

    /// <summary>Text that opens and closes the lines below it (one long text in a table cell); returns true while open.</summary>
    public bool Expander(UiText text, UiText id)
    {
        ImGui.PushID(id.Pointer);
        var state = ImGui.GetStateStorage().GetIntRef(ImGui.GetID("##expander"u8), 0);
        var line = ImGui.GetTextLineHeight();
        var arrow = line * 0.8f;
        var width = MathF.Max(AvailableWidth, 1f);
        var textWidth = MathF.Max(width - arrow, 1f);
        var size = ImGui.CalcTextSize(text.Pointer, text.Pointer + text.Length, textWidth);
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##toggle"u8, new Vector2(width, size.Y)))
            *state = *state == 0 ? 1 : 0;
        var color = Color(ImGui.IsItemHovered() ? Theme.Accent : Theme.TextPrimary);
        DrawIcon(*state != 0 ? UiIcon.Collapse : UiIcon.Expand, min + new Vector2(arrow * 0.4f, line * 0.5f), 9f, color);
        ImGui.GetWindowDrawList().AddText(ImGui.GetFont().Handle, ImGui.GetFontSize(), min + new Vector2(arrow, 0f), color, text.Pointer, text.Pointer + text.Length, textWidth);
        ImGui.PopID();
        return *state != 0;
    }

    private void Place(in UiPlacement placement, ImGuiCond condition)
    {
        var viewport = ImGui.GetMainViewport();
        var margin = Gap(UiSpace.Sm);
        var pivot = placement.Anchor switch
        {
            UiAnchor.TopLeft => new Vector2(0f, 0f),
            UiAnchor.TopRight => new Vector2(1f, 0f),
            UiAnchor.BottomCenter => new Vector2(0.5f, 1f),
            UiAnchor.BottomRight => new Vector2(1f, 1f),
            UiAnchor.BottomLeft => new Vector2(0f, 1f),
            _ => new Vector2(0.5f, 0.5f),
        };
        var inner = viewport.WorkSize - new Vector2(2f * margin);
        // Offsets move away from the anchored edge.
        var direction = new Vector2(pivot.X > 0.75f ? -1f : 1f, pivot.Y > 0.75f ? -1f : 1f);
        var offset = new Vector2(Points(placement.Offset.X), Points(placement.Offset.Y)) * direction;
        var position = viewport.WorkPos + new Vector2(margin) + inner * pivot + offset;
        ImGui.SetNextWindowPos(new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), condition, pivot);
        if (placement.Width <= 0f && placement.Height <= 0f)
            return;
        // Never larger than the view, whatever the window size and scale.
        var room = new Vector2(inner.X, inner.Y - MathF.Abs(offset.Y));
        var width = placement.Width <= 0f ? 0f : MathF.Min(Points(placement.Width), room.X);
        var height = placement.Height <= 0f ? 0f : MathF.Min(Points(placement.Height), room.Y);
        ImGui.SetNextWindowSize(new Vector2(width, height), condition);
    }
}
