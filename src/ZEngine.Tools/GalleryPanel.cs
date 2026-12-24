#if DEBUG
using System.Numerics;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// 帮助 &gt; 组件样张 (<c>引擎内表现设计.md</c> 第 23 条): every widget of the kit live, every state side by side, and the theme
/// tokens with their measured contrast. The values here are only for trying the widgets; nothing is saved.
/// </summary>
internal sealed class GalleryPanel
{
    private const float StateWidth = 156f;

    private static readonly string[] _pages = ["元件", "状态", "设计 token"];
    private static readonly string[] _shapes = ["圆形", "方形", "很长的选项名用来看截断与下拉列表的宽度"];
    private static readonly string[] _sampleTabs = ["常规", "材质", "物理"];
    private static readonly string[] _stateNames = ["正常", "悬浮", "按下", "禁用", "出错"];
    private static readonly UiColumn[] _stateColumns = [new("元件", 92f), new("正常", StateWidth), new("悬浮", StateWidth), new("按下", StateWidth), new("禁用", StateWidth), new("出错", StateWidth)];
    private static readonly UiColumn[] _colorColumns = [new("颜色", 64f), new("键", 180f), new("最低对比度", 96f), new("用途")];
    private static readonly Vector2[] _defaultCurve = [new(0f, 0f), new(0.35f, 0.75f), new(1f, 1f)];
    private static readonly UiIcon[] _icons = Enum.GetValues<UiIcon>();
    private static readonly string[] _iconNames = Enum.GetNames<UiIcon>();

    private static readonly string[] _path = ["room", "lamp"];
    private static readonly string[] _tiles = ["盒子", "lamp_wall_rusty_variant_03", "太阳"];
    private static readonly UiIcon[] _tileIcons = [UiIcon.Cube, UiIcon.Prefab, UiIcon.Sun];

    private readonly SampleAssets _assets = new();
    private readonly List<Vector2> _curve = [.. _defaultCurve];
    private readonly List<UiMapBox> _mapBoxes = [];
    private readonly List<UiMapMark> _mapMarks = [];
    private readonly UiInput _search = new();
    private int _page;
    private int _tab;
    private float _speed = 4.2f;
    private float _opacity = 0.65f;
    private int _count = 3;
    private Vector2 _tiling = new(2f, 1f);
    private Vector3 _position = new(12.5f, 0.85f, -3.25f);
    private Vector3 _light = new(1f, 0.72f, 0.42f);
    private int _shape;
    private UiAnchor _corner = UiAnchor.TopRight;
    private bool _shadows = true;
    private string _name = "壁灯 01";
    private string? _mesh = "mesh.lamp_wall";
    private string? _missingMesh = "mesh.renamed_long_ago";
    private UiMark _tunedMark = UiMark.Tuned;
    private UiMark _aiMark = UiMark.AiChanged;
    private UiTone _toastTone;
    private double? _toastSince;
    private bool _toastPending;
    private bool _treeOpen = true;
    private bool _checked = true;
    private int _row = 1;
    private int _tile;

    public bool Open { get; set; }

    public bool ThemeLoaded { get; set; }

    /// <summary>The watched theme file; empty when the built-in copy is used.</summary>
    public string ThemePath { get; set; } = "";

    public string ThemeError { get; set; } = "";

    public void Draw(Ui ui)
    {
        DrawToast(ui);
        if (!Open)
            return;
        var open = true;
        using (var panel = ui.Panel("gallery", "组件样张", ref open, new UiPlacement(UiAnchor.TopLeft, 980f, 720f, new Vector2(0f, ToolsHost.BelowToolbar))))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
    }

    private void DrawContents(Ui ui)
    {
        ui.Muted("这里的值只用来试元件，不写入任何文件。");
        ui.Tabs("##pages", ref _page, _pages);
        ui.Anchor("gallery.pages");
        if (_page == 1)
        {
            DrawStates(ui);
            return;
        }
        using var page = ui.Scroll(_pages[_page]);
        if (!page.Visible)
            return;
        if (_page == 0)
            DrawWidgets(ui);
        else
            DrawTokens(ui);
    }

