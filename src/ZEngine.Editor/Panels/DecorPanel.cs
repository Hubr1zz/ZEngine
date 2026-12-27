using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>素材库: the reusable dressing of <see cref="DecorLibrary"/> with pictures; models are dragged into the view like assets.</summary>
internal sealed class DecorPanel : IDisposable
{
    public const string Id = "decor";

    /// <summary>Points, wider than the tiles of the asset panel: here one looks for a shape, not for a name.</summary>
    private const float TileWidth = 132f;

    /// <summary>Pictures decoded per frame, so that opening the panel does not stop the view.</summary>
    private const int LoadsPerFrame = 6;

    private readonly EditorApp _app;
    private readonly UiInput _filter = new();
    private readonly List<DecorItem> _shown = [];
    private readonly Dictionary<string, UiImage?> _pictures = new(StringComparer.OrdinalIgnoreCase);
    private DecorLibrary _library = DecorLibrary.Scan("", []);
    private string? _folder;
    private string _selected = "";
    private int _version = -1;
    private (int Version, string? Folder, string Filter) _cached = (-1, null, "");

    public DecorPanel(EditorApp app)
    {
        _app = app;
    }

    public void Draw(Ui ui, ref bool open)
    {
        using var panel = ui.DockPanel(Id, "素材库", ref open, UiDockSide.Bottom);
        if (!panel.Visible)
            return;
        Refresh();
        using (var side = ui.Side("##folders", 130f))
        {
            if (side.Visible)
                DrawFolders(ui);
        }
        ui.SameRow();
        using var rest = ui.Side("##contents", 0f);
        if (!rest.Visible)
            return;
        ui.Input("##search", _filter, "搜索名字", ui.Points(260f), icon: UiIcon.Search);
        ui.Anchor("decor.search");
        using var scroll = ui.Scroll("##tiles");
        if (scroll.Visible)
            DrawTiles(ui);
    }

    private void DrawFolders(Ui ui)
    {
        if (ui.TreeRow("all", "全部", new UiRowLook(UiIcon.None) { Selected = _folder == null }).Picked)
            _folder = null;
        foreach (var (folder, label) in _library.Folders)
        {
            if (ui.TreeRow(folder, label, new UiRowLook(UiIcon.None) { Selected = _folder == folder }).Picked)
                _folder = folder;
            ui.Anchor(Names.DecorFolder(folder));
        }
    }

    private void DrawTiles(Ui ui)
    {
        if (_shown.Count == 0)
        {
            ui.EmptyState(UiIcon.Search, _library.Items.Length > 0 ? "没有匹配的素材" : "这里还没有素材。放进资产目录的 decor 文件夹，会自动出现");
            return;
        }
        var loads = LoadsPerFrame;
        ui.BeginTiles();
        foreach (var item in _shown)
        {
            var tile = ui.Tile(item.Path, item.Name, item.IsModel ? UiIcon.Model : UiIcon.Image, _selected == item.Path, PictureOf(item, ref loads), widthPoints: TileWidth);
            ui.Anchor(Names.Decor(item.Path));
            if (tile.Picked)
                _selected = item.Path;
            if (!item.IsModel)
                ui.Tooltip("贴图：右键复制切片名，写进 .dressing 使用");
            else if (!ui.DragSource(AssetPanel.DragKind, item.Path, UiIcon.Model, item.Name))
                ui.Tooltip("拖进视口摆放，双击放到画面中央");
            if (tile.DoubleClicked && item.IsModel)
                _app.PlaceInView(item.Path);
            using var menu = ui.ContextMenu(item.Path, tile.ContextMenu);
            if (menu.Visible)
                DrawMenu(ui, item);
        }
    }

    private void DrawMenu(Ui ui, DecorItem item)
    {
        if (item.IsModel && ui.MenuItem("放到画面中央"))
            _app.PlaceInView(item.Path);
        if (!item.IsModel && ui.MenuItem("复制切片名"))
            ui.Clipboard = item.Name;
        if (ui.MenuItem("复制路径"))
            ui.Clipboard = item.Path;
    }

    private void Refresh()
    {
        if (_version != _app.Assets.Version)
        {
            _version = _app.Assets.Version;
            _library = DecorLibrary.Scan(_app.Editor.AssetRoot, _app.Editor.Host.AssetFolders);
            if (_library.Folders.All(entry => entry.Folder != _folder))
                _folder = null;
            // Between frames: no draw list refers to them.
            ReleasePictures();
        }
        var key = (_version, _folder, _filter.Text);
        if (key == _cached)
            return;
        _cached = key;
        _shown.Clear();
        _shown.AddRange(_library.Items.Where(item => (_folder == null || item.Folder == _folder) && (_filter.Text.Length == 0 || item.Path.Contains(_filter.Text, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>Null = none, or not loaded yet.</summary>
    private UiImage? PictureOf(DecorItem item, ref int loads)
    {
        if (item.Thumbnail == null || _pictures.TryGetValue(item.Thumbnail, out var known))
            return item.Thumbnail == null ? null : _pictures[item.Thumbnail];
        if (loads-- <= 0)
            return null;
        UiImage? picture = null;
        try
        {
            var image = TextureImage.Decode(item.Name, File.ReadAllBytes(item.Thumbnail), false);
            picture = _app.Tools.CreateImage(image.Width, image.Height, image.Mips[0]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Being written, or not a picture: the icon stays.
        }
        _pictures.Add(item.Thumbnail, picture);
        return picture;
    }

    private void ReleasePictures()
    {
        foreach (var picture in _pictures.Values)
        {
            if (picture is { } image)
                _app.Tools.Hide(image);
        }
        _pictures.Clear();
    }

    public void Dispose() => ReleasePictures();
}
