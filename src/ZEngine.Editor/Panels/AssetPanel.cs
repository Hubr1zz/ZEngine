using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>Everything that can be dragged into the picture: groups on the left, tiles with a search box on the right.</summary>
internal sealed class AssetPanel
{
    public const string Id = "assets";

    /// <summary>Kind of the drag (<see cref="Ui.DragSource"/>); its value is <see cref="AssetEntry.Key"/>.</summary>
    public const string DragKind = Ui.AssetDrag;

    private readonly EditorApp _app;
    private readonly UiInput _filter = new();
    private readonly List<AssetEntry> _shown = [];
    private string? _group;
    private string _selected = "";
    private (int Version, string? Group, string Filter) _cached = (-1, null, "");

    public AssetPanel(EditorApp app)
    {
        _app = app;
    }

    public void Draw(Ui ui, ref bool open)
    {
        using var panel = ui.DockPanel(Id, "资产", ref open, UiDockSide.Bottom);
        if (!panel.Visible)
            return;
        using (var side = ui.Side("##groups", 130f))
        {
            if (side.Visible)
                DrawGroups(ui);
        }
        ui.SameRow();
        using var rest = ui.Side("##contents", 0f);
        if (!rest.Visible)
            return;
        ui.Input("##search", _filter, "搜索名字或文件夹", ui.Points(260f), icon: UiIcon.Search);
        ui.Anchor("assets.search");
        using var scroll = ui.Scroll("##tiles");
        if (scroll.Visible)
            DrawTiles(ui);
    }

    private void DrawGroups(Ui ui)
    {
        if (ui.TreeRow("all", "全部", new UiRowLook(UiIcon.None) { Selected = _group == null }).Picked)
            _group = null;
        foreach (var group in _app.Assets.Groups)
        {
            if (ui.TreeRow(group, group, new UiRowLook(UiIcon.None) { Selected = _group == group }).Picked)
                _group = group;
            ui.Anchor(Names.Group(group));
        }
    }

    private void DrawTiles(Ui ui)
    {
        Refresh();
        if (_shown.Count == 0)
        {
            ui.EmptyState(UiIcon.Search, _filter.Text.Length > 0 ? "没有匹配的资产" : "这里还没有资产。把文件放进资产目录，会自动出现");
            return;
        }
        ui.BeginTiles();
        foreach (var entry in _shown)
        {
            var tile = ui.Tile(entry.Key, entry.Label, entry.Icon, _selected == entry.Key, iconTone: entry.PrefabId != null ? UiTone.Accent : UiTone.Secondary);
            ui.Anchor(Names.Asset(entry.Key));
            if (tile.Picked)
                _selected = entry.Key;
            if (!ui.DragSource(DragKind, entry.Key, entry.Icon, entry.Label))
                ui.Tooltip(entry.Item != null ? "拖进视口摆放" : entry.Key);
            if (tile.DoubleClicked && entry.PrefabId is { } prefab)
                _app.OpenPrefab(prefab);
            else if (tile.DoubleClicked)
                _app.PlaceInView(entry.Key);
            using var menu = ui.ContextMenu(entry.Key, tile.ContextMenu);
            if (menu.Visible)
                DrawMenu(ui, entry);
        }
    }

    private void DrawMenu(Ui ui, AssetEntry entry)
    {
        if (ui.MenuItem("放到画面中央"))
            _app.PlaceInView(entry.Key);
        ui.Anchor("asset.place");
        if (entry.PrefabId is { } prefab)
        {
            if (ui.MenuItem("打开预制体", enabled: !_app.Editor.IsPlaying, shortcut: "双击"))
                _app.OpenPrefab(prefab);
            ui.Anchor("asset.open");
            if (ui.MenuItem("改名…", enabled: !_app.Editor.IsPlaying))
                _app.AskRenamePrefab(prefab);
            ui.Anchor("asset.rename");
        }
        if (entry.Item == null && ui.MenuItem("复制路径"))
            ui.Clipboard = entry.Key;
    }

    private void Refresh()
    {
        var key = (_app.Assets.Version, _group, _filter.Text);
        if (key == _cached)
            return;
        _cached = key;
        _shown.Clear();
        foreach (var entry in _app.Assets.Entries)
        {
            if ((_group == null || entry.Group == _group) && Matches(entry))
                _shown.Add(entry);
        }
    }

    private bool Matches(AssetEntry entry) => _filter.Text.Length == 0 || entry.Key.Contains(_filter.Text, StringComparison.OrdinalIgnoreCase) || entry.Label.Contains(_filter.Text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Names of UI parts for scripts, each made once so drawing does not allocate.</summary>
internal static class Names
{
    private static readonly Dictionary<(string Prefix, string Name), string> _names = [];

    public static string Group(string name) => Of("assets.", name);

    public static string Asset(string key) => Of("asset.", key);

    public static string Decor(string path) => Of("decor.", path);

    public static string DecorFolder(string folder) => Of("decor.folder.", folder);

    public static string Entity(string name) => Of("row.", name);

    public static string Field(string key) => Of("field.", key);

    public static string Component(string id) => Of("component.", id);

    public static string NewComponent(string id) => Of("add.", id);

    public static string Scene(string label) => Of("scene.", label);

    public static string Window(string id) => Of("window.", id);

    public static string Overlay(string id) => Of("overlay.", id);

    public static string Region(string name) => Of("region.", name);

    public static string View(string name) => Of("view.", name);

    public static string Connect(string name) => Of("connect.", name);

    public static string Passage(string name) => Of("passage.", name);

    public static string Menu(string name) => Of("menu.", name);

    public static string UiScreen(string name) => Of("ui.screen.", name);

    public static string UiScale(string word) => Of("ui.scale.", word);

    public static string UiAdd(string type) => Of("ui.add.", type);

    public static string UiRow(string control) => Of("ui.row.", control);

    public static string UiCanvas(string control) => Of("ui.canvas.", control);

    public static string UiField(string key) => Of("ui.field.", key);

    private static string Of(string prefix, string name)
    {
        if (!_names.TryGetValue((prefix, name), out var full))
            _names.Add((prefix, name), full = prefix + name);
        return full;
    }
}
