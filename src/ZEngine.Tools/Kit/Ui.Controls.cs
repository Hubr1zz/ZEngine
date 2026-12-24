using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Buttons, tabs, groups, dots, notices, progress, empty states and menus.</summary>
public sealed unsafe partial class Ui
{
    private const float IconPoints = 14f;
    private const float StripePoints = 3f;

    // ---- buttons ---------------------------------------------------------------------------------------------

    /// <summary>A button; returns true when clicked. <paramref name="active"/> shows it switched on (a panel it opened).</summary>
    public bool Button(UiText label, UiButtonKind kind = UiButtonKind.Secondary, UiIcon icon = UiIcon.None, UiText tooltip = default, bool active = false)
    {
        var style = ImGui.GetStyle();
        var text = Measure(label);
        var iconWidth = icon == UiIcon.None ? 0f : Points(IconPoints) + Gap(UiSpace.Xs);
        var size = new Vector2(text.X + iconWidth + 2f * style.FramePadding.X, ImGui.GetFrameHeight());
        var clicked = ImGui.InvisibleButton(label.Pointer, size);
        var color = DrawButtonFace(kind, active);
        var min = ImGui.GetItemRectMin();
        if (icon != UiIcon.None)
            DrawIcon(icon, min + new Vector2(style.FramePadding.X + Points(IconPoints) * 0.5f, size.Y * 0.5f), IconPoints, active ? Color(Theme.Accent) : color);
        DrawText(min + new Vector2(style.FramePadding.X + iconWidth, style.FramePadding.Y), color, label);
        Tooltip(tooltip);
        return clicked;
    }

    /// <summary>A square button with only an icon; the tooltip is its name, so it is required.</summary>
    public bool IconButton(UiIcon icon, UiText tooltip, bool active = false, UiTone tone = UiTone.Primary, UiButtonKind kind = UiButtonKind.Quiet)
    {
        var size = ImGui.GetFrameHeight();
        ImGui.PushID(tooltip.Pointer);
        var clicked = ImGui.InvisibleButton("##icon"u8, new Vector2(size));
        var color = DrawButtonFace(kind, active);
        ImGui.PopID();
        if (active)
            color = Color(Theme.Accent);
        else if (tone != UiTone.Primary)
            color = Color(Theme.Tone(tone));
        DrawIcon(icon, ImGui.GetItemRectMin() + new Vector2(size * 0.5f), IconPoints, color);
        Tooltip(tooltip);
        return clicked;
    }

    /// <summary>Background and border of the button drawn last; returns the color for its label.</summary>
    private uint DrawButtonFace(UiButtonKind kind, bool active)
    {
        var hover = HoverAmount(ImGui.GetItemID(), out var pressed);
        var fill = kind switch
        {
            UiButtonKind.Primary => Theme.Accent,
            UiButtonKind.Attention => ThemeStyle.Mix(Theme.Raised, Theme.Warning, 0.22f),
            UiButtonKind.Danger => ThemeStyle.Mix(Theme.Raised, Theme.Error, 0.22f),
            UiButtonKind.Quiet => Theme.Raised with { W = 0f },
            _ => Theme.Raised,
        };
        if (active)
            fill = ThemeStyle.Mix(Theme.Raised, Theme.Accent, 0.22f);
        var lit = ThemeStyle.Mix(fill with { W = 1f }, kind == UiButtonKind.Primary ? Vector4.One : Theme.TextPrimary, 0.12f);
        if (kind == UiButtonKind.Quiet && !active)
            lit = ThemeStyle.Mix(Theme.Raised, Theme.TextPrimary, 0.08f);
        fill = ThemeStyle.Mix(fill, lit, hover);
        if (pressed)
            fill = ThemeStyle.Mix(fill with { W = 1f }, Theme.Sunken, kind == UiButtonKind.Primary ? 0.25f : 0.6f);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var radius = ImGui.GetStyle().FrameRounding;
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, max, Color(fill), radius);
        if (active || kind is not (UiButtonKind.Primary or UiButtonKind.Quiet))
            list.AddRect(min, max, Color(BorderOf(kind, active)), radius, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
        return Color(kind == UiButtonKind.Primary ? Theme.Sunken : Theme.TextPrimary);
    }

    private Vector4 BorderOf(UiButtonKind kind, bool active)
    {
        if (active)
            return Theme.Accent with { W = 0.7f };
        return kind switch
        {
            UiButtonKind.Attention => Theme.Warning with { W = 0.7f },
            UiButtonKind.Danger => Theme.Error with { W = 0.7f },
            _ => Theme.Border,
        };
    }

