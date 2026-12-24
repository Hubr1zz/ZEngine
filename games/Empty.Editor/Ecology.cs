using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Simulation;
using ZEngine.Tools.Kit;

namespace ZEngine.Games.Empty.Editor;

/// <summary>What the 生态 panel and overlay share: which color a creature gets.</summary>
internal static class EcologyColors
{
    /// <summary>By body plan, the nearest thing to a species this game has.</summary>
    public static Vector4 Of(UiTheme theme, PlayCreature creature, List<string> plans)
    {
        var index = plans.IndexOf(creature.Plan);
        if (index < 0)
        {
            index = plans.Count;
            plans.Add(creature.Plan);
        }
        return (index % 4) switch
        {
            0 => theme.DataLight,
            1 => theme.DataWater,
            2 => theme.DataReverb,
            _ => theme.DataEcho,
        };
    }
}

/// <summary>
/// Panel 生态 (docs/引擎内表现设计.md 第 36 条): the creatures the player does not see, from above. The circle inside
/// which they have bodies is green, everything else grey; creatures in abstract form are small colored dots that move
/// along the node graph, those with a body larger ones. Read only: it uses nothing but <see cref="EditorContext.Play"/>.
/// </summary>
[Panel("ecology", "生态", Side = UiDockSide.Right)]
public sealed class EcologyPanel : EditorPanel
{
    private const float MapHeight = 260f;

    private readonly List<UiMapBox> _boxes = [];
    private readonly List<UiMapMark> _marks = [];
    private readonly List<UiMapLine> _lines = [];
    private readonly List<UiMapRing> _rings = [];
    private readonly List<string> _plans = [];

    private static Vector2 OnPlan(Vector3 point) => new(point.X, point.Z);

    public override void Draw(EditorContext editor, Ui ui)
    {
        if (editor.Play is not { } play)
        {
            ui.EmptyState(UiIcon.Creature, "试玩时这里显示镜头外的生物。按 F5 开始试玩");
            return;
        }
        if (play.Offscreen is not { } offscreen)
        {
            ui.EmptyState(UiIcon.Creature, "这个场景没有启用镜头外模拟：给一个实体加“offscreen”组件，再放几个“offscreen_node”节点");
            return;
        }
        var theme = ui.Theme;
        var graph = offscreen.Graph;
        var focus = play.Focus;
        _boxes.Clear();
        _marks.Clear();
        _lines.Clear();
        _rings.Clear();
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        if (editor.Scene.Each<RegionComponent>().Any())
        {
            foreach (var region in RegionMap.FromScene(editor.Scene).Regions)
            {
                _boxes.Add(new UiMapBox(OnPlan(region.Min), OnPlan(region.Max), theme.TextMuted, region.Name));
                min = Vector2.Min(min, OnPlan(region.Min));
                max = Vector2.Max(max, OnPlan(region.Max));
            }
        }
        foreach (var (a, b) in graph.Pairs)
            _lines.Add(new UiMapLine(OnPlan(graph.Nodes[a].Position), OnPlan(graph.Nodes[b].Position), theme.Border));
        foreach (var node in graph.Nodes)
        {
            var place = OnPlan(node.Position);
            var inside = focus is { } center && Vector3.Distance(center, node.Position) <= offscreen.MaterializeRadius;
            _marks.Add(new UiMapMark(place, inside ? theme.Success : theme.TextMuted, Size: 0.6f));
            min = Vector2.Min(min, place);
            max = Vector2.Max(max, place);
        }
        if (focus is { } point)
        {
            _rings.Add(new UiMapRing(OnPlan(point), offscreen.AbstractRadius, theme.TextMuted));
            _rings.Add(new UiMapRing(OnPlan(point), offscreen.MaterializeRadius, theme.Success));
        }
        var bodies = 0;
        var abstracts = 0;
        var gone = 0;
        for (var i = 0; i < play.CreatureCount; i++)
        {
            var creature = play.Creature(i);
            if (creature.Form == CreatureForm.Gone)
            {
                gone++;
                continue;
            }
            var color = EcologyColors.Of(theme, creature, _plans);
            if (creature.Form == CreatureForm.Entity)
                bodies++;
            else
                abstracts++;
            _marks.Add(new UiMapMark(OnPlan(creature.Position), color, Size: creature.Form == CreatureForm.Entity ? 1.5f : 0.9f));
        }
        if (min.X > max.X)
            min = max = focus is { } only ? OnPlan(only) : Vector2.Zero;
        var span = MathF.Max(max.X - min.X, (max.Y - min.Y) * 1.6f) + 6f;
        ui.Map("ecology.map", MapHeight, (min + max) * 0.5f, span, _boxes, _marks, _lines, _rings);
        ui.Text($"有身体 {bodies}", UiTone.Success);
        ui.SameRow();
        ui.Text($"抽象 {abstracts}", UiTone.Accent);
        ui.SameRow();
        ui.Text($"已消失 {gone}", UiTone.Muted);
        ui.Text($"绿圈内（{offscreen.MaterializeRadius:0.#} m）有身体", UiTone.Muted);
        ui.Text($"灰圈外（{offscreen.AbstractRadius:0.#} m）变回抽象", UiTone.Muted);
        ui.Text($"抽象形态每 {offscreen.Interval} tick 走一步", UiTone.Muted);
        if (play.Read<IWanderers>() is { } wanderers)
            ui.Text($"自己漫步的 {Enumerable.Range(0, play.CreatureCount).Count(i => wanderers.IsWanderer(play.Creature(i).Handle))} 只", UiTone.Muted);
        ui.Text("去向和相遇结果是占位规则", UiTone.Muted);
    }
}

/// <summary>The same in the viewport: the two circles around the player on the ground, the node graph, and a dot for every creature without a body.</summary>
[Overlay("ecology", "生态")]
public sealed class EcologyOverlay : EditorOverlay
{
    private readonly List<string> _plans = [];

    public override void Draw(EditorContext editor, OverlayContext overlay)
    {
        if (editor.Play is not { Offscreen: { } offscreen } play)
            return;
        var theme = overlay.Theme;
        var graph = offscreen.Graph;
        var focus = play.Focus;
        if (focus is { } center)
        {
            overlay.Circle(center, Vector3.UnitY, offscreen.AbstractRadius, theme.TextMuted);
            overlay.Circle(center, Vector3.UnitY, offscreen.MaterializeRadius, theme.Success);
        }
        foreach (var (a, b) in graph.Pairs)
            overlay.Line(graph.Nodes[a].Position, graph.Nodes[b].Position, theme.TextMuted, dashed: true);
        foreach (var node in graph.Nodes)
        {
            var inside = focus is { } point && Vector3.Distance(point, node.Position) <= offscreen.MaterializeRadius;
            overlay.Dot(node.Position, inside ? theme.Success : theme.TextMuted, 3f);
        }
        for (var i = 0; i < play.CreatureCount; i++)
        {
            var creature = play.Creature(i);
            if (creature.Form == CreatureForm.Abstract)
                overlay.Dot(creature.Position, EcologyColors.Of(theme, creature, _plans), 5f);
        }
    }
}
