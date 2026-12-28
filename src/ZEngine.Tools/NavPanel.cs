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

/// <summary>Which way a surface node faces, for <see cref="NavPanel"/>.</summary>
public enum NavPanelSurface
{
    Ground,
    Wall,
    Ceiling,
}

/// <summary>Pixel of a point of the world; false when it is behind the camera.</summary>
internal delegate bool NavPanelProjection(Vector3 world, out Vector2 pixel);

/// <summary>
/// 导航 view (引擎内表现设计.md 第 31 条): a plan of the navigation chunks the simulation holds, the portal nodes between
/// them, every navigating creature with its goal and the way it is on, and the search budget of the last tick. The person
/// chooses the grid (档), which layers are shown (surface nodes, portals), and a body radius: what is too narrow for it
/// turns grey. The editor also draws the layers over the picture (<see cref="DrawMarks"/>). Plain values only, set by the host every frame.
/// </summary>
public sealed class NavPanel
{
    private const float Width = 320f;
    private const float MapHeight = 260f;

    private readonly List<UiMapBox> _boxes = [];
    private readonly List<UiMapMark> _marks = [];
    private readonly List<UiMapLine> _lines = [];
    private readonly List<(Vector2 Min, Vector2 Max, bool Fine)> _chunks = [];
    private readonly List<(Vector3 Position, bool Fits)> _portals = [];
    private readonly List<(Vector2 Min, Vector2 Max, bool Fits)> _ground = [];
    private readonly List<(Vector3 Position, Vector3 Normal, NavPanelSurface Surface, bool Fits)> _patches = [];
    private readonly List<Vector2> _way = [];
    private readonly List<(Vector2 Position, Vector2 Goal, bool HasGoal, NavPanelWalker State)> _walkers = [];
    private readonly int[] _states = new int[4];
    private float _span = 48f;
    private bool _showPortals = true;
    private bool _showNodes;
    private bool _inPicture;
    private int _grid;
    private float? _radius;
    private object? _nodesKey;

    /// <summary>True when the world that plays has navigation; without it the toolbar shows no 导航 button.</summary>
    public bool Available { get; set; }

    public bool Open { get; set; }

    /// <summary>Middle of the plan.</summary>
    public Vector3 Center { get; set; }

    /// <summary>Names of the grids (档) of the world, with their voxel size.</summary>
    public string[] Grids { get; set; } = [];

    /// <summary>The grid the person looks at, an index into <see cref="Grids"/>.</summary>
    public int Grid => Math.Clamp(_grid, 0, Math.Max(0, Grids.Length - 1));

    /// <summary>Voxel size of that grid and the largest body it can tell apart, meters.</summary>
    public float Voxel { get; set; } = 0.25f;

    public float MaxRadius { get; set; } = 1f;

    /// <summary>Radius of the first walker on that grid (0 without one): what 体型 shows until the person changes it.</summary>
    public float BodyRadius { get; set; }

    /// <summary>The body the layers are colored for.</summary>
    public float Radius => MathF.Min(_radius ?? BodyRadius, MaxRadius);

    /// <summary>The host fills in the surface nodes only while they are shown.</summary>
    public bool ShowsNodes => Available && Open && _showNodes;

    /// <summary>True where the host can draw over the picture (the editor's viewport).</summary>
    public bool HasPicture { get; set; }

    public bool ShowsPicture => Available && Open && HasPicture && _inPicture;