    // ---- tabs and groups -------------------------------------------------------------------------------------

    /// <summary>A row of tabs; returns true when <paramref name="selected"/> changed. The caller draws the chosen page below.</summary>
    public bool Tabs(UiText id, ref int selected, ReadOnlySpan<string> labels)
    {
        if (!ImGui.BeginTabBar(id.Pointer, ImGuiTabBarFlags.FittingPolicyScroll | ImGuiTabBarFlags.NoTooltip | ImGuiTabBarFlags.DrawSelectedOverline))
            return false;
        var before = selected;
        for (var i = 0; i < labels.Length; i++)
        {
            UiText label = labels[i];
            if (!ImGui.BeginTabItem(label.Pointer))
                continue;
            selected = i;
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
        return selected != before;
    }

    /// <summary>
    /// A collapsible group header over the full width; returns true while open. The state is kept per <paramref name="id"/>
    /// (default: the title) as long as the panel exists.
    /// </summary>
    /// <param name="summary">Short text at the right end: a count, or what is unusual inside.</param>
    /// <param name="forceOpen">Shows the group open without changing its state (search results).</param>
    public bool Group(UiText title, UiText summary = default, UiTone summaryTone = UiTone.Muted, bool defaultOpen = false, bool forceOpen = false, string? id = null)
    {
        var style = ImGui.GetStyle();
        UiText key = id;
        ImGui.PushID(id == null ? title.Pointer : key.Pointer);
        var size = new Vector2(MathF.Max(AvailableWidth, 1f), ImGui.GetFrameHeight());
        var clicked = ImGui.InvisibleButton("##group"u8, size);
        var itemId = ImGui.GetItemID();
        var state = ImGui.GetStateStorage().GetIntRef(itemId, defaultOpen ? 1 : 0);
        if (clicked)
            *state = *state == 0 ? 1 : 0;
        var open = forceOpen || *state != 0;
        var hover = HoverAmount(itemId, out _);
        ImGui.PopID();

        var min = ImGui.GetItemRectMin();
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, min + size, Color(ThemeStyle.Mix(Theme.Raised, Theme.TextPrimary, 0.07f * hover)), style.FrameRounding);
        var arrow = Points(10f);
        DrawIcon(open ? UiIcon.Collapse : UiIcon.Expand, min + new Vector2(style.FramePadding.X + arrow * 0.5f, size.Y * 0.5f), 10f, Color(Theme.TextSecondary));
        var left = style.FramePadding.X + arrow + Gap(UiSpace.Sm);
        var summaryWidth = summary.IsEmpty ? 0f : Measure(summary).X;
        if (!summary.IsEmpty)
            DrawText(new Vector2(min.X + size.X - summaryWidth - style.FramePadding.X, min.Y + style.FramePadding.Y), Color(Theme.Tone(summaryTone)), summary);
        ImGui.PushFont(_fonts.Strong, 0f);
        DrawClipped(min + new Vector2(left, style.FramePadding.Y), size.X - left - summaryWidth - 2f * style.FramePadding.X, title, Measure(title).X, Color(Theme.TextPrimary), false);
        ImGui.PopFont();
        return open;
    }

    // ---- status ----------------------------------------------------------------------------------------------

