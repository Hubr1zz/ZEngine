using System.Numerics;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>Maps the theme tokens to the ImGui style of the current context; the only place that knows both.</summary>
internal static class ThemeStyle
{
    /// <summary>Writes every color and size for <paramref name="scale"/> (1.5 at 150 %). <paramref name="pristine"/> is the style as ImGui created it.</summary>
    public static unsafe void Apply(UiTheme theme, UiFonts fonts, in ImGuiStyle pristine, float scale)
    {
        var style = ImGui.GetStyle();
        *style.Handle = pristine;
        Sizes(style, theme);
        // Scales what Sizes wrote and the defaults it left alone, rounding to whole pixels.
        style.ScaleAllSizes(scale);
        style.WindowBorderSize = style.PopupBorderSize = style.FrameBorderSize = Line(theme.BorderWidth, scale);
        style.ChildBorderSize = style.TabBarBorderSize = Line(theme.BorderWidth, scale);
        style.TabBarOverlineSize = Line(theme.FocusWidth, scale);
        style.FontSizeBase = theme.FontBody * fonts.LineRatio;
        style.FontScaleDpi = scale;
        style.DisabledAlpha = theme.DisabledOpacity;
        Colors(style, theme);
    }

    /// <summary>A line width in whole pixels, at least one unless it is switched off.</summary>
    public static float Line(float points, float scale) => points <= 0f ? 0f : MathF.Max(1f, MathF.Round(points * scale));

    public static Vector4 Mix(Vector4 from, Vector4 to, float amount) => Vector4.Lerp(from, to, amount);

    private static void Sizes(ImGuiStylePtr style, UiTheme theme)
    {
        style.WindowPadding = new Vector2(theme.SpaceMd, theme.SpaceMd);
        style.FramePadding = new Vector2(theme.SpaceSm, theme.SpaceXs * 0.75f);
        style.ItemSpacing = new Vector2(theme.SpaceSm, theme.SpaceXs * 1.5f);
        style.ItemInnerSpacing = new Vector2(theme.SpaceXs, theme.SpaceXs);
        style.CellPadding = new Vector2(theme.SpaceXs, theme.SpaceXs * 0.5f);
        style.IndentSpacing = theme.SpaceLg;
        style.ScrollbarSize = theme.SpaceMd;
        style.GrabMinSize = theme.SpaceSm;
        style.WindowRounding = style.PopupRounding = theme.RadiusWindow;
        style.ChildRounding = style.FrameRounding = style.GrabRounding = style.TabRounding = theme.RadiusControl;
        style.ScrollbarRounding = theme.RadiusWindow;
        style.WindowTitleAlign = new Vector2(0f, 0.5f);
        style.WindowMenuButtonPosition = ImGuiDir.None;
        style.TabBorderSize = 0f;
    }

    private static void Colors(ImGuiStylePtr style, UiTheme theme)
    {
        var clear = theme.Window with { W = 0f };
        var hover = Mix(theme.Raised, theme.TextPrimary, 0.1f);
        var press = Mix(theme.Raised, theme.Sunken, 0.5f);
        var selected = theme.Accent with { W = 0.28f };
        Set(ImGuiCol.Text, theme.TextPrimary);
        Set(ImGuiCol.TextDisabled, theme.TextMuted);
        Set(ImGuiCol.WindowBg, theme.Window);
        Set(ImGuiCol.ChildBg, clear);
        Set(ImGuiCol.PopupBg, theme.Raised);
        Set(ImGuiCol.Border, theme.Border);
        Set(ImGuiCol.BorderShadow, clear);
        Set(ImGuiCol.FrameBg, theme.Sunken);
        Set(ImGuiCol.FrameBgHovered, Mix(theme.Sunken, theme.TextPrimary, 0.05f));
        Set(ImGuiCol.FrameBgActive, theme.Sunken);
        Set(ImGuiCol.TitleBg, theme.Raised);
        Set(ImGuiCol.TitleBgActive, theme.Raised);
        Set(ImGuiCol.TitleBgCollapsed, theme.Raised);
        Set(ImGuiCol.MenuBarBg, theme.Raised);
        Set(ImGuiCol.ScrollbarBg, clear);
        Set(ImGuiCol.ScrollbarGrab, theme.Border);
        Set(ImGuiCol.ScrollbarGrabHovered, Mix(theme.Border, theme.TextPrimary, 0.2f));
        Set(ImGuiCol.ScrollbarGrabActive, Mix(theme.Border, theme.TextPrimary, 0.35f));
        Set(ImGuiCol.CheckMark, theme.Accent);
        Set(ImGuiCol.SliderGrab, theme.Accent);
        Set(ImGuiCol.SliderGrabActive, theme.Accent);
        Set(ImGuiCol.Button, theme.Raised);
        Set(ImGuiCol.ButtonHovered, hover);
        Set(ImGuiCol.ButtonActive, press);
        Set(ImGuiCol.Header, selected);
        Set(ImGuiCol.HeaderHovered, theme.TextPrimary with { W = 0.1f });
        Set(ImGuiCol.HeaderActive, theme.Accent with { W = 0.4f });
        Set(ImGuiCol.Separator, theme.Border);
        Set(ImGuiCol.SeparatorHovered, theme.Accent);
        Set(ImGuiCol.SeparatorActive, theme.Accent);
        Set(ImGuiCol.ResizeGrip, clear);
        Set(ImGuiCol.ResizeGripHovered, theme.Accent with { W = 0.5f });
        Set(ImGuiCol.ResizeGripActive, theme.Accent);
        Set(ImGuiCol.InputTextCursor, theme.TextPrimary);
        Set(ImGuiCol.Tab, clear);
        Set(ImGuiCol.TabHovered, theme.Raised);
        Set(ImGuiCol.TabSelected, theme.Raised);
        Set(ImGuiCol.TabSelectedOverline, theme.Accent);
        Set(ImGuiCol.TabDimmed, clear);
        Set(ImGuiCol.TabDimmedSelected, theme.Raised);
        Set(ImGuiCol.TabDimmedSelectedOverline, theme.Accent);
        Set(ImGuiCol.PlotLines, theme.Accent);
        Set(ImGuiCol.PlotLinesHovered, theme.Accent);
        Set(ImGuiCol.PlotHistogram, theme.Accent);
        Set(ImGuiCol.PlotHistogramHovered, theme.Accent);
        Set(ImGuiCol.TableHeaderBg, theme.Raised);
        Set(ImGuiCol.TableBorderStrong, theme.Border);
        Set(ImGuiCol.TableBorderLight, theme.Border);
        Set(ImGuiCol.TableRowBg, clear);
        Set(ImGuiCol.TableRowBgAlt, theme.TextPrimary with { W = 0.03f });
        Set(ImGuiCol.TextLink, theme.Accent);
        Set(ImGuiCol.TextSelectedBg, theme.Accent with { W = 0.35f });
        Set(ImGuiCol.TreeLines, theme.Border);
        Set(ImGuiCol.DragDropTarget, theme.Accent);
        Set(ImGuiCol.NavCursor, theme.Accent);
        // Behind a modal (the feedback panel) the frame stays readable: a light veil, the panel sits at the bottom.
        Set(ImGuiCol.ModalWindowDimBg, new Vector4(0f, 0f, 0f, 0.3f));

        void Set(ImGuiCol index, Vector4 color) => style.Colors[(int)index] = color;
    }
}
