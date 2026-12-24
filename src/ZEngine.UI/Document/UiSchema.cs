namespace ZEngine.UI;

/// <summary>What a control is: how it places its children, or what it shows.</summary>
public enum UiControlType
{
    Column,
    Row,
    Grid,
    Margin,
    Stack,
    Scroll,
    Text,
    Image,
    Button,
    Slider,
    Toggle,
    Dropdown,
}

/// <summary>How the text of a property is read, and which field the editor shows for it.</summary>
public enum UiValueKind
{
    Type,
    Parent,
    Flag,
    Number,

    /// <summary>Points, as a number or a token such as <c>space.md</c>.</summary>
    Size,

    /// <summary>One, two (vertical horizontal) or four (top right bottom left) sizes.</summary>
    Insets,

    /// <summary>A color token or <c>rrggbb</c>, optionally followed by an opacity; or <c>none</c>.</summary>
    Color,
    Text,
    Choice,

    /// <summary>Choices separated by <c>|</c>.</summary>
    Options,

    /// <summary>A picture file, relative to the repository root.</summary>
    Image,

    /// <summary>A player setting (<see cref="UiSettings"/>) the control shows and changes.</summary>
    Setting,

    /// <summary>The name of another <c>.ui</c> file, without folder and extension.</summary>
    Screen,
}

/// <summary>One property a <c>.ui</c> file can set on a control; the only list of them, used by the parser, the editor and the docs.</summary>
/// <param name="Default">The value of a control that does not set it.</param>
/// <param name="Group">Heading in the editor.</param>
/// <param name="Types">Control types that have it; empty for all.</param>
/// <param name="ParentTypes">Only used inside these containers; empty for all.</param>
/// <param name="Choices">For <see cref="UiValueKind.Choice"/>: the words and what the editor calls them.</param>
public sealed record UiProperty(string Key, string Label, string Hint, UiValueKind Kind, string Default, string Group, UiControlType[] Types, UiControlType[] ParentTypes, (string Word, string Label)[] Choices)
{
    /// <summary>Start of the tokens the editor offers for a size, such as <c>space.</c>; empty when it usually is a plain number.</summary>
    public string Tokens { get; init; } = "";

    /// <summary>Whether a control of <paramref name="type"/> has this property.</summary>
    public bool AppliesTo(UiControlType type) => Types.Length == 0 || Types.AsSpan().Contains(type);

    /// <summary>Whether it does something for a child of a <paramref name="parent"/> (null for the root).</summary>
    public bool AppliesIn(UiControlType? parent) => ParentTypes.Length == 0 || parent is { } type && ParentTypes.AsSpan().Contains(type);
}

/// <summary>The control types and properties of the <c>.ui</c> format (<c>docs/界面格式.md</c>).</summary>
public static class UiSchema
{
    private const string Space = "space.";
    private const string Layout = "布局";
    private const string Look = "外观";
    private const string Content = "内容";
    private const string Behaviour = "行为";

    private static readonly UiControlType[] _containers = [UiControlType.Column, UiControlType.Row, UiControlType.Grid, UiControlType.Margin, UiControlType.Stack, UiControlType.Scroll];
    private static readonly UiControlType[] _lines = [UiControlType.Column, UiControlType.Row, UiControlType.Scroll];
    private static readonly UiControlType[] _layered = [UiControlType.Stack, UiControlType.Margin];
    private static readonly UiControlType[] _values = [UiControlType.Slider, UiControlType.Toggle, UiControlType.Dropdown];
    private static readonly UiControlType[] _texts = [UiControlType.Text, UiControlType.Button];

    /// <summary>Type names as written in the file, in the order of <see cref="UiControlType"/>, and what the editor calls them.</summary>
    public static IReadOnlyList<(string Word, string Label)> Types { get; } = [("column", "竖排"), ("row", "横排"), ("grid", "网格"), ("margin", "边距"), ("stack", "层叠"), ("scroll", "滚动"), ("text", "文字"), ("image", "图片"), ("button", "按钮"), ("slider", "滑条"), ("toggle", "开关"), ("dropdown", "下拉")];

