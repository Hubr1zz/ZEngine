using ZEngine.Tools.Kit;
using ZEngine.UI;

namespace ZEngine.Editor;

/// <summary>What new screens and new controls start with in the 界面 panel.</summary>
internal static class UiTemplates
{
    public const string Options = "选项一 | 选项二";

    /// <summary>An empty layer over the whole window.</summary>
    public static string Blank(string name) => $"""
        # 界面 {name}。写法见 docs/界面格式.md；在编辑器"界面"面板里可以直接改。
        control.root.type = stack

        """;

    /// <summary>The look of the engine's pause menu: darkened picture, a panel in the middle, a title.</summary>
    public static string Menu(string name) => $"""
        # 界面 {name}。写法见 docs/界面格式.md；在编辑器"界面"面板里可以直接改。
        control.root.type = stack
        control.root.background = color.surface.sunken 0.6
        control.root.padding = space.xl

        control.menu.type = column
        control.menu.parent = control.root
        control.menu.anchor = center
        control.menu.width = 360
        control.menu.padding = space.xxl
        control.menu.gap = space.sm
        control.menu.background = color.surface.window 0.94
        control.menu.border = color.border
        control.menu.radius = radius.card
        control.menu.shadow = space.xl

        control.title.type = text
        control.title.parent = control.menu
        control.title.text = 标题
        control.title.font = font.title
        control.title.strong = true
        control.title.margin = 0 0 space.lg 0

        """;

    /// <summary>Properties that make a new control visible and useful at once.</summary>
    /// <param name="parent">The container it goes into.</param>
    public static (string Property, string Value)[] Start(UiControlType type, UiControlType parent)
    {
        (string, string)[] own = type switch
        {
            UiControlType.Text => [("text", "文字")],
            UiControlType.Button => [("text", "按钮")],
            UiControlType.Slider => [("text", "滑条")],
            UiControlType.Toggle => [("text", "开关")],
            UiControlType.Dropdown => [("text", "下拉"), ("options", Options)],
            UiControlType.Image => [("width", "96"), ("height", "96")],
            UiControlType.Column or UiControlType.Row or UiControlType.Grid or UiControlType.Scroll => [("gap", "space.sm")],
            _ => [],
        };
        // In a layered container everything fills the whole area unless told otherwise.
        return parent is UiControlType.Stack or UiControlType.Margin && !UiSchema.IsContainer(type) ? [.. own, ("anchor", "center")] : own;
    }

    public static UiIcon Icon(UiControlType type) => type switch
    {
        UiControlType.Text => UiIcon.Edit,
        UiControlType.Image => UiIcon.Image,
        UiControlType.Button => UiIcon.Play,
        UiControlType.Slider => UiIcon.Tuning,
        UiControlType.Toggle => UiIcon.Check,
        UiControlType.Dropdown => UiIcon.Collapse,
        _ => UiIcon.Folder,
    };
}
