using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

public sealed partial class EditorApp
{
    private static readonly (string Id, string Title)[] _ownPanels = [(HierarchyPanel.Id, "层级"), (InspectorPanel.Id, "检视"), (AssetPanel.Id, "资产"), (DecorPanel.Id, "素材库")];

    private float _toolsWidth;
    private string? _toFront;

    /// <summary>Only there while a world is open.</summary>
    private const string RegionsTitle = "区域";

    /// <summary>The whole view: the bar, the panels, the dialogs, the messages.</summary>
    public void Draw(Ui ui)
    {
        if (!ui.WidgetActive)
            Editor.Commit();
        Editor.KeysTaken = false;
        DrawBar(ui);
        ui.DockArea();
        _viewport.Draw(ui);
        DrawPanels(ui);
        _nameDialog.Draw(ui);
        _dialogs.Draw(ui);
        _play.DrawDialog(ui);
        Shortcuts(ui);
        var theme = ui.Theme;
        _surface.GridStyle = (theme.TextSecondary with { W = 0.5f }, theme.AxisX with { W = 0.8f }, theme.AxisZ with { W = 0.8f });
        _surface.OutlineStyle = (theme.Accent, theme.TextPrimary, ui.Scale);
        DrawMessages(ui);
    }

    private void DrawPanels(Ui ui)
    {
        var open = _local.IsOpen(HierarchyPanel.Id);
        _hierarchy.Draw(ui, ref open);
        _local.SetOpen(HierarchyPanel.Id, open);
        open = _local.IsOpen(InspectorPanel.Id);
        _inspector.Draw(ui, ref open);
        _local.SetOpen(InspectorPanel.Id, open);
        open = _local.IsOpen(AssetPanel.Id);
        _assetPanel.Draw(ui, ref open);
        _local.SetOpen(AssetPanel.Id, open);
        open = _local.IsOpen(DecorPanel.Id);
        _decorPanel.Draw(ui, ref open);
        _local.SetOpen(DecorPanel.Id, open);
        if (Document.World != null)
        {
            open = _local.IsOpen(RegionPanel.Id);
            _regionPanel.Draw(ui, ref open);
            _local.SetOpen(RegionPanel.Id, open);
        }
        foreach (var panel in _extensions.Panels)
        {
            open = _local.IsOpen(panel.Id);
            DrawExtension(ui, panel, ref open);
            _local.SetOpen(panel.Id, open);
        }
        // Opened from the menu: a tab behind another would look like nothing happened.
        if (_toFront != null)
            ui.FocusPanel(_toFront);
        _toFront = null;
    }

    private void DrawExtension(Ui ui, EditorExtensions.Panel panel, ref bool open)
    {
        using var scope = ui.DockPanel(panel.Id, panel.Title, ref open, panel.Side);
        if (!scope.Visible)
            return;
        try
        {
            panel.Content.Draw(Editor, ui);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An extension that throws must not take the editor with it.
            ui.Notice(UiTone.Error, $"这个面板出错：{e.Message}");
        }
    }

    // ---- bar -------------------------------------------------------------------------------------------------

    private void DrawBar(Ui ui)
    {
        using var bar = ui.TopBar();
        if (!bar.Visible)
            return;
        DrawFileMenu(ui);
        ui.SameRow(UiSpace.Xs);
        DrawEditMenu(ui);
        ui.SameRow(UiSpace.Xs);
        DrawWindowMenu(ui);
        DrawExtensionMenus(ui);
        ui.SameRowCentered(PlayController.ButtonsWidth(ui));
        _play.DrawButtons(ui);
        // The width is only known after drawing: one frame late.
        ui.SameRowRight(_toolsWidth);
        var left = Ui.RowLeft;
        Tools.DrawToolbarItems();
        ui.SameRow(UiSpace.Xs);
        _toolsWidth = Ui.RowLeft - left - ui.Gap(UiSpace.Xs);
    }

    private void DrawFileMenu(Ui ui)
    {
        using var menu = ui.Menu("文件");
        if (!menu.Visible)
        {
            ui.Anchor("menu.file");
            return;
        }
        var editing = !Editor.IsPlaying;
        if (ui.MenuItem("新建场景…", enabled: editing, shortcut: "Ctrl+N"))
            AskNewScene();
        ui.Anchor("file.new");
        if (ui.MenuItem("新建世界…", enabled: editing))
            AskNewWorld();
        ui.Anchor("file.new_world");
        if (ui.MenuItem("打开…", enabled: editing, shortcut: "Ctrl+O"))
            _dialogs.ShowScenes();
        ui.Anchor("file.open");
        if (ui.MenuItem("保存", enabled: editing, shortcut: "Ctrl+S"))
            Save();
        ui.Anchor("file.save");
        ui.Line();
        if (ui.MenuItem("退出"))
            RequestClose();
        ui.Anchor("file.quit");
    }

