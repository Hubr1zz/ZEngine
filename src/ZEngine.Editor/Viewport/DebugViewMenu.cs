using System.Numerics;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The debug views over the picture (docs/引擎内表现设计.md 17, 20, 39): what is chosen here holds until the editor is closed
/// and does not change <c>debug.view</c> of the .params.
/// </summary>
internal sealed class DebugViewMenu(EditorApp app, EditorContext editor)
{
    private static readonly DebugView[] _views = Enum.GetValues<DebugView>();

    private (Vector2 Mouse, Matrix4x4 Camera, RegionPalettes Palettes) _read;
    private string _readout = "";

    /// <summary>Null = the view of the .params.</summary>
    public DebugView? Chosen { get; private set; }

    private DebugView Shown => Chosen ?? app.Settings.DebugView;

    public void Draw(Ui ui)
    {
        using var menu = ui.Menu(Shown == DebugView.None ? "视图" : NameOf(Shown), Shown == DebugView.None ? UiIcon.None : UiIcon.Info, "调试视图：把画面换成某一项数据");
        if (!menu.Visible)
        {
            ui.Anchor("viewport.view");
            return;
        }
        foreach (var view in _views)
        {
            if (ui.MenuItem(NameOf(view), view == Shown))
                Chosen = view;
            ui.Anchor(Names.View(view.ToString()));
        }
    }

    /// <summary>What the pixel under the mouse shows, next to it.</summary>
    public void DrawReadout(Ui ui, Vector2 mouse)
    {
        if (Shown != DebugView.PaletteRegion)
            return;
        var key = (mouse, editor.Camera.ViewProjection, editor.Drawn.RegionPalettes);
        if (key != _read)
        {
            _read = key;
            _readout = Read(mouse);
        }
        if (_readout.Length > 0)
            ui.MarkText(mouse + new Vector2(ui.Points(16f)), _readout);
    }

    private string Read(Vector2 mouse)
    {
        var (origin, direction) = editor.Camera.RayAt(mouse);
        if (!ScenePicker.Raycast(editor.Drawn, origin, direction, out var hit))
            return "";
        var (region, other, weight) = editor.Drawn.RegionPalettes.RegionsAt(hit.Position);
        if (region == null)
            return "世界默认";
        var share = MathF.Round(weight * 100f);
        return share < 1f ? Label(region) : $"{Label(region)} {100f - share:0}% / {Label(other!)} {share:0}%";
    }

    private static string Label(PaletteRegion region) => region.Slot == 0 ? $"{region.Name}（默认）" : region.Name;

    private static string NameOf(DebugView view) => view switch
    {
        DebugView.None => "普通画面",
        DebugView.Shadow => "主光阴影",
        DebugView.Cascade => "阴影级联",
        DebugView.Cookie => "主光百叶图案",
        DebugView.LightPos => "受光位置",
        DebugView.Row => "调色板行",
        DebugView.T => "t 热力图",
        DebugView.Fog => "雾量",
        DebugView.Volumetric => "体积光",
        DebugView.Indirect => "间接光",
        DebugView.ProbeAo => "探针 AO",
        DebugView.ProbeValidity => "探针有效性",
        DebugView.AoProbe => "AO 分解：探针",
        DebugView.AoSmall => "AO 分解：小尺度",
        DebugView.AoCapsule => "AO 分解：胶囊",
        DebugView.Ao => "AO 合计",
        DebugView.Rain => "潮湿度",
        DebugView.Vignette => "暗角",
        DebugView.Moisture => "潮湿场",
        DebugView.ClusterLights => "每格灯数",
        DebugView.ClusterDecals => "每格贴花数",
        DebugView.ContactShadow => "接触阴影",
        DebugView.ProbeLevels => "探针密度",
        DebugView.ProbeBlocked => "探针漏光",
        DebugView.PaletteRegion => "区域调色板",
        DebugView.Hatch => "排线",
        DebugView.Lod => "模型档位",
        DebugView.Transmission => "透光",
        _ => view.ToString(),
    };
}
