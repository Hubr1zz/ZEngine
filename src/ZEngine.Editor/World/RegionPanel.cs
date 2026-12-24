using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The regions of the open world (docs/引擎内表现设计.md 14): the list with what is unsaved, how the chosen one loads, the
/// passages between them, and what does not fit together.
/// </summary>
internal sealed class RegionPanel
{
    public const string Id = "regions";

    private static readonly UiRange _distance = new(0f, 256f, "m", 0);
    private static readonly UiRange _free = UiRange.Free(1, 0.05f, "");

    private readonly record struct RegionRow(Region Region, string? Note, RegionPaletteLook Palettes);

    private readonly record struct PassageRow(WorldPassage Passage, string Label, string? Problem);

    private readonly EditorApp _app;
    private readonly EditorContext _editor;
    private readonly RegionMoistureGroup _moisture;
    private readonly List<RegionRow> _regions = [];
    private readonly List<PassageRow> _passages = [];
    private (int Version, int Selection, int Dirty, int Palettes) _cached = (-1, -1, -1, -1);
    private string? _region;
    private string? _passage;

    public RegionPanel(EditorApp app, EditorContext editor)
    {
        _app = app;
        _editor = editor;
        _moisture = new RegionMoistureGroup(editor);
    }

    private SceneDocument Document => _editor.Document;

    public void Draw(Ui ui, ref bool open)
    {
        using var panel = ui.DockPanel(Id, "区域", ref open, UiDockSide.Left);
        if (!panel.Visible)
            return;
        if (Document.RegionMap == null)
        {
            ui.EmptyState(UiIcon.Region, "正在编辑预制体。回到世界后，这里列出它的区域");
            return;
        }
        Refresh();
        using (ui.Disabled(_editor.IsPlaying))
        {
            DrawMisplaced(ui);
            DrawRegions(ui);
            ui.Space();
            DrawPassages(ui);
            ui.Space();
            DrawStreaming(ui);
        }
    }

    private void Refresh()
    {
        var key = (Document.Version, _editor.Selection.Version, Document.DirtyFiles.Count, _editor.RegionPalettes.Version);
        if (key == _cached)
            return;
        _cached = key;
        _regions.Clear();
        _passages.Clear();
        var map = Document.RegionMap!;
        foreach (var region in map.Regions)
        {
            var isDirty = Document.DirtyFiles.Contains(region.File.Path, StringComparer.OrdinalIgnoreCase);
            var count = region.File.Entities.Count - 1;
            var palettes = _editor.RegionPalettes.Of(region.Id);
            _regions.Add(new RegionRow(region, (palettes.IsDefault ? "默认  " : "") + (region.FarOnly ? "远景 " : "") + $"{count} 个{(isDirty ? " ●" : "")}", palettes));
        }
        foreach (var passage in Document.World!.Passages)
            _passages.Add(new PassageRow(passage, $"{SceneNames.NameOf(passage.From)} — {SceneNames.NameOf(passage.To)}", ProblemOf(map, passage)));
        if (map.Find(_editor.Active?.Id ?? "") is { } chosen)
            _region = chosen.Id;
        if (_region == null || map.Find(_region) == null)
            _region = map.Regions[0].Id;
        if (_passages.All(row => row.Passage.Name != _passage))
            _passage = null;
    }

    private static string? ProblemOf(RegionMap map, in WorldPassage passage)
    {
        foreach (var id in (ReadOnlySpan<string>)[passage.From, passage.To])
        {
            if (map.Find(id) is not { } region)
                return $"没有叫 {SceneNames.NameOf(id)} 的区域了，删掉这条通路才能试玩";
            if (!RegionMap.IsTouching(passage, region))
                return $"没有碰到 {region.Name}，放回相接处才能试玩";
        }
        return null;
    }