    internal void AskNewScene() => Guarded(() => _nameDialog.Ask("新建场景", $"写到 {Folder("scenes")}，里面先有一个机位和一盏太阳", "", "新建", CreateScene));

    internal void AskNewWorld() => Guarded(() => _nameDialog.Ask("新建世界", $"写到 {Folder("worlds")} 下的同名文件夹，里面先有一个区域、一个机位和一盏太阳", "", "新建", CreateWorld));

    private void DrawEditMenu(Ui ui)
    {
        using var menu = ui.Menu("编辑");
        if (!menu.Visible)
        {
            ui.Anchor("menu.edit");
            return;
        }
        var history = Document.History;
        if (ui.MenuItem($"撤销 {history.NextUndo?.Name}", enabled: history.NextUndo != null, shortcut: "Ctrl+Z"))
            Undo();
        ui.Anchor("edit.undo");
        if (ui.MenuItem($"重做 {history.NextRedo?.Name}", enabled: history.NextRedo != null, shortcut: "Ctrl+Y"))
            Redo();
        ui.Anchor("edit.redo");
        ui.Line();
        DrawObjectMenu(ui);
    }

    /// <summary>What can be done with the selected entities: the 编辑 menu and the right click menus of the picture and the tree.</summary>
    internal void DrawObjectMenu(Ui ui)
    {
        var any = Editor.Selection.Count > 0;
        var active = Editor.Active;
        if (ui.MenuItem("复制", enabled: any, shortcut: "Ctrl+C"))
            Copy(ui);
        ui.Anchor("object.copy");
        if (ui.MenuItem("粘贴", shortcut: "Ctrl+V"))
            Paste(ui);
        ui.Anchor("object.paste");
        if (ui.MenuItem("原地复制", enabled: any, shortcut: "Ctrl+D"))
            Duplicate();
        ui.Anchor("object.duplicate");
        if (ui.MenuItem("删除", enabled: any, shortcut: "Delete"))
            Delete();
        ui.Anchor("object.delete");
        ui.Line();
        if (ui.MenuItem("看向它", enabled: any, shortcut: "F"))
            Focus();
        ui.Anchor("object.focus");
        if (ui.MenuItem("改名…", enabled: active != null && active.Source.Child.Length == 0, shortcut: "F2"))
            AskRename();
        ui.Anchor("object.rename");
        if (ui.MenuItem("新建空物体"))
            AddEmpty();
        ui.Anchor("object.empty");
        ui.Line();
        DrawPrefabMenu(ui, active);
    }

    private void DrawPrefabMenu(Ui ui, ComposedEntity? active)
    {
        var editing = !Editor.IsPlaying;
        if (active?.Source.Source.Prefab is not { } prefab)
        {
            if (ui.MenuItem("存为预制体…", enabled: active != null && editing))
                AskCreatePrefab();
            ui.Anchor("object.prefab");
            return;
        }
        if (ui.MenuItem("打开预制体", enabled: editing))
            OpenPrefab(prefab.Text);
        ui.Anchor("object.prefab.open");
        if (active.Source.Child.Length > 0)
            return;
        var id = active.Id;
        if (ui.MenuItem("全部恢复为预制体的值"))
            Editor.Edit("恢复为预制体的值", edit => edit.RevertAll(id));
        ui.Anchor("object.prefab.revert");
        if (ui.MenuItem("全部应用到预制体"))
            Editor.Edit("应用到预制体", edit => edit.ApplyAll(id));
        ui.Anchor("object.prefab.apply");
        if (ui.MenuItem("存为另一个预制体…", enabled: editing))
            AskCreatePrefab();
        ui.Anchor("object.prefab");
    }

