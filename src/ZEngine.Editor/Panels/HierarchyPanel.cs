using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>The tree of entities: selection, parents by dragging, the object menu.</summary>
internal sealed class HierarchyPanel
{
    public const string Id = "hierarchy";
    private const string DragKind = "entity";

    private readonly record struct Row(ComposedEntity Entity, string Name, string Label, UiRowLook Look)
    {
        public bool IsRegion => Look.Icon == UiIcon.Region;
    }

    private readonly EditorApp _app;
    private readonly EditorContext _editor;
    private readonly UiInput _filter = new();
    private readonly List<Row> _rows = [];
    private readonly HashSet<string> _toggled = new(StringComparer.Ordinal);
    private (int Document, int Selection, int Toggles, int Dirty, string Filter) _cached = (-1, -1, 0, -1, "");
    private int _toggles;
    private int _seenSelection = -1;
    private string? _scrollTo;
    private string? _rangeStart;

    public HierarchyPanel(EditorApp app, EditorContext editor)
    {
        _app = app;
        _editor = editor;
    }

    public void Draw(Ui ui, ref bool open)
    {
        using var panel = ui.DockPanel(Id, _app.HasUnsaved ? "层级 ●" : "层级", ref open, UiDockSide.Left);
        if (!panel.Visible)
            return;
        ui.Input("##search", _filter, "搜索物体", ui.AvailableWidth - ui.FieldHeight - ui.Gap(UiSpace.Xs), icon: UiIcon.Search);
        ui.SameRow(UiSpace.Xs);
        if (ui.IconButton(UiIcon.Add, "新建空物体"))
            _app.AddEmpty();
        ui.Anchor("hierarchy.add");
        using var scroll = ui.Scroll("##tree");
        if (!scroll.Visible)
            return;
        Reveal();
        Refresh();
        if (_rows.Count == 0)
        {
            ui.EmptyState(UiIcon.Cube, _filter.Text.Length > 0 ? "没有匹配的物体" : "场景是空的。从下面的资产面板把东西拖进画面");
            return;
        }
        for (var i = 0; i < _rows.Count; i++)
        {
            if (DrawRow(ui, i))
                break;
        }
        if (ui.RestOfPanel("##rest"))
            _editor.Selection.Clear();
        if (ui.DropTarget(DragKind, out var dragged, out _))
            Reparent(dragged, null);
    }

    // True when the list changed while it is drawn.
    private bool DrawRow(Ui ui, int index)
    {
        var (entity, name, label, look) = _rows[index];
        var row = ui.TreeRow(entity.Id, label, look);
        ui.Anchor(Names.Entity(name));
        if (_scrollTo == entity.Id)
        {
            ui.ScrollToHere();
            _scrollTo = null;
        }
        if (entity.Source.Child.Length == 0 && !_rows[index].IsRegion)
            ui.DragSource(DragKind, entity.Id, look.Icon, label);
        if (ui.DropTarget(DragKind, out var dragged, out _))
        {
            Reparent(dragged, _rows[index].IsRegion ? null : entity.Id);
            return true;
        }
        if (row.Toggled)
        {
            Toggle(entity.Id);
            return true;
        }
        if (row.Clicked)
            Click(ui, index);
        else if (row.ContextMenu && !_editor.Selection.Contains(entity.Id))
            Select(entity.Id);
        if (row.DoubleClicked)
            _app.Focus();
        using var menu = ui.ContextMenu(entity.Id, row.ContextMenu);
        if (menu.Visible)
            _app.DrawObjectMenu(ui);
        return false;
    }

    private void Click(Ui ui, int index)
    {
        var id = _rows[index].Entity.Id;
        var selection = _editor.Selection;
        if (ui.CtrlHeld)
        {
            if (selection.Contains(id))
                selection.Remove(id);
            else
                selection.Add(id);
            _rangeStart = id;
            _seenSelection = selection.Version;
            return;
        }
        var from = ui.ShiftHeld ? _rows.FindIndex(row => row.Entity.Id == _rangeStart) : -1;
        if (from < 0)
        {
            Select(id);
            return;
        }
        var (first, last) = (Math.Min(from, index), Math.Max(from, index));
        selection.Set([.. _rows.Skip(first).Take(last - first + 1).Select(row => row.Entity.Id).Where(other => other != id), id]);
        _seenSelection = selection.Version;
    }

