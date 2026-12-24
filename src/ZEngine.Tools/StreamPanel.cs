using System.Numerics;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>State of a cell on the map, in the order they are drawn (the last one wins where cells lie above each other).</summary>
public enum StreamPanelPhase
{
    Released,
    Requested,
    Active,
}

/// <summary>A window that moves with the camera: its ground plan and how many of its blocks are loaded.</summary>
public readonly record struct StreamPanelWindow(int Loaded, int Total, Vector3 Min, Vector3 Max);

/// <summary>How far the bake of the indirect light is; Regions 0 = the world has none. <paramref name="Baking"/> is empty while nothing bakes.</summary>
public readonly record struct StreamPanelBake(int Ready, int Failed, int Regions, string Baking);

/// <summary>
/// 流式格子 view (引擎内表现设计.md 第 14 条): a plan of the streamed world around the player with the state of every cell the
/// simulation holds, and the loading numbers in the corner of the view while it is open. Plain values only, set by the host
/// every frame.
/// </summary>
public sealed class StreamPanel
{
    private const float Width = 320f;
    private const float MapHeight = 260f;

    private readonly List<UiMapBox> _boxes = [];
    private readonly List<UiMapMark> _marks = [];
    private readonly List<(StreamPanelPhase Phase, Vector2 Min, Vector2 Max)> _cells = [];
    private readonly List<(string Name, Vector2 Min, Vector2 Max)> _regions = [];
    private readonly List<(Vector2 Min, Vector2 Max)> _unlit = [];
    private readonly int[] _counts = new int[3];
    private float _span = 96f;

    /// <summary>True when the scene is a streamed world; without it the toolbar shows no 流式格子 button.</summary>
    public bool Available { get; set; }

    public bool Open { get; set; }

    /// <summary>What the simulation loads around, or null when the game has no such point.</summary>
    public Vector3? Focus { get; set; }

    /// <summary>Where the picture is taken from, and which way it looks.</summary>
    public Vector3 Camera { get; set; }

    public Vector3 CameraForward { get; set; }

    /// <summary>Loading jobs that wait or run.</summary>
    public int Queue { get; set; }

    /// <summary>Bytes sent to the GPU in the last frame.</summary>
    public long UploadedBytes { get; set; }

    /// <summary>Graphics memory of the streamed world, and what it should stay under.</summary>
    public long GpuBytes { get; set; }

    public long GpuBudget { get; set; }

    /// <summary>Parts of the picture that are drawn, of those within view distance.</summary>
    public int Shown { get; set; }

    public int Wanted { get; set; }

    /// <summary>Dressing cards and decals of the parts that are drawn.</summary>
    public int Cards { get; set; }

    public int Decals { get; set; }

    /// <summary>Times the simulation had to stand still because a cell was not loaded in time.</summary>
    public int Waits { get; set; }

    /// <summary>What the rain map covers around the camera, and its blocks that are there; Total 0 = the world has none.</summary>
    public StreamPanelWindow Rain { get; set; }

    /// <summary>The same for the moisture field.</summary>
    public StreamPanelWindow Moisture { get; set; }

    /// <summary>The same for the probes of the indirect light.</summary>
    public StreamPanelWindow Probes { get; set; }

    public StreamPanelBake Bake { get; set; }

    /// <summary>Forgets the cells and the regions without light; the host adds the current ones after it.</summary>
    public void ClearCells()
    {
        _unlit.Clear();
        _cells.Clear();
        Array.Clear(_counts);
    }

    /// <summary>The world was closed: no button, no map, until the next one is shown.</summary>
    public void Reset()
    {
        Available = false;
        Focus = null;
        Rain = Moisture = Probes = default;
        Bake = default;
        _regions.Clear();
        ClearCells();
    }

    public void AddCell(StreamPanelPhase phase, Vector3 min, Vector3 max)
    {
        _cells.Add((phase, OnPlan(min), OnPlan(max)));
        _counts[(int)phase]++;
    }

    /// <summary>A region without light, or with an old one: it is shaded on the map.</summary>
    public void AddUnlit(Vector3 min, Vector3 max) => _unlit.Add((OnPlan(min), OnPlan(max)));

    public void AddRegion(string name, Vector3 min, Vector3 max) => _regions.Add((name, OnPlan(min), OnPlan(max)));

    internal void DrawToolbarButton(Ui ui)
    {
        if (!Available)
            return;
        ui.SameRow();
        if (ui.Button("流式格子", UiButtonKind.Quiet, UiIcon.None, "俯视看哪些格子在加载、已启用、已释放，以及加载队列和显存", Open))
            Open = !Open;
        ui.Anchor("toolbar.stream");
        if (GpuBytes > GpuBudget)
            ui.Badge(ui.Theme.Warning);
    }

    /// <param name="besideRight">Points taken by a panel at the right edge of the view (the tuning panel), 0 without one.</param>
    internal void Draw(Ui ui, float besideRight)
    {
        if (!Available || !Open)
            return;
        var open = true;
        using (var panel = ui.Panel("stream", "流式格子", ref open, new UiPlacement(UiAnchor.TopRight, Width, 0f, new Vector2(besideRight, 0f), Pinned: true)))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
        DrawCorner(ui);
    }