    private void DrawWindowMenu(Ui ui)
    {
        using var menu = ui.Menu("窗口");
        if (!menu.Visible)
        {
            ui.Anchor("menu.window");
            return;
        }
        foreach (var (id, title) in _ownPanels)
            PanelItem(ui, id, title);
        if (Document.World != null)
            PanelItem(ui, RegionPanel.Id, RegionsTitle);
        if (_extensions.Panels.Count > 0)
            ui.Line();
        foreach (var panel in _extensions.Panels)
            PanelItem(ui, panel.Id, panel.Title);
        ui.Line();
        if (ui.MenuItem("地面网格", ShowsGrid))
            ShowsGrid = !ShowsGrid;
        if (ui.MenuItem("试玩时也显示标记", ShowsMarksInPlay))
            ShowsMarksInPlay = !ShowsMarksInPlay;
        foreach (var overlay in _extensions.Overlays)
        {
            var shown = _local.IsOpen(overlay.OpenKey);
            if (ui.MenuItem($"视口叠加：{overlay.Title}", shown))
                _local.SetOpen(overlay.OpenKey, !shown);
            ui.Anchor(Names.Overlay(overlay.Id));
        }
        if (ui.MenuItem("恢复默认布局"))
            ui.ResetLayout();
        ui.Anchor("window.reset");
    }

    private void PanelItem(Ui ui, string id, string title)
    {
        var open = _local.IsOpen(id);
        if (ui.MenuItem(title, open))
        {
            _local.SetOpen(id, !open);
            if (!open)
                _toFront = id;
        }
        ui.Anchor(Names.Window(id));
    }

    private void DrawExtensionMenus(Ui ui)
    {
        foreach (var (name, entries) in _extensions.Menus)
        {
            ui.SameRow(UiSpace.Xs);
            using var menu = ui.Menu(name);
            if (!menu.Visible)
            {
                ui.Anchor(Names.Menu(name));
                continue;
            }
            foreach (var item in entries)
            {
                var clicked = ui.MenuItem(item.Label);
                ui.Anchor(Names.Menu(item.Label));
                if (clicked)
                    Run(item);
            }
        }
    }

    private void Run(EditorExtensions.MenuEntry item)
    {
        try
        {
            item.Run(Editor);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Editor.Say($"{item.Label} 出错：{e.Message}", isProblem: true);
        }
    }

    // ---- keys ------------------------------------------------------------------------------------------------

    private void Shortcuts(Ui ui)
    {
        if (ui.Pressed(UiKey.F5))
            _play.Toggle();
        if (ui.Pressed(UiKey.F6))
            _play.TogglePause();
        if (ui.Pressed(UiKey.F7))
            _play.Step();
        if (_viewport.Looking)
            return;
        if (ui.Pressed(UiKey.S, ctrl: true))
            Save();
        if (ui.Pressed(UiKey.N, ctrl: true))
            AskNewScene();
        if (ui.Pressed(UiKey.O, ctrl: true) && !Editor.IsPlaying)
            _dialogs.ShowScenes();
        if (ui.Pressed(UiKey.Z, ctrl: true))
            Undo();
        if (ui.Pressed(UiKey.Y, ctrl: true) || ui.Pressed(UiKey.Z, ctrl: true, shift: true))
            Redo();
        if (Editor.KeysTaken)
            return;
        if (ui.Pressed(UiKey.C, ctrl: true))
            Copy(ui);
        if (ui.Pressed(UiKey.V, ctrl: true))
            Paste(ui);
        if (ui.Pressed(UiKey.D, ctrl: true))
            Duplicate();
        if (ui.Pressed(UiKey.Delete))
            Delete();
        // While the game runs, letters belong to it.
        if (Editor.IsPlaying)
            return;
        if (ui.Pressed(UiKey.F))
            Focus();
        if (ui.Pressed(UiKey.F2))
            AskRename();
    }

    // ---- messages --------------------------------------------------------------------------------------------

    private void TakeMessages()
    {
        while (Document.TryTakeMessage(out var message))
        {
            _messages.Add((message, _time));
            if (_messages.Count > 4)
                _messages.RemoveAt(0);
        }
    }

    private void DrawMessages(Ui ui)
    {
        TakeMessages();
        // Problems stay three times as long: they have to be read.
        while (_messages.Count > 0 && OpacityOf(ui, _messages[0]) <= 0f)
            _messages.RemoveAt(0);
        if (_messages.Count == 0)
            return;
        var problem = false;
        foreach (var (message, _) in _messages)
            problem |= message.IsProblem;
        using var toast = ui.Toast("##editor.messages", problem ? UiTone.Warning : UiTone.Success, OpacityOf(ui, _messages[^1]));
        if (!toast.Visible)
            return;
        foreach (var (message, _) in _messages)
            ui.Text(message.Text, message.IsProblem ? UiTone.Warning : UiTone.Primary);
    }

    private float OpacityOf(Ui ui, in (DocumentMessage Message, double Since) entry)
    {
        var age = _time - entry.Since;
        return ui.NoticeOpacity(entry.Message.IsProblem ? age / 3.0 : age);
    }
}