    public static IReadOnlyList<UiProperty> Properties { get; } =
    [
        Property("type", "类型", "控件种类", UiValueKind.Type, "", "", []),
        Property("parent", "父控件", "放在哪个容器里；最外层的控件不写", UiValueKind.Parent, "", "", []),
        Property("text", "文字", "显示的文字。\\n 换行；不能含 #", UiValueKind.Text, "", Content, [.. _texts, .. _values]),
        Property("image", "图片", "图片文件，路径相对仓库根", UiValueKind.Image, "", Content, [UiControlType.Image]),
        Property("action", "点击后", "点击按钮后做什么", UiValueKind.Choice, "none", Behaviour, [UiControlType.Button]) with { Choices = [("none", "无"), ("open", "打开另一个界面"), ("back", "返回"), ("resume", "继续游戏"), ("quit", "退出游戏")] },
        Property("target", "打开的界面", "“打开另一个界面”要打开的 .ui 文件名，不带扩展名", UiValueKind.Screen, "", Behaviour, [UiControlType.Button]),
        Property("setting", "绑定设置", "显示并修改哪一项玩家设置；不绑定时只是界面上的值", UiValueKind.Setting, "", Behaviour, _values),
        Property("value", "初始值", "没有绑定设置时的初始值；开关是 0 或 1，下拉是第几项（从 0 起）", UiValueKind.Number, "0", Behaviour, _values),
        Property("min", "最小值", "没有绑定设置时的范围", UiValueKind.Number, "0", Behaviour, [UiControlType.Slider]),
        Property("max", "最大值", "没有绑定设置时的范围", UiValueKind.Number, "1", Behaviour, [UiControlType.Slider]),
        Property("step", "步长", "没有绑定设置时，按一次左右键改多少", UiValueKind.Number, "0.1", Behaviour, [UiControlType.Slider]),
        Property("options", "选项", "没有绑定设置时的选项，用 | 分开", UiValueKind.Options, "", Behaviour, [UiControlType.Dropdown]),
        Property("visible", "可见", "关掉后不显示，也不占位置", UiValueKind.Flag, "true", Layout, []),
        Property("width", "宽", "固定宽度；0 表示由内容和容器决定。放不下时自动收窄", UiValueKind.Size, "0", Layout, []),
        Property("height", "高", "固定高度；0 表示由内容和容器决定", UiValueKind.Size, "0", Layout, []),
        Property("min_width", "最小宽", "至少这么宽", UiValueKind.Size, "0", Layout, []),
        Property("max_width", "最大宽", "至多这么宽；0 表示不限", UiValueKind.Size, "0", Layout, []),
        Property("min_height", "最小高", "至少这么高", UiValueKind.Size, "0", Layout, []),
        Property("max_height", "最大高", "至多这么高；0 表示不限", UiValueKind.Size, "0", Layout, []),
        Property("grow", "占剩余空间", "按比例分掉容器剩下的空间；0 表示不分", UiValueKind.Number, "0", Layout, []) with { ParentTypes = _lines },
        Property("align", "对齐", "在容器另一个方向上的位置；auto 跟随容器", UiValueKind.Choice, "auto", Layout, []) with { ParentTypes = [.. _lines, UiControlType.Grid], Choices = [("auto", "跟随容器"), ("fill", "撑满"), ("start", "靠前"), ("center", "居中"), ("end", "靠后")] },
        Property("anchor", "锚点", "贴在容器的哪里；fill 铺满", UiValueKind.Choice, "fill", Layout, []) with { ParentTypes = _layered, Choices = [("fill", "铺满"), ("center", "正中"), ("top", "上"), ("bottom", "下"), ("left", "左"), ("right", "右"), ("top_left", "左上"), ("top_right", "右上"), ("bottom_left", "左下"), ("bottom_right", "右下"), ("top_wide", "顶部整行"), ("bottom_wide", "底部整行"), ("left_wide", "左侧整列"), ("right_wide", "右侧整列")] },
        Property("margin", "外边距", "和容器边、相邻控件的距离", UiValueKind.Insets, "0", Layout, []) with { Tokens = Space },
        Property("padding", "内边距", "边框到内容的距离", UiValueKind.Insets, "0", Layout, _containers) with { Tokens = Space },
        Property("gap", "间隔", "子控件之间的距离", UiValueKind.Size, "0", Layout, [.. _lines, UiControlType.Grid]) with { Tokens = Space },
        Property("columns", "列数", "网格有几列，各列等宽", UiValueKind.Number, "2", Layout, [UiControlType.Grid]),
        Property("align_items", "子控件对齐", "子控件在另一个方向上的位置", UiValueKind.Choice, "fill", Layout, [.. _lines, UiControlType.Grid]) with { Choices = [("fill", "撑满"), ("start", "靠前"), ("center", "居中"), ("end", "靠后")] },
        Property("justify", "整体位置", "空间有剩余时，子控件整体放在哪里", UiValueKind.Choice, "start", Layout, [UiControlType.Column, UiControlType.Row]) with { Choices = [("start", "靠前"), ("center", "居中"), ("end", "靠后"), ("spread", "两端分开")] },
        Property("font", "字号", "数字，或 font.body 这样的 token", UiValueKind.Size, "font.body", Look, [.. _texts, .. _values]) with { Tokens = "font." },
        Property("strong", "粗体", "用样式文本里的粗体字体", UiValueKind.Flag, "false", Look, _texts),
        Property("color", "文字颜色", "颜色 token 或 rrggbb，后面可加不透明度", UiValueKind.Color, "color.text.primary", Look, [UiControlType.Text]),
        Property("text_align", "文字对齐", "文字在控件里的左右位置", UiValueKind.Choice, "start", Look, _texts) with { Choices = [("start", "左"), ("center", "中"), ("end", "右")] },
        Property("wrap", "自动换行", "关掉后放不下的文字以省略号结尾", UiValueKind.Flag, "true", Look, [UiControlType.Text]),
        Property("fit", "图片铺法", "图片和控件比例不同时怎么办", UiValueKind.Choice, "contain", Look, [UiControlType.Image]) with { Choices = [("contain", "完整显示"), ("cover", "裁切铺满"), ("stretch", "拉伸")] },
        Property("slice", "九宫格边", "图片四角不拉伸的宽度（图片像素），用来做边框；0 表示不切", UiValueKind.Number, "0", Look, [UiControlType.Image]),
        Property("tint", "图片着色", "和图片相乘的颜色", UiValueKind.Color, "ffffff", Look, [UiControlType.Image]),
        Property("background", "背景", "颜色 token 或 rrggbb，后面可加不透明度；none 没有", UiValueKind.Color, "none", Look, [.. _containers, UiControlType.Text]),
        Property("border", "描边", "描边颜色；none 没有", UiValueKind.Color, "none", Look, [.. _containers, UiControlType.Text]),
        Property("radius", "圆角", "背景和图片的圆角", UiValueKind.Size, "0", Look, [.. _containers, UiControlType.Text, UiControlType.Image]) with { Tokens = "radius." },
        Property("shadow", "阴影", "背景下面阴影的大小；0 没有", UiValueKind.Size, "0", Look, _containers) with { Tokens = Space },
    ];

    /// <summary>The property named <paramref name="key"/>, or null.</summary>
    public static UiProperty? Find(string key)
    {
        foreach (var property in Properties)
        {
            if (property.Key == key)
                return property;
        }
        return null;
    }

    public static bool IsContainer(UiControlType type) => type <= UiControlType.Scroll;

    /// <summary>The word of a type in the file.</summary>
    public static string Word(UiControlType type) => Types[(int)type].Word;

    internal static bool TryParseType(string word, out UiControlType type)
    {
        for (var i = 0; i < Types.Count; i++)
        {
            type = (UiControlType)i;
            if (Types[i].Word == word)
                return true;
        }
        type = default;
        return false;
    }

    private static UiProperty Property(string key, string label, string hint, UiValueKind kind, string fallback, string group, UiControlType[] types) => new(key, label, hint, kind, fallback, group, types, [], []);
}