    // ---- 元件 ------------------------------------------------------------------------------------------------

    private void DrawWidgets(Ui ui)
    {
        if (ui.Group("属性行", defaultOpen: true))
            DrawFields(ui);
        if (ui.Group("按钮、标签页与状态", defaultOpen: true))
            DrawButtons(ui);
        if (ui.Group("提示条与提示", defaultOpen: true))
            DrawNotices(ui);
        if (ui.Group("空状态与缺图", defaultOpen: true))
            DrawEmpty(ui);
        if (ui.Group("树、面包屑与图块", defaultOpen: true))
            DrawTree(ui);
        if (ui.Group("折叠组（默认收起）", "3 *", UiTone.Warning))
            ui.Muted("组头右侧是摘要：条数，或里面有什么不寻常。");
    }

    private void DrawFields(Ui ui)
    {
        using var rows = ui.Properties();
        if (!rows.Visible)
            return;
        var tuned = ui.Number(new UiField("速度") { Tooltip = "不限范围的数值：左右拖动，双击输入", Mark = _tunedMark }, ref _speed, 4f, UiRange.Free(2, 0.02f, " m/s"));
        if (tuned.MarkToggled)
            _tunedMark = _tunedMark == UiMark.Tuned ? UiMark.Unmarked : UiMark.Tuned;
        ui.Anchor("gallery.number");
        var changed = ui.Number(new UiField("不透明度") { Tooltip = "有范围的数值：滑条，Ctrl+点击输入", Mark = _aiMark, Edited = _opacity != 0.65f }, ref _opacity, 0.65f, new UiRange(0f, 1f));
        if (changed.MarkToggled || changed.Changed)
            _aiMark = _aiMark == UiMark.Tuned && changed.MarkToggled ? UiMark.Unmarked : UiMark.Tuned;
        ui.Anchor("gallery.slider");
        ui.Number(new UiField("数量") { Mark = UiMark.Unmarked, Tooltip = "整数" }, ref _count, 3, 0, 10);
        ui.Vector(new UiField("平铺"), ref _tiling, Vector2.One, UiRange.Free(2));
        ui.Vector(new UiField("位置") { Tooltip = "左侧色条：X 红、Y 绿、Z 蓝" }, ref _position, Vector3.Zero);
        ui.Color(new UiField("灯光颜色") { Tooltip = "点色块打开取色器" }, ref _light, Vector3.One);
        ui.Anchor("gallery.color");
        ui.Curve(new UiField("亮度曲线"), _curve, _defaultCurve);
        ui.Anchor("gallery.curve");
        ui.Choice(new UiField("形状"), ref _shape, _shapes, 0);
        ui.Anchor("gallery.choice");
        ui.Choice(new UiField("停靠角"), ref _corner, UiAnchor.TopRight);
        ui.Toggle(new UiField("投射阴影"), ref _shadows, true);
        ui.TextLine(new UiField("名称"), ref _name, "壁灯 01", "没有名称");
        ui.Asset(new UiField("模型") { Tooltip = "点击选择，或从下面拖一个资产过来" }, ref _mesh, "mesh", _assets, "mesh.lamp_wall");
        ui.Anchor("gallery.asset");
        ui.Asset(new UiField("已失效的模型"), ref _missingMesh, "mesh", _assets);
        ui.Readout(new UiField("一个非常长的字段名，用来看截断") { Tooltip = "被截断时，悬浮先显示全名" }, "testbed/assets/models/lamps/wall/lamp_wall_rusty_variant_03.glb");
        ui.Number(new UiField("半径") { DisabledReason = "灯光关着" }, ref _speed);
        ui.Number(new UiField("盖住预制体的值") { Overridden = true, Mark = UiMark.Tuned, Tooltip = "右键：恢复为预制体的值、应用到预制体" }, ref _count, 3, 0, 10);
    }

