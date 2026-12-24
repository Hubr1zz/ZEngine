using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>The components of the selected entity, drawn from their field tables or by the <see cref="IInspector"/> of an extension.</summary>
internal sealed class InspectorPanel
{
    public const string Id = "inspector";

    private readonly EditorApp _app;
    private readonly EditorContext _editor;
    private readonly EntitySource _entities;
    private readonly SkyMaterialView _sky;
    private readonly Dictionary<string, InspectorContext> _contexts = new(StringComparer.Ordinal);
    private readonly List<(InspectorContext Context, string Title, IInspector? Inspector)> _shown = [];
    private readonly UiInput _componentFilter = new();
    private (int Document, int Selection, EditorExtensions? Extensions) _cached = (-1, -1, null);
    private ComposedEntity? _entity;
    private string _name = "";
    private string _prefab = "";
    private string[] _removedParts = [];
    private bool _hasOverrides;

    public InspectorPanel(EditorApp app, EditorContext editor)
    {
        _app = app;
        _editor = editor;
        _entities = new EntitySource(editor);
        _sky = new SkyMaterialView(app, editor);
    }

    public void Draw(Ui ui, ref bool open)
    {
        using var panel = ui.DockPanel(Id, "检视", ref open, UiDockSide.Right);
        if (!panel.Visible)
            return;
        Refresh();
        if (_entity == null)
        {
            ui.EmptyState(UiIcon.List, "选中一个物体，这里显示它的组件");
            return;
        }
        DrawHeader(ui, _entity);
        foreach (var (context, title, inspector) in _shown)
        {
            if (!DrawComponent(ui, context, title, inspector))
                return;
        }
        _sky.Draw(ui, _entity);
        ui.Space(UiSpace.Md);
        DrawAddComponent(ui, _entity);
    }

    private void DrawHeader(Ui ui, ComposedEntity entity)
    {
        var name = _name;
        var reason = entity.Source.Child.Length > 0 ? "这是预制体里的部件，打开预制体改名" : null;
        var edit = ui.TextLine(new UiField("名字") { Tooltip = "场景文本里的名字，引用会跟着改", DisabledReason = reason }, ref name);
        ui.Anchor("inspector.name");
        if (edit.Changed)
            _app.Rename(entity.Id, name);
        if (_editor.Selection.Count > 1)
            ui.Muted($"选中 {_editor.Selection.Count} 个，改动作用于全部");
        if (_prefab.Length > 0)
            DrawPrefab(ui, entity);
        ui.Space(UiSpace.Xs);
    }

    private void DrawPrefab(Ui ui, ComposedEntity entity)
    {
        var buttons = ui.ButtonWidth("打开") + ui.ButtonWidth("覆盖") + ui.Gap(UiSpace.Sm);
        ui.AlignToFields();
        ui.Icon(UiIcon.Prefab, UiTone.Accent);
        ui.SameRow(UiSpace.Xs);
        ui.AlignToFields();
        ui.Clipped(_prefab, UiTone.Secondary, width: ui.AvailableWidth - buttons - ui.Gap(UiSpace.Sm));
        ui.SameRowRight(buttons);
        using (ui.Disabled(_editor.IsPlaying))
        {
            if (ui.Button("打开", tooltip: "单独编辑这个预制体"))
                _app.OpenPrefab(entity.Source.Source.Prefab!.Text);
        }
        ui.Anchor("inspector.prefab.open");
        ui.SameRow();
        using var menu = ui.Menu("覆盖", tooltip: "这个实例和预制体不同的地方");
        if (!menu.Visible)
        {
            ui.Anchor("inspector.prefab.overrides");
            return;
        }
        DrawOverrides(ui, entity);
    }

    // A method of its own: the lambdas would allocate their captures every frame, with the menu closed too.
    private void DrawOverrides(Ui ui, ComposedEntity entity)
    {
        if (ui.MenuItem("全部恢复为预制体的值", enabled: _hasOverrides))
            _editor.Edit("恢复为预制体的值", change => change.RevertAll(entity.Id));
        ui.Anchor("overrides.revert");
        if (ui.MenuItem("全部应用到预制体", enabled: _hasOverrides))
            _editor.Edit("应用到预制体", change => change.ApplyAll(entity.Id));
        ui.Anchor("overrides.apply");
        if (_removedParts.Length == 0)
            return;
        ui.Line();
        ui.Muted("这个实例里删掉的部件");
        foreach (var part in _removedParts)
        {
            if (ui.MenuItem($"放回 {part}"))
                _editor.Edit($"放回 {part}", change => change.RestorePart(entity.Id, part));
        }
    }

