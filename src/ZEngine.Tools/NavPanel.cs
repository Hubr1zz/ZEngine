using System.Numerics;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>What a navigating creature is doing, for <see cref="NavPanel"/>.</summary>
public enum NavPanelWalker
{
    /// <summary>No goal.</summary>
    Idle,
    /// <summary>It has a way and follows it.</summary>
    Walking,
    /// <summary>The search has not reached it yet; it walks on the way it had, if any.</summary>
    Searching,
    /// <summary>The search ran dry without reaching it: no way.</summary>
    NoWay,
}

/// <summary>
/// 导航 view (引擎内表现设计.md 第 31 条): a plan of the navigation chunks the simulation holds, the portal nodes between
/// them, every navigating creature with its goal and the way it is on, and the search budget of the last tick. Plain
/// values only, set by the host every frame.
/// </summary>
public sealed class NavPanel
{
    private const float Width = 320f;
    private const float MapHeight = 260f;

    private readonly List<UiMapBox> _boxes = [];
    private readonly List<UiMapMark> _marks = [];
    private readonly List<(Vector2 Min, Vector2 Max, bool Fine)> _chunks = [];
    private readonly List<Vector2> _portals = [];
    private readonly List<Vector2> _way = [];
    private readonly List<(Vector2 Position, Vector2 Goal, bool HasGoal, NavPanelWalker State)> _walkers = [];
    private readonly int[] _states = new int[4];
    private float _span = 48f;
    private bool _showPortals = true;

    /// <summary>True when the world that plays has navigation; without it the toolbar shows no 导航 button.</summary>
    public bool Available { get; set; }

    public bool Open { get; set; }

    /// <summary>Middle of the plan.</summary>
    public Vector3 Center { get; set; }

    public int Nodes { get; set; }

    public int PortalNodes { get; set; }

    /// <summary>Chunks being built ahead for cells that are still loading.</summary>
    public int Building { get; set; }

    /// <summary>Search work asked for and handed out in the last tick, and the most a tick hands out.</summary>
    public long Requested { get; set; }

    public long Granted { get; set; }

    public long Budget { get; set; }

    /// <summary>Forgets everything drawn; the host adds the current state after it.</summary>
    public void Clear()
    {
        _chunks.Clear();
        _portals.Clear();
        _way.Clear();
        _walkers.Clear();
        Array.Clear(_states);
    }

    /// <summary>The world was closed: no button, no map, until the next one is shown.</summary>
    public void Reset()
    {
        Available = false;
        Clear();
    }

    /// <param name="fine">The first walker searches this chunk node by node.</param>
    public void AddChunk(Vector3 min, Vector3 max, bool fine) => _chunks.Add((OnPlan(min), OnPlan(max), fine));

    public void AddPortal(Vector3 position) => _portals.Add(OnPlan(position));

    /// <summary>A point of the way the first walker is on.</summary>
    public void AddWayPoint(Vector3 position) => _way.Add(OnPlan(position));

    public void AddWalker(Vector3 position, Vector3? goal, NavPanelWalker state)
    {
        _walkers.Add((OnPlan(position), OnPlan(goal ?? position), goal != null, state));
        _states[(int)state]++;
    }

    internal void DrawToolbarButton(Ui ui)
    {
        if (!Available)
            return;
        ui.SameRow();
        if (ui.Button("导航", UiButtonKind.Quiet, UiIcon.None, "俯视看导航区块、出入口、每只寻路生物的目标和路线，以及本 tick 的搜索预算", Open))
            Open = !Open;
        ui.Anchor("toolbar.nav");
        if (_states[(int)NavPanelWalker.NoWay] > 0)
            ui.Badge(ui.Theme.Warning);
    }

    /// <param name="besideRight">Points taken by a panel at the right edge of the view (the tuning panel), 0 without one.</param>
    internal void Draw(Ui ui, float besideRight)
    {
        if (!Available || !Open)
            return;
        var open = true;
        using (var panel = ui.Panel("nav", "导航", ref open, new UiPlacement(UiAnchor.TopRight, Width, 0f, new Vector2(besideRight, 0f), Pinned: true)))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
    }

    private void DrawContents(Ui ui)
    {
        _boxes.Clear();
        _marks.Clear();
        foreach (var chunk in _chunks)
        {
            if (!chunk.Fine)
                _boxes.Add(new UiMapBox(chunk.Min, chunk.Max, ui.Theme.TextMuted));
        }
        foreach (var chunk in _chunks)
        {
            if (chunk.Fine)
                _boxes.Add(new UiMapBox(chunk.Min, chunk.Max, ui.Theme.Accent));
        }
        if (_showPortals)
        {
            foreach (var portal in _portals)
                _marks.Add(new UiMapMark(portal, ui.Theme.TextMuted));
        }
        foreach (var point in _way)
            _marks.Add(new UiMapMark(point, ui.Theme.Accent));
        foreach (var walker in _walkers)
        {
            if (walker.HasGoal)
                _marks.Add(new UiMapMark(walker.Goal, ui.Theme.Warning));
            _marks.Add(new UiMapMark(walker.Position, ColorOf(ui, walker.State)));
        }
        ui.Map("nav.map", MapHeight, OnPlan(Center), _span, _boxes, _marks);
        ui.Text($"在走 {_states[(int)NavPanelWalker.Walking]}", UiTone.Success);
        ui.SameRow();
        ui.Text($"在算 {_states[(int)NavPanelWalker.Searching]}", UiTone.Accent);
        ui.SameRow();
        if (_states[(int)NavPanelWalker.NoWay] > 0)
            ui.Text($"无路 {_states[(int)NavPanelWalker.NoWay]}", UiTone.Warning);
        else
            ui.Muted("无路 0");
        ui.SameRow();
        ui.Muted($"无目标 {_states[(int)NavPanelWalker.Idle]}");
        ui.Small("蓝框是第一只生物逐节点搜索的区块，蓝点是它的路线，黄点是目标，灰点是区块出入口；上北下南（-Z 朝上）");
        ui.Number(new UiField("范围") { Tooltip = "俯视图左右两边相距多少米" }, ref _span, 48f, new UiRange(8f, 1024f, " m", 0));
        ui.Toggle(new UiField("出入口") { Tooltip = "显示区块之间的出入口节点" }, ref _showPortals);
        ui.Space();
        ui.Text($"区块 {_chunks.Count}   节点 {Nodes}   出入口 {PortalNodes}");
        if (Building > 0)
            ui.Text($"正在提前生成 {Building} 个区块", UiTone.Accent);
        if (Requested > Budget)
            ui.Text($"搜索预算 {Granted} / {Budget}，申请 {Requested}，按比例分配", UiTone.Warning);
        else
            ui.Text($"搜索预算 {Granted} / {Budget}");
    }

    private static Vector4 ColorOf(Ui ui, NavPanelWalker state) => state switch
    {
        NavPanelWalker.Walking => ui.Theme.Success,
        NavPanelWalker.Searching => ui.Theme.Accent,
        NavPanelWalker.NoWay => ui.Theme.Warning,
        _ => ui.Theme.TextSecondary,
    };

    private static Vector2 OnPlan(Vector3 point) => new(point.X, point.Z);
}