    private void Select(string id)
    {
        _editor.Selection.Set(id);
        _rangeStart = id;
        _seenSelection = _editor.Selection.Version;
    }

    private void Reparent(string dragged, string? parent)
    {
        IReadOnlyList<string> ids = _editor.Selection.Contains(dragged) ? [.. _editor.Selection.Ids] : [dragged];
        _editor.Edit(parent == null ? "移到最上层" : $"挂到 {SceneNames.NameOf(parent)}", edit =>
        {
            foreach (var entity in SceneEdit.TopLevel(edit.Scene, ids).ToArray())
                edit.SetParent(entity.Id, parent);
        });
    }

    private void Toggle(string id)
    {
        if (!_toggled.Remove(id))
            _toggled.Add(id);
        _toggles++;
    }

    // Prefab instances are closed at first, groups open.
    private bool IsOpen(ComposedEntity entity) => entity.Source.Source.Prefab == null != _toggled.Contains(entity.Id);

    // Something selected in the picture opens its ancestors and comes into view.
    private void Reveal()
    {
        if (_seenSelection == _editor.Selection.Version)
            return;
        _seenSelection = _editor.Selection.Version;
        if (_editor.Active is not { } active)
            return;
        for (var above = active.Parent; above != null; above = above.Parent)
        {
            if (!IsOpen(above))
                Toggle(above.Id);
        }
        if (_editor.Document.RegionMap?.Of(active.Source.File) is { } region && region.Id != active.Id && !IsOpen(_editor.Scene.Find(region.Id)!))
            Toggle(region.Id);
        _scrollTo = active.Id;
    }

    private void Refresh()
    {
        var key = (_editor.Document.Version, _editor.Selection.Version, _toggles, _editor.Document.DirtyFiles.Count, _filter.Text);
        if (key == _cached)
            return;
        _cached = key;
        _rows.Clear();
        var map = _filter.Text.Length > 0 ? null : _editor.Document.RegionMap;
        foreach (var region in map?.Regions ?? [])
            AddRegion(region);
        if (map != null)
            return;
        foreach (var entity in _editor.Scene.Entities)
        {
            if (_filter.Text.Length > 0)
            {
                if (entity.Name.Contains(_filter.Text, StringComparison.OrdinalIgnoreCase))
                    _rows.Add(MakeRow(entity, entity.Name, 0, null));
            }
            else if (entity.Parent == null)
                AddTree(entity, 0);
        }
    }

    // A region is a file, so it stands above what is written in it.
    private void AddRegion(Region region)
    {
        var entity = _editor.Scene.Find(region.Id)!;
        var open = IsOpen(entity);
        var isDirty = _editor.Document.DirtyFiles.Contains(region.File.Path, StringComparer.OrdinalIgnoreCase);
        var row = MakeRow(entity, entity.Name, 0, open);
        _rows.Add(row with { Look = row.Look with { Note = isDirty ? "●" : null } });
        if (!open)
            return;
        foreach (var other in _editor.Scene.Entities)
        {
            if (other.Source.File == region.File && other.Id != region.Id && (other.Parent == null || other.Parent.Id == region.Id))
                AddTree(other, 1);
        }
    }

    private void AddTree(ComposedEntity entity, int depth)
    {
        var open = IsOpen(entity);
        bool? arrow = entity.Children.Count == 0 ? null : open;
        _rows.Add(MakeRow(entity, entity.Name[(entity.Name.LastIndexOf('.') + 1)..], depth, arrow));
        if (!open)
            return;
        foreach (var child in entity.Children)
            AddTree(child, depth + 1);
    }

    private Row MakeRow(ComposedEntity entity, string label, int depth, bool? open)
    {
        var isPart = entity.Source.Child.Length > 0;
        var look = new UiRowLook(EditorIcons.Of(entity))
        {
            Depth = depth,
            Open = open,
            Selected = _editor.Selection.Contains(entity.Id),
            Tone = isPart ? UiTone.Secondary : UiTone.Primary,
            IconTone = entity.Source.Source.Prefab != null && !isPart ? UiTone.Accent : UiTone.Secondary,
        };
        return new Row(entity, entity.Name, label, look);
    }
}