    // False when the component is gone and the rest of the list is out of date.
    private bool DrawComponent(Ui ui, InspectorContext context, string title, IInspector? inspector)
    {
        var type = context.Type;
        ui.Space(UiSpace.Xs);
        var open = ui.Group(title, type.Id, defaultOpen: true, id: type.Id);
        ui.Anchor(Names.Component(type.Id));
        using (var menu = ui.ContextMenu(Names.Component(type.Id), ui.RightClicked))
        {
            if (menu.Visible)
            {
                var removed = ui.MenuItem("删除组件", enabled: type.Id != SceneNames.TransformId);
                ui.Anchor("component.delete");
                if (removed)
                {
                    RemoveComponent(type, title);
                    return false;
                }
            }
        }
        if (!open)
            return true;
        context.Ui = ui;
        using var scope = ui.Scope(type.Id);
        if (inspector == null)
        {
            context.Fields();
            return true;
        }
        try
        {
            inspector.Draw(context);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An extension that throws must not take the editor with it.
            ui.Notice(UiTone.Error, $"自定义检视器 {inspector.GetType().Name} 出错：{e.Message}");
        }
        return true;
    }

    private void RemoveComponent(ComponentType type, string title)
    {
        string[] ids = [.. _editor.Selection.Ids.Where(id => _editor.Scene.Find(id)?.Source.Has(type.Id) == true)];
        _editor.Edit($"删除组件 {title}", edit =>
        {
            foreach (var id in ids)
                edit.RemoveComponent(id, type.Id);
        });
    }

    private void DrawAddComponent(Ui ui, ComposedEntity entity)
    {
        using var menu = ui.Menu("添加组件", UiIcon.Add);
        if (!menu.Visible)
        {
            ui.Anchor("inspector.add");
            return;
        }
        if (ui.Appearing)
            _componentFilter.Set("");
        ui.Input("##component", _componentFilter, "搜索组件", ui.Points(260f), focus: ui.Appearing, icon: UiIcon.Search);
        foreach (var type in _editor.Document.Registry.Types)
        {
            if (entity.Source.Has(type.Id) || !Matches(type))
                continue;
            var clicked = ui.MenuItem(EditorIcons.Title(type), shortcut: type.Id);
            ui.Anchor(Names.NewComponent(type.Id));
            if (!clicked)
                continue;
            string[] ids = [.. _editor.Selection.Ids];
            _editor.Edit($"添加组件 {EditorIcons.Title(type)}", edit =>
            {
                foreach (var id in ids)
                    edit.AddComponent(id, type.Id);
            });
            return;
        }
    }

    private bool Matches(ComponentType type) => _componentFilter.Text.Length == 0 || type.Id.Contains(_componentFilter.Text, StringComparison.OrdinalIgnoreCase) || type.Hint.Contains(_componentFilter.Text, StringComparison.OrdinalIgnoreCase);

    private void Refresh()
    {
        var key = (_editor.Document.Version, _editor.Selection.Version, _app.Extensions);
        if (key == _cached)
            return;
        _cached = key;
        _shown.Clear();
        _entity = _editor.Active;
        if (_entity == null)
            return;
        _name = _entity.Name;
        var source = _entity.Source.Source;
        _prefab = source.Prefab == null ? "" : source.Prefab.Text[SceneNames.PrefabPrefix.Length..];
        _removedParts = [.. source.Removed.Keys];
        _hasOverrides = source.Prefab != null && (_removedParts.Length > 0 || PrefabOperations.Overrides(_entity.Source.File, source.Id, _editor.Document.Prefabs).Count > 0);
        // The transform first, then in the order the scene text has them.
        foreach (var id in _entity.Source.Values.Keys.Select(path => path.Component).Distinct().OrderBy(id => id != SceneNames.TransformId).ThenBy(id => id, StringComparer.Ordinal))
        {
            var type = _editor.Document.Registry.Find(id)!;
            if (!_contexts.TryGetValue(id, out var context) || context.Type != type)
                _contexts[id] = context = new InspectorContext(_editor, _app.Assets, _entities, type);
            context.Show(_entity);
            _shown.Add((context, EditorIcons.Title(type), _app.Extensions.InspectorOf(type)));
        }
    }
}