    private void DrawMisplaced(Ui ui)
    {
        var count = Document.Misplaced.Count;
        if (count == 0)
            return;
        if (ui.Notice(UiTone.Warning, $"{count} 个物体写在别的区域的文件里", "整理归属"))
            _editor.Edit("整理归属", edit => edit.MoveHome());
        ui.Anchor("regions.settle");
    }

    private void DrawRegions(Ui ui)
    {
        foreach (var (region, note, palettes) in _regions)
        {
            var row = ui.TreeRow(region.Id, region.Name, new UiRowLook(UiIcon.Region) { Selected = region.Id == _region, Note = note, Colors = palettes.Strip, Problem = palettes.Problem });
            ui.Anchor(Names.Region(region.Name));
            if (row.ProblemClicked)
                _editor.RegionPalettes.OpenProblem(region.Id);
            if (row.Picked)
                Select(region);
            if (row.DoubleClicked)
                _app.Focus();
            using var menu = ui.ContextMenu(region.Id, row.ContextMenu);
            if (menu.Visible)
                DrawRegionMenu(ui, region);
        }
        ui.Space(UiSpace.Xs);
        if (ui.Button("新建区域…", icon: UiIcon.Add, tooltip: "在选中的区域东边，一样大"))
            _app.AskNewRegion(_region!);
        ui.Anchor("regions.add");
        ui.SameRow();
        DrawConnect(ui);
        if (Document.RegionMap!.Find(_region!) is not { } chosen)
            return;
        DrawLoading(ui, chosen);
        _moisture.Draw(ui, chosen, _app.WorldMoisture);
    }

    private void Select(Region region)
    {
        _region = region.Id;
        _editor.Selection.Set(region.Id);
    }

    private void DrawRegionMenu(Ui ui, Region region)
    {
        if (ui.MenuItem("看向它", shortcut: "双击"))
            _app.Focus();
        if (ui.MenuItem("改名…"))
            _app.AskRename();
        ui.Anchor("region.rename");
        if (ui.MenuItem("移出世界", enabled: _regions.Count > 1))
            _editor.Edit($"移出区域 {region.Name}", edit => edit.RemoveRegion(region.Id));
        ui.Anchor("region.remove");
    }

    private void DrawConnect(Ui ui)
    {
        using var disabled = ui.Disabled(_regions.Count < 2);
        using var menu = ui.Menu("连通", UiIcon.Link, "在选中的区域和另一个区域相接的地方开一条通路");
        if (!menu.Visible)
        {
            ui.Anchor("regions.connect");
            return;
        }
        foreach (var (region, _, _) in _regions)
        {
            if (region.Id == _region)
                continue;
            var clicked = ui.MenuItem(region.Name);
            ui.Anchor(Names.Connect(region.Name));
            if (clicked)
                Connect(_region!, region.Id);
        }
    }

    private void Connect(string from, string to)
    {
        string? name = null;
        if (_editor.Edit($"连通 {SceneNames.NameOf(from)} 和 {SceneNames.NameOf(to)}", edit => name = edit.AddPassage(from, to)))
            _passage = name;
    }

    private void DrawLoading(Ui ui, Region region)
    {
        ui.Space(UiSpace.Xs);
        using var properties = ui.Properties(marks: false);
        var distance = region.ViewDistance;
        if (ui.Number(new UiField("视距") { Tooltip = "相机离这个区域的内容多近时加载它的画面" }, ref distance, null, _distance).Changed)
            SetDistance(region, distance);
        ui.Anchor("regions.view_distance");
        var farOnly = region.FarOnly;
        if (ui.Toggle(new UiField("只做远景") { Tooltip = "只有画面，玩家走不进去：模拟不加载它的碰撞" }, ref farOnly).Changed)
            SetFarOnly(region, farOnly);
        ui.Anchor("regions.far_only");
    }

    // Methods of their own: a lambda in a method that runs every frame would allocate its captures every frame.
    private void SetDistance(Region region, float value) => _editor.Preview("region.view_distance", $"改视距 {region.Name}", edit => edit.Set(region.Id, "region", "view_distance", FieldText.Format(MathF.Round(value))));