    private void DrawTree(Ui ui)
    {
        if (ui.Breadcrumbs(_path) == 0)
            _row = 0;
        var room = ui.TreeRow("##room", "room", new UiRowLook(UiIcon.Folder) { Open = _treeOpen, Selected = _row == 0, Note = "右侧的附注" });
        if (room.Picked)
            _row = 0;
        if (room.Toggled)
            _treeOpen = !_treeOpen;
        if (_treeOpen)
        {
            if (ui.TreeRow("##lamp", "lamp（预制体实例）", new UiRowLook(UiIcon.Prefab) { Depth = 1, Selected = _row == 1, IconTone = UiTone.Accent }).Picked)
                _row = 1;
            if (ui.TreeRow("##wall", "一个名字很长很长、放不下时会被截断的物体", new UiRowLook(UiIcon.Cube) { Depth = 1, Selected = _row == 2, Tone = UiTone.Muted }).Picked)
                _row = 2;
            using var menu = ui.ContextMenu("##wall", ui.RightClicked);
            if (menu.Visible)
                ui.MenuItem("改名…", shortcut: "F2");
        }
        ui.Space();
        ui.BeginTiles();
        for (var i = 0; i < _tiles.Length; i++)
        {
            if (ui.Tile(_tiles[i], _tiles[i], _tileIcons[i], _tile == i).Picked)
                _tile = i;
        }
        ui.Check("勾选框", ref _checked);
    }

    private void DrawButtons(Ui ui)
    {
        ui.Button("普通");
        ui.SameRow();
        ui.Button("主操作", UiButtonKind.Primary, UiIcon.Save);
        ui.SameRow();
        ui.Button("安静", UiButtonKind.Quiet);
        ui.SameRow();
        ui.Button("需要处理", UiButtonKind.Attention);
        ui.SameRow();
        ui.Button("删除", UiButtonKind.Danger, UiIcon.Delete);
        ui.SameRow();
        ui.IconButton(UiIcon.Add, "添加");
        ui.SameRow(UiSpace.Xs);
        ui.IconButton(UiIcon.Search, "搜索", active: true);
        ui.SameRow(UiSpace.Xs);
        ui.IconButton(UiIcon.More, "更多");
        ui.Tabs("##tabs", ref _tab, _sampleTabs);
        ui.Muted($"选中：{_sampleTabs[_tab]}");
        ui.Space();
        DrawDot(ui, UiTone.Success, "正常");
        DrawDot(ui, UiTone.Warning, "需要注意，含未保存");
        DrawDot(ui, UiTone.Error, "出错");
        DrawDot(ui, UiTone.Accent, "正在进行");
        ui.Dot(UiTone.Accent, "空心：正在消退或未知", hollow: true);
        ui.SameRow(UiSpace.Xs);
        ui.Text("消退中", UiTone.Secondary);
        ui.Space();
        ui.Meter("进度", _opacity, $"{_opacity:0.00}", tooltip: "只读的比例条");
        DrawMap(ui);
    }

    private void DrawMap(Ui ui)
    {
        _mapBoxes.Clear();
        _mapBoxes.Add(new UiMapBox(new Vector2(-16f, -8f), new Vector2(0f, 8f), ui.Theme.Success));
        _mapBoxes.Add(new UiMapBox(new Vector2(0f, -8f), new Vector2(16f, 8f), ui.Theme.Warning));
        _mapBoxes.Add(new UiMapBox(new Vector2(-12f, -5f), new Vector2(7f, 5f), ui.Theme.TextSecondary, "大厅"));
        _mapMarks.Clear();
        _mapMarks.Add(new UiMapMark(new Vector2(-2f, 1f), ui.Theme.Accent, Vector2.UnitX));
        ui.Map("gallery.map", 90f, Vector2.Zero, 120f, _mapBoxes, _mapMarks);
    }

    private static void DrawDot(Ui ui, UiTone tone, string meaning)
    {
        ui.Dot(tone, meaning);
        ui.SameRow(UiSpace.Xs);
        ui.Text(meaning, UiTone.Secondary);
        ui.SameRow(UiSpace.Lg);
    }