    /// <summary>A small state dot with its explanation on hover; <paramref name="hollow"/> for a state that is fading out or unknown.</summary>
    public void Dot(UiTone tone, UiText tooltip, bool hollow = false)
    {
        var size = ImGui.GetTextLineHeight();
        var offset = new Vector2(0f, TakeFieldOffset());
        ImGui.Dummy(new Vector2(MathF.Round(size * 0.7f), size));
        DrawDot((ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f + offset, Points(4f), Color(Theme.Tone(tone)), hollow);
        Tooltip(tooltip);
    }

    /// <summary>A dot on the top right corner of the widget drawn last (a toolbar button whose panel has something going on).</summary>
    public void Badge(Vector4 color, bool hollow = false)
    {
        var corner = new Vector2(ImGui.GetItemRectMax().X, ImGui.GetItemRectMin().Y) + new Vector2(-Points(5f), Points(5f));
        ImGui.GetWindowDrawList().AddCircleFilled(corner, Points(4.5f), Color(Theme.Window));
        DrawDot(corner, Points(3f), Color(color), hollow);
    }

    private void DrawDot(Vector2 center, float radius, uint color, bool hollow)
    {
        var list = ImGui.GetWindowDrawList();
        if (hollow)
            list.AddCircle(center, radius, color, 0, ThemeStyle.Line(Theme.FocusWidth, Scale));
        else
            list.AddCircleFilled(center, radius, color);
    }

    private static UiIcon IconOf(UiTone tone) => tone switch
    {
        UiTone.Success => UiIcon.Success,
        UiTone.Warning => UiIcon.Warning,
        UiTone.Error => UiIcon.Error,
        _ => UiIcon.Info,
    };

    /// <summary>
    /// A message across the panel: tinted, with a stripe and an icon for its tone. Put it above what it is about. Returns
    /// true when its <paramref name="action"/> (one button at the right) was clicked.
    /// </summary>
    public bool Notice(UiTone tone, UiText text, UiText action = default)
    {
        var style = ImGui.GetStyle();
        var color = Theme.Tone(tone);
        var padding = Gap(UiSpace.Sm);
        var width = MathF.Max(AvailableWidth, 1f);
        var left = Points(StripePoints) + padding + Points(IconPoints) + padding;
        var actionWidth = action.IsEmpty ? 0f : Measure(action).X + 2f * style.FramePadding.X + padding;
        var textWidth = MathF.Max(width - left - actionWidth - padding, Points(40f));
        var textSize = ImGui.CalcTextSize(text.Pointer, text.Pointer + text.Length, textWidth);
        var height = MathF.Max(textSize.Y + 2f * Gap(UiSpace.Xs), action.IsEmpty ? 0f : ImGui.GetFrameHeight() + 2f * Gap(UiSpace.Xs));
        var min = ImGui.GetCursorScreenPos();
        var start = ImGui.GetCursorPos();
        var max = min + new Vector2(width, height);
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, max, Color(ThemeStyle.Mix(Theme.Window, color, 0.14f)), style.FrameRounding);
        list.AddRectFilled(min, max with { X = min.X + Points(StripePoints) }, Color(color), style.FrameRounding, ImDrawFlags.RoundCornersLeft);
        var line = ImGui.GetTextLineHeight();
        var top = min.Y + MathF.Round((height - textSize.Y) * 0.5f);
        DrawIcon(IconOf(tone), new Vector2(min.X + Points(StripePoints) + padding + Points(IconPoints) * 0.5f, top + line * 0.5f), IconPoints, Color(color));
        list.AddText(ImGui.GetFont().Handle, ImGui.GetFontSize(), new Vector2(min.X + left, top), Color(Theme.TextPrimary), text.Pointer, text.Pointer + text.Length, textWidth);
        var clicked = false;
        if (!action.IsEmpty)
        {
            ImGui.SetCursorPos(start + new Vector2(width - actionWidth, MathF.Round((height - ImGui.GetFrameHeight()) * 0.5f)));
            clicked = Button(action);
            ImGui.SetCursorPos(start);
        }
        ImGui.Dummy(new Vector2(width, height));
        return clicked;
    }

    /// <summary>A read-only bar 0..1 with its name left and its value right.</summary>
    /// <param name="color">A data color of the theme, default the accent.</param>
    public void Meter(UiText label, float value, UiText valueText, Vector4? color = null, UiText tooltip = default)
    {
        using (Block())
        {
            var width = MathF.Max(AvailableWidth, 1f);
            var min = ImGui.GetCursorScreenPos();
            var line = ImGui.GetTextLineHeight();
            var bar = Points(4f);
            ImGui.Dummy(new Vector2(width, line + Gap(UiSpace.Xs) + bar));
            var valueWidth = Measure(valueText).X;
            DrawClipped(min, width - valueWidth - Gap(UiSpace.Sm), label, Measure(label).X, Color(Theme.TextSecondary), false);
            DrawText(min + new Vector2(width - valueWidth, 0f), Color(Theme.TextPrimary), valueText);
            var track = min + new Vector2(0f, line + Gap(UiSpace.Xs));
            var list = ImGui.GetWindowDrawList();
            list.AddRectFilled(track, track + new Vector2(width, bar), Color(Theme.Sunken), bar * 0.5f);
            var filled = MathF.Round(width * Math.Clamp(value, 0f, 1f));
            if (filled > 0f)
                list.AddRectFilled(track, track + new Vector2(filled, bar), Color(color ?? Theme.Accent), bar * 0.5f);
        }
        Tooltip(tooltip);
    }