    private void SetFarOnly(Region region, bool value) => _editor.Edit($"{region.Name} 只做远景", edit => edit.Set(region.Id, "region", "far_only", value ? "1" : "0"));

    private void DrawPassages(Ui ui)
    {
        ui.Heading("通路");
        if (_passages.Count == 0)
        {
            ui.Wrapped(_regions.Count < 2 ? "有两个区域以后，可以用“连通”开一条通路" : "还没有通路。选一个区域，点“连通”", UiTone.Muted);
            return;
        }
        foreach (var (passage, label, problem) in _passages)
        {
            var row = ui.TreeRow(passage.Name, label, new UiRowLook(UiIcon.Link) { Selected = passage.Name == _passage, Tone = problem == null ? UiTone.Primary : UiTone.Warning });
            ui.Anchor(Names.Passage(passage.Name));
            if (row.Picked)
                _passage = passage.Name;
        }
        foreach (var row in _passages)
        {
            if (row.Passage.Name == _passage)
                DrawPassage(ui, row);
        }
    }

    private void DrawPassage(Ui ui, in PassageRow row)
    {
        var passage = row.Passage;
        if (row.Problem != null)
            ui.Notice(UiTone.Warning, row.Problem);
        using (ui.Properties(marks: false))
        {
            var position = passage.Position;
            if (ui.Vector(new UiField("位置") { Tooltip = "中心，单位米" }, ref position, null, _free).Changed)
                Place(passage, position, passage.Size);
            var size = passage.Size;
            if (ui.Vector(new UiField("开口") { Tooltip = "三个方向的宽度，单位米；要同时碰到两个区域" }, ref size, null, _free).Changed)
                Place(passage, passage.Position, Vector3.Max(size, Vector3.Zero));
        }
        if (ui.Button("放回相接处", tooltip: "区域搬动以后用：移到两个区域现在相接的地方"))
            Change("放回通路", passage.Name, (edit, name) => edit.ResetPassage(name));
        ui.Anchor("passage.reset");
        ui.SameRow();
        if (ui.Button("删除", icon: UiIcon.Delete))
            Change("删除通路", passage.Name, (edit, name) => edit.RemovePassage(name));
        ui.Anchor("passage.remove");
    }

    private void Place(WorldPassage passage, Vector3 position, Vector3 size) => _editor.Preview("passage", $"改通路 {passage.Name}", edit => edit.SetPassage(passage.Name, position, size));

    private void Change(string verb, string name, Action<SceneEdit, string> change) => _editor.Edit($"{verb} {name}", edit => change(edit, name));

    private void DrawStreaming(Ui ui)
    {
        if (!ui.Group("流式加载", defaultOpen: false))
            return;
        var stream = Document.World!.Stream;
        using var properties = ui.Properties(marks: false);
        DrawNumber(ui, "格子", "cell", "加载的最小单位，边长", stream.Cell, "m");
        DrawNumber(ui, "活动半径", "active_radius", "玩家周围这么近的格子一定已经加载", stream.ActiveRadius, "m");
        DrawNumber(ui, "最快速度", "focus_speed", "玩家最快能跑多快，决定提前多远加载", stream.FocusSpeed, "m/s");
        DrawNumber(ui, "保留余量", "keep_margin", "走开多远以后才卸载", stream.KeepMargin, "m");
    }

    private void DrawNumber(Ui ui, string label, string key, string tooltip, float value, string unit)
    {
        if (ui.Number(new UiField(label) { Id = key, Tooltip = tooltip }, ref value, null, UiRange.Free(1, 0.1f, unit)).Changed)
            SetStream(label, key, value);
    }

    private void SetStream(string label, string key, float value) => _editor.Preview("stream." + key, $"改{label}", edit => edit.SetStream(key, FieldText.Format(value)));
}