    private void DrawNotices(Ui ui)
    {
        ui.Notice(UiTone.Secondary, "说明：这个面板只读。");
        ui.Notice(UiTone.Success, "已保存 3 行，带 @tuned");
        ui.Notice(UiTone.Warning, "文件已在外部修改；未保存的改动仍在其上生效。提示文字太长时自动换行，不会被截断，也不会把面板撑宽。", "重新读取");
        ui.Notice(UiTone.Error, "保存失败：文件被另一个程序占用", "重试");
        if (ui.Button("弹出成功提示"))
            ShowToast(UiTone.Success);
        ui.Anchor("gallery.toast");
        ui.SameRow();
        if (ui.Button("弹出错误提示"))
            ShowToast(UiTone.Error);
    }

    private static void DrawEmpty(Ui ui)
    {
        ui.EmptyState(UiIcon.Folder, "这个文件夹里还没有资产", "导入资产…");
        ui.MissingImage(new Vector2(ui.Points(160f), ui.Points(90f)), "无截图");
    }

    private void ShowToast(UiTone tone)
    {
        _toastTone = tone;
        _toastSince = null;
        _toastPending = true;
    }

    private void DrawToast(Ui ui)
    {
        if (_toastPending)
            _toastSince = ui.Time;
        _toastPending = false;
        if (_toastSince is not { } since)
            return;
        var opacity = ui.NoticeOpacity(ui.Time - since);
        if (opacity <= 0f)
        {
            _toastSince = null;
            return;
        }
        using var toast = ui.Toast("##gallery.toast", _toastTone, opacity);
        if (!toast.Visible)
            return;
        ui.Text(_toastTone == UiTone.Error ? "没有保存" : "已保存", _toastTone);
        ui.Muted("testbed/assets/rainyard.params");
    }

    // ---- 状态 ------------------------------------------------------------------------------------------------

    private void DrawStates(Ui ui)
    {
        using var table = ui.Table("##states", _stateColumns);
        if (!table.Visible)
            return;
        for (var sample = 0; sample < StateSample.Count; sample++)
        {
            ui.NextCell();
            ui.AlignToFields();
            ui.Text(StateSample.Name(sample), UiTone.Secondary);
            for (var state = 0; state < _stateNames.Length; state++)
            {
                ui.NextCell();
                using (ui.Scope($"{sample}.{state}"))
                    DrawState(ui, sample, state);
            }
        }
    }

    private void DrawState(Ui ui, int sample, int state)
    {
        var preview = state switch
        {
            1 => UiPreview.Hovered,
            2 => UiPreview.Pressed,
            _ => UiPreview.None,
        };
        using var shown = ui.Preview(preview);
        var field = new UiField(StateSample.Name(sample)) { DisabledReason = state == 3 ? "演示" : null, Error = state == 4 ? "超出范围" : null };
        if (sample < StateSample.FirstField)
            DrawStateButton(ui, sample, state);
        else
            StateSample.DrawField(ui, sample, field, _assets, _curve, _shapes);
    }

    private static void DrawStateButton(Ui ui, int sample, int state)
    {
        if (state == 4)
        {
            ui.AlignToFields();
            ui.Muted("—");
            return;
        }
        using var disabled = ui.Disabled(state == 3);
        switch (sample)
        {
            case 0:
                ui.Button("普通");
                break;
            case 1:
                ui.Button("主操作", UiButtonKind.Primary);
                break;
            case 2:
                ui.Button("安静", UiButtonKind.Quiet, UiIcon.Weather);
                break;
            case 3:
                ui.Button("需要处理", UiButtonKind.Attention);
                break;
            case 4:
                ui.Button("删除", UiButtonKind.Danger);
                break;
            case 5:
                ui.IconButton(UiIcon.Search, "搜索");
                break;
            default:
                ui.Group("折叠组", "3");
                break;
        }
    }

    // ---- 设计 token ------------------------------------------------------------------------------------------