    /// <summary>What an area shows when it has nothing: icon, one sentence, and the next step as a button. Returns true when that was clicked.</summary>
    public bool EmptyState(UiIcon icon, UiText text, UiText action = default)
    {
        var region = ImGui.GetContentRegionAvail();
        var wrap = MathF.Max(MathF.Min(region.X, Points(320f)), 1f);
        var size = ImGui.CalcTextSize(text.Pointer, text.Pointer + text.Length, wrap);
        var iconSize = Points(28f);
        var buttonHeight = action.IsEmpty ? 0f : ImGui.GetFrameHeight() + Gap(UiSpace.Md);
        var height = iconSize + Gap(UiSpace.Sm) + size.Y + buttonHeight;
        var origin = ImGui.GetCursorPos();
        var margin = Gap(UiSpace.Lg);
        // Centered in a tall area, right below the contents otherwise.
        var top = origin.Y + MathF.Max(margin, MathF.Round((MathF.Min(region.Y, Points(360f)) - height) * 0.5f));
        ImGui.SetCursorPos(new Vector2(origin.X, top));
        var screen = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(region.X, iconSize + Gap(UiSpace.Sm) + size.Y));
        DrawIcon(icon, screen + new Vector2(region.X * 0.5f, iconSize * 0.5f), 28f, Color(Theme.TextMuted with { W = 0.7f }));
        var position = new Vector2(screen.X + MathF.Round((region.X - size.X) * 0.5f), screen.Y + iconSize + Gap(UiSpace.Sm));
        ImGui.GetWindowDrawList().AddText(ImGui.GetFont().Handle, ImGui.GetFontSize(), position, Color(Theme.TextSecondary), text.Pointer, text.Pointer + text.Length, wrap);
        if (action.IsEmpty)
        {
            Space(UiSpace.Lg);
            return false;
        }
        Space(UiSpace.Sm);
        var width = Measure(action).X + 2f * ImGui.GetStyle().FramePadding.X;
        ImGui.SetCursorPosX(origin.X + MathF.Round((region.X - width) * 0.5f));
        var clicked = Button(action);
        Space(UiSpace.Lg);
        return clicked;
    }

    /// <summary>Shows an image at <paramref name="size"/> pixels.</summary>
    public void Image(UiImage image, Vector2 size) => ImGui.Image(image.Texture, size);

    /// <summary>The place of an image that does not exist: a frame with a short text.</summary>
    public void MissingImage(Vector2 size, UiText text)
    {
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);
        var list = ImGui.GetWindowDrawList();
        var radius = ImGui.GetStyle().FrameRounding;
        list.AddRectFilled(min, min + size, Color(Theme.Sunken), radius);
        list.AddRect(min, min + size, Color(Theme.Border), radius, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
        DrawText(min + (size - Measure(text)) * 0.5f, Color(Theme.TextMuted), text);
    }

    // ---- menus -----------------------------------------------------------------------------------------------

    /// <summary>A button that opens a menu below it. Draw <see cref="MenuItem"/>s while the result is visible.</summary>
    public UiScope Menu(UiText label, UiIcon icon = UiIcon.None, UiText tooltip = default)
    {
        UiText popup = $"##menu.{label}";
        if (Button(label, UiButtonKind.Quiet, icon, tooltip))
            ImGui.OpenPopup(popup.Pointer);
        ImGui.SetNextWindowPos(new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y + Gap(UiSpace.Xs)));
        var open = BeginMenuPopup(popup);
        return new UiScope(this, UiScope.Kind.Popup, open);
    }

    /// <param name="shortcut">Keys shown at the right; the caller handles them.</param>
    public bool MenuItem(UiText label, bool selected = false, bool enabled = true, UiText shortcut = default) => ImGui.MenuItem(label.Pointer, shortcut.Pointer, selected, enabled);

    private bool BeginMenuPopup(UiText id)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Gap(UiSpace.Sm)));
        var open = BeginPopup(id);
        ImGui.PopStyleVar();
        return open;
    }

    private bool BeginPopup(UiText id)
    {
        if (!ImGui.BeginPopup(id.Pointer))
            return false;
        CloseOnEscape();
        return true;
    }

    /// <summary>ImGui closes popups with Esc only with keyboard navigation, which the tools keep off (arrow keys play the game).</summary>
    private void CloseOnEscape()
    {
        if (EscapePressed)
            ImGui.CloseCurrentPopup();
    }
}

/// <summary>A picture uploaded for <see cref="Ui.Image"/>.</summary>
public readonly struct UiImage
{
    internal UiImage(ImTextureRef texture)
    {
        Texture = texture;
    }

    internal ImTextureRef Texture { get; }
}