    private void DrawContents(Ui ui)
    {
        _boxes.Clear();
        _marks.Clear();
        foreach (var region in _unlit)
            _boxes.Add(new UiMapBox(region.Min, region.Max, ui.Theme.TextMuted with { W = 0.25f }));
        for (var phase = StreamPanelPhase.Released; phase <= StreamPanelPhase.Active; phase++)
        {
            foreach (var cell in _cells)
            {
                if (cell.Phase == phase)
                    _boxes.Add(new UiMapBox(cell.Min, cell.Max, ColorOf(ui, phase)));
            }
        }
        foreach (var region in _regions)
            _boxes.Add(new UiMapBox(region.Min, region.Max, ui.Theme.TextSecondary, region.Name));
        // Usually the same square: one frame, so that the names do not lie on each other.
        var isShared = OnPlan(Rain.Min) == OnPlan(Moisture.Min) && OnPlan(Rain.Max) == OnPlan(Moisture.Max);
        AddWindow(ui, Rain, isShared ? "遮雨图、潮湿" : "遮雨图");
        if (!isShared)
            AddWindow(ui, Moisture, "潮湿");
        AddWindow(ui, Probes, "探针");
        _marks.Add(new UiMapMark(OnPlan(Camera), ui.Theme.TextPrimary, Facing(CameraForward)));
        if (Focus is { } focus)
            _marks.Add(new UiMapMark(OnPlan(focus), ui.Theme.Accent));
        ui.Map("stream.map", MapHeight, OnPlan(Focus ?? Camera), _span, _boxes, _marks);
        ui.Text($"启用 {_counts[(int)StreamPanelPhase.Active]}", UiTone.Success);
        ui.SameRow();
        ui.Text($"请求 {_counts[(int)StreamPanelPhase.Requested]}", UiTone.Warning);
        ui.SameRow();
        ui.Muted($"释放 {_counts[(int)StreamPanelPhase.Released]}");
        ui.Small("蓝点是玩家，白点是相机；上北下南（-Z 朝上）");
        ui.Number(new UiField("范围") { Tooltip = "俯视图左右两边相距多少米" }, ref _span, 96f, new UiRange(24f, 2048f, " m", 0));
        ui.Space();
        ui.Text($"画面 {Shown} / {Wanted} 块");
        if (GpuBytes > GpuBudget)
            ui.Text($"显存 {GpuBytes / 1048576.0:0.0} / {GpuBudget >> 20} MB，超出预算", UiTone.Warning);
        else
            ui.Text($"显存 {GpuBytes / 1048576.0:0.0} / {GpuBudget >> 20} MB");
        if (Cards > 0 || Decals > 0)
            ui.Text($"植被卡片 {Cards}，贴花 {Decals}");
        DrawWindow(ui, Rain, "遮雨图");
        DrawWindow(ui, Moisture, "潮湿度场");
        DrawWindow(ui, Probes, "探针");
        DrawBake(ui);
        if (Waits > 0)
            ui.Text($"模拟等过 {Waits} 次加载", UiTone.Warning);
        else
            ui.Muted("模拟没有等过加载");
    }

    private void AddWindow(Ui ui, in StreamPanelWindow window, string name)
    {
        if (window.Total > 0)
            _boxes.Add(new UiMapBox(OnPlan(window.Min), OnPlan(window.Max), ui.Theme.Accent, name));
    }

    private static void DrawWindow(Ui ui, in StreamPanelWindow window, string name)
    {
        if (window.Total > 0)
            ui.Text($"{name} {window.Loaded} / {window.Total} 块", window.Loaded < window.Total ? UiTone.Warning : UiTone.Primary);
    }

    private void DrawBake(Ui ui)
    {
        if (Bake.Regions == 0)
            return;
        if (Bake.Failed > 0)
            ui.Text($"{Bake.Failed} 个区域烘焙失败，原因见日志", UiTone.Error);
        if (Bake.Ready == Bake.Regions)
            ui.Muted("间接光已全部烘好");
        else if (Bake.Baking.Length > 0)
            ui.Text($"已烘 {Bake.Ready} / {Bake.Regions} 个区域，正在烘 {Bake.Baking}", UiTone.Warning);
        else
            ui.Text($"已烘 {Bake.Ready} / {Bake.Regions} 个区域", UiTone.Warning);
        ui.Tooltip("图上浅灰的区域还没有烘好，先用环境光或旧的间接光");
    }

    private void DrawCorner(Ui ui)
    {
        using var corner = ui.Toast("stream.corner", GpuBytes > GpuBudget ? UiTone.Warning : UiTone.Accent, anchor: UiAnchor.BottomLeft);
        if (corner.Visible)
            ui.Text($"加载队列 {Queue}   本帧上传 {UploadedBytes / 1024.0:0} KB");
    }

    private static Vector4 ColorOf(Ui ui, StreamPanelPhase phase) => phase switch
    {
        StreamPanelPhase.Requested => ui.Theme.Warning,
        StreamPanelPhase.Active => ui.Theme.Success,
        _ => ui.Theme.TextMuted,
    };

    private static Vector2 OnPlan(Vector3 point) => new(point.X, point.Z);

    private static Vector2 Facing(Vector3 forward)
    {
        var plan = OnPlan(forward);
        return plan.LengthSquared() < 1e-6f ? Vector2.Zero : Vector2.Normalize(plan);
    }
}