    /// <summary>Nodes of the grid the chosen body fits on.</summary>
    public int Fitting { get; set; }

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
        ClearNodes(null);
    }

    /// <param name="fine">The first walker searches this chunk node by node.</param>
    public void AddChunk(Vector3 min, Vector3 max, bool fine) => _chunks.Add((OnPlan(min), OnPlan(max), fine));

    public void AddPortal(Vector3 position, bool fits) => _portals.Add((position, fits));

    /// <summary>
    /// True when the surface nodes have to be added again because <paramref name="key"/> (what they depend on) is another
    /// one than last time; those of before are gone then.
    /// </summary>
    public bool TakesNodes(object key)
    {
        if (key.Equals(_nodesKey))
            return false;
        ClearNodes(key);
        return true;
    }

    private void ClearNodes(object? key)
    {
        _nodesKey = key;
        _ground.Clear();
        _patches.Clear();
    }

    /// <summary>A strip of ground nodes side by side, for the plan.</summary>
    public void AddGround(Vector3 min, Vector3 max, bool fits) => _ground.Add((OnPlan(min), OnPlan(max), fits));

    /// <summary>A surface node, for the picture.</summary>
    public void AddPatch(Vector3 position, Vector3 normal, NavPanelSurface surface, bool fits) => _patches.Add((position, normal, surface, fits));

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

    /// <summary>The chosen layers over the picture. What faces away from <paramref name="eye"/> is left out; nothing else hides them.</summary>
    internal void DrawMarks(Ui ui, NavPanelProjection project, Vector3 eye)
    {
        if (!ShowsPicture)
            return;
        if (_showNodes)
        {
            foreach (var (position, normal, surface, fits) in _patches)
            {
                if (Vector3.Dot(eye - position, normal) <= 0f)
                    continue;
                var side = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX)) * (Voxel * 0.4f);
                var up = Vector3.Cross(normal, side);
                if (project(position - side - up, out var a) && project(position + side - up, out var b) && project(position + side + up, out var c) && project(position - side + up, out var d))
                    ui.MarkSurface(a, b, c, d, (fits ? ColorOf(ui, surface) : ui.Theme.TextMuted) with { W = 0.45f });
            }
        }
        if (_showPortals)
        {
            foreach (var (position, fits) in _portals)
            {
                if (Vector3.DistanceSquared(position, Center) < PictureRange * PictureRange && project(position, out var pixel))
                    ui.MarkCircle(pixel, 3.5f, fits ? ui.Theme.Warning : ui.Theme.TextMuted, filled: true);
            }
        }
    }

    /// <summary>Meters around <see cref="Center"/> inside which the picture shows nodes and portals.</summary>
    public const float PictureRange = 10f;

    private void DrawContents(Ui ui)
    {
        _boxes.Clear();
        _marks.Clear();
        _lines.Clear();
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
        if (_showNodes)
        {
            foreach (var strip in _ground)
                _boxes.Add(new UiMapBox(strip.Min, strip.Max, strip.Fits ? ui.Theme.Success : ui.Theme.TextMuted));
        }
        if (_showPortals)
        {
            foreach (var (position, fits) in _portals)
                _marks.Add(new UiMapMark(OnPlan(position), fits ? ui.Theme.TextSecondary : ui.Theme.TextMuted, Size: fits ? 0.6f : 0.35f));
        }
        // As lines: dots this close hide one another behind their dark rims.
        for (var k = 1; k < _way.Count; k++)
            _lines.Add(new UiMapLine(_way[k - 1], _way[k], ui.Theme.TextPrimary));
        foreach (var walker in _walkers)
        {
            if (walker.HasGoal)
                _marks.Add(new UiMapMark(walker.Goal, ui.Theme.Warning));
            _marks.Add(new UiMapMark(walker.Position, ColorOf(ui, walker.State)));
        }
        ui.Map("nav.map", MapHeight, OnPlan(Center), _span, _boxes, _marks, _lines, null);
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
        ui.Wrapped("蓝框：第一只生物逐节点搜索的区块；白线：它的路线；黄点：目标；灰点：出入口，小的是这个体型过不去。上北下南（-Z 朝上）", UiTone.Muted);
        if (_showNodes)
            ui.Wrapped("绿色：这个体型站得下的地面；灰色：站不下。墙和天花板在编辑器的画面里看。只看大小，不看它会不会爬", UiTone.Muted);
        if (Grids.Length > 1)
        {
            ui.Choice(new UiField("档") { Tooltip = "哪一档导航网格；生物文件的 creature.nav.grid 决定它用哪一档" }, ref _grid, Grids);
            ui.Anchor("nav.grid");
        }
        var radius = Radius;
        var body = ui.Number(new UiField("体型") { Tooltip = "身体半径，默认取这一档第一只寻路生物的；拖动看别的大小能去哪里，只影响显示" }, ref radius, BodyRadius, new UiRange(0f, MaxRadius, " m"));
        ui.Anchor("nav.radius");
        if (body.Changed)
            _radius = radius == BodyRadius ? null : radius;
        ui.Number(new UiField("范围") { Tooltip = "俯视图左右两边相距多少米" }, ref _span, 48f, new UiRange(8f, 1024f, " m", 0));
        ui.Toggle(new UiField("表面节点") { Tooltip = "细的一层：生物脚下的每个节点，站不下的变灰" }, ref _showNodes);
        ui.Anchor("nav.nodes");
        ui.Toggle(new UiField("出入口") { Tooltip = "粗的一层：区块之间的出入口节点，远处的路按它们算" }, ref _showPortals);
        ui.Anchor("nav.portals");
        if (HasPicture)
        {
            ui.Toggle(new UiField("画在画面里") { Tooltip = "把勾选的层叠加到视口，只画焦点周围 10 m；被挡住的也会画出来" }, ref _inPicture);
            ui.Anchor("nav.picture");
        }
        ui.Space();
        ui.Text($"区块 {_chunks.Count}   节点 {Nodes}   出入口 {PortalNodes}");
        if (_showNodes && Nodes > 0)
            ui.Text($"这个体型站得下 {Fitting} 个节点（{100L * Fitting / Nodes}%）");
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

    private static Vector4 ColorOf(Ui ui, NavPanelSurface surface) => surface switch
    {
        NavPanelSurface.Ground => ui.Theme.Success,
        NavPanelSurface.Wall => ui.Theme.Accent,
        _ => ui.Theme.DataReverb,
    };

    private static Vector2 OnPlan(Vector3 point) => new(point.X, point.Z);
}