    private void DrawTokens(Ui ui)
    {
        if (ThemeError.Length > 0)
            ui.Notice(UiTone.Error, $"主题文件有错，仍在用上一版：{ThemeError}");
        ui.Muted(ThemePath.Length > 0 ? "改主题文件，保存后整个界面立即变。" : "没有找到主题文件，正在用程序内置的一份。");
        if (ThemePath.Length > 0)
        {
            if (ui.Button("打开主题文件", icon: UiIcon.OpenFile, tooltip: ThemePath))
                EditorLauncher.Open(ThemePath, 1);
            ui.Space();
        }
        DrawColors(ui);
        ui.Space(UiSpace.Lg);
        DrawSizes(ui);
        ui.Space(UiSpace.Lg);
        DrawIcons(ui);
    }

    private static void DrawColors(Ui ui)
    {
        ui.Heading("颜色");
        ui.Muted($"文字类颜色在三层背景上的对比度都要达到 {UiTheme.MinTextContrast:0.0}。");
        using var table = ui.Table("##colors", _colorColumns, scroll: false);
        if (!table.Visible)
            return;
        for (var i = 0; i < ui.Theme.Colors.Count; i++)
        {
            var token = ui.Theme.Colors[i];
            ui.NextCell();
            ui.AlignToFields();
            ui.Sample(token.Color, 52f, 20f);
            ui.NextCell();
            ui.AlignToFields();
            ui.Text(token.Key);
            ui.NextCell();
            ui.AlignToFields();
            if (IsText(token.Key))
                ui.Text($"{ui.Theme.LowestContrast(token.Color):0.0} : 1", ui.Theme.LowestContrast(token.Color) >= UiTheme.MinTextContrast ? UiTone.Secondary : UiTone.Error);
            else
                ui.Muted("—");
            ui.NextCell();
            ui.AlignToFields();
            ui.Text(Usage(token.Key), UiTone.Secondary);
        }
    }

    /// <summary>True for colors that texts are drawn in.</summary>
    internal static bool IsText(string key) => !key.StartsWith("color.surface.", StringComparison.Ordinal) && !key.StartsWith("color.data.", StringComparison.Ordinal) && key != "color.border";

    private static string Usage(string key) => key switch
    {
        "color.surface.sunken" => "凹陷：输入框、滑槽",
        "color.surface.window" => "面板背景",
        "color.surface.raised" => "凸起：标题栏、按钮、弹出层",
        "color.border" => "边框与分隔线",
        "color.text.primary" => "一级：值和内容",
        "color.text.secondary" => "二级：字段名",
        "color.text.muted" => "三级：说明、元信息",
        "color.accent" => "强调：选中、焦点、主操作、链接",
        "color.success" => "成功",
        "color.warning" => "警告，含未保存",
        "color.error" => "错误",
        "color.tuned" => "人调过（实心圆点）",
        "color.ai" => "AI 改过人调的值（菱形）",
        "color.axis.x" => "X 轴 / 红",
        "color.axis.y" => "Y 轴 / 绿",
        "color.axis.z" => "Z 轴 / 蓝",
        "color.data.water" => "数据：雨、表面水量",
        "color.data.puddle" => "数据：积水",
        "color.data.light" => "视口：灯",
        "color.data.reverb" => "视口：混响区",
        "color.data.echo" => "视口：回声区",
        _ => "",
    };

    private static void DrawSizes(Ui ui)
    {
        ui.Heading("字号与间距");
        ui.Title("标题 Title 17");
        ui.Text("正文 Body 14：雨夜小院 rainyard 0123456789");
        ui.Small("小字 Small 12：第 42 行，未保存 3 项", UiTone.Secondary);
        ui.Text("一级文字");
        ui.SameRow(UiSpace.Lg);
        ui.Text("二级文字", UiTone.Secondary);
        ui.SameRow(UiSpace.Lg);
        ui.Muted("三级文字");
        ui.SameRow(UiSpace.Lg);
        ui.Link("链接", "悬浮时有下划线");
        ui.Space();
        DrawSpace(ui, "xs", ui.Theme.SpaceXs);
        DrawSpace(ui, "sm", ui.Theme.SpaceSm);
        DrawSpace(ui, "md", ui.Theme.SpaceMd);
        DrawSpace(ui, "lg", ui.Theme.SpaceLg);
        DrawSpace(ui, "xl", ui.Theme.SpaceXl);
        ui.Muted($"显示缩放 {ui.Scale * 100f:0}%");
    }

    private static void DrawSpace(Ui ui, string name, float points)
    {
        ui.Sample(ui.Theme.Accent, points, 12f);
        ui.SameRow(UiSpace.Xs);
        ui.Text($"{name} {points:0}", UiTone.Secondary);
        ui.SameRow(UiSpace.Lg);
    }

    private static void DrawIcons(Ui ui)
    {
        ui.Heading("图标");
        var cell = ui.Points(140f);
        var columns = Math.Max((int)(ui.AvailableWidth / cell), 1);
        var left = Ui.RowLeft;
        for (var i = 1; i < _icons.Length; i++)
        {
            var column = (i - 1) % columns;
            if (column > 0)
                Ui.SameRowAt(left + column * cell);
            ui.Icon(_icons[i]);
            ui.SameRow(UiSpace.Xs);
            ui.Text(_iconNames[i], UiTone.Secondary);
        }
    }

    /// <summary>Placeholder for the asset panel's source: a few names, no files.</summary>
    private sealed class SampleAssets : IAssetSource
    {
        private readonly UiAsset[] _meshes = [new("mesh.lamp_wall", UiIcon.Model), new("mesh.lamp_street", UiIcon.Model), new("mesh.bench", UiIcon.Model), new("mesh.bicycle_rusty_with_a_very_long_name", UiIcon.Model), new("mesh.crate", UiIcon.Model), new("mesh.door_iron", UiIcon.Model), new("mesh.planter", UiIcon.Model), new("mesh.roof_tin", UiIcon.Model), new("mesh.window_shop", UiIcon.Model)];

        public IReadOnlyList<UiAsset> List(string kind) => kind == "mesh" ? _meshes : [];

        public bool TryGet(string id, out UiAsset asset)
        {
            foreach (var mesh in _meshes)
            {
                if (mesh.Id != id)
                    continue;
                asset = mesh;
                return true;
            }
            asset = default;
            return false;
        }
    }

    /// <summary>The rows of the state table. Values are copies, so previews cannot be changed for good.</summary>
    private static class StateSample
    {
        public const int FirstField = 7;

        private static readonly string[] _names = ["按钮", "主按钮", "安静按钮", "需要处理", "危险按钮", "图标按钮", "折叠组", "数值", "滑条", "向量", "颜色", "曲线", "下拉", "开关", "文本", "资产槽"];

        public static int Count => _names.Length;

        public static string Name(int sample) => _names[sample];

        public static void DrawField(Ui ui, int sample, in UiField field, IAssetSource assets, List<Vector2> curve, string[] shapes)
        {
            var number = 4.2f;
            var ratio = 0.65f;
            var vector = new Vector3(12.5f, 0.85f, -3.25f);
            var color = new Vector3(1f, 0.72f, 0.42f);
            var shape = 0;
            var on = true;
            var text = "壁灯 01";
            var mesh = "mesh.lamp_wall";
            switch (sample)
            {
                case 7:
                    ui.Number(field, ref number);
                    break;
                case 8:
                    ui.Number(field, ref ratio, null, new UiRange(0f, 1f));
                    break;
                case 9:
                    ui.Vector(field, ref vector, null, UiRange.Free(1));
                    break;
                case 10:
                    ui.Color(field, ref color, null, 1);
                    break;
                case 11:
                    ui.Curve(field, curve);
                    break;
                case 12:
                    ui.Choice(field, ref shape, shapes);
                    break;
                case 13:
                    ui.Toggle(field, ref on);
                    break;
                case 14:
                    ui.TextLine(field, ref text);
                    break;
                default:
                    ui.Asset(field, ref mesh!, "mesh", assets);
                    break;
            }
        }
    }
}
#endif
