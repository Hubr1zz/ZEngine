using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>The questions about files: which scene, what to do with unsaved changes, whose value wins after a change from outside.</summary>
internal sealed class SceneDialogs
{
    private const string ScenesId = "scenes";
    private const string UnsavedId = "unsaved";
    private const string ConflictsId = "conflicts";

    private readonly EditorApp _app;
    private readonly UiInput _filter = new();
    private List<(string Path, string Label)> _scenes = [];
    private IReadOnlyList<MergeConflict> _conflicts = [];
    private Action? _then;
    private string? _open;
    private bool _show;

    public SceneDialogs(EditorApp app)
    {
        _app = app;
    }

    public void ShowScenes()
    {
        var root = _app.Editor.AssetRoot;
        var worlds = FilesIn(WorldFile.Extension);
        // The files of a world open together, by its own name.
        var regions = worlds.SelectMany(RegionsOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _scenes = [.. worlds.Concat(FilesIn(SceneFile.SceneExtension).Where(path => !regions.Contains(Path.GetFullPath(path)))).Select(path => (path, Path.GetRelativePath(root, path).Replace('\\', '/')))];
        _filter.Set("");
        Show(ScenesId);
    }

    private string[] FilesIn(string extension) => [.. _app.Editor.Host.AssetFolders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*" + extension, SearchOption.AllDirectories)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    private static IEnumerable<string> RegionsOf(string path)
    {
        try
        {
            return WorldFile.Load(path).RegionFiles.Select(Path.GetFullPath);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            // Opening it says what is wrong; until then its files are in the list by themselves.
            return [];
        }
    }

    /// <summary>Asks what to do with unsaved changes, then goes on with <paramref name="then"/> unless cancelled.</summary>
    public void ShowUnsaved(Action then)
    {
        // Asked again by the person once the conflicts are settled.
        if (_open == ConflictsId)
            return;
        _then = then;
        Show(UnsavedId);
    }

    /// <summary>Adds to the ones not answered yet.</summary>
    public void ShowConflicts(IReadOnlyList<MergeConflict> conflicts)
    {
        _conflicts = [.. _conflicts.Where(old => !conflicts.Any(conflict => (conflict.File, conflict.Entity, conflict.Key) == (old.File, old.Entity, old.Key))), .. conflicts];
        Show(ConflictsId);
    }

    private void Show(string id)
    {
        _open = id;
        _show = true;
    }

    public void Draw(Ui ui)
    {
        if (_open is not { } id)
            return;
        if (_show)
            ui.OpenModal(id);
        _show = false;
        switch (id)
        {
            case ScenesId:
                DrawScenes(ui);
                break;
            case UnsavedId:
                DrawUnsaved(ui);
                break;
            default:
                DrawConflicts(ui);
                break;
        }
    }

    private void Close(Ui ui)
    {
        ui.CloseModal();
        _open = null;
    }

    private void DrawScenes(Ui ui)
    {
        var open = true;
        using var dialog = ui.Modal(ScenesId, "打开场景或世界", ref open, new UiPlacement(UiAnchor.Center, 520f, 0f));
        if (!dialog.Visible || ui.CancelPressed)
        {
            if (dialog.Visible)
                ui.CloseModal();
            _open = null;
            return;
        }
        ui.Input("##search", _filter, "搜索", ui.AvailableWidth, focus: ui.Appearing, icon: UiIcon.Search);
        string? picked = null;
        using (var list = ui.Scroll("##scenes", 300f))
        {
            if (list.Visible)
                picked = DrawSceneList(ui);
        }
        ui.Space();
        var wantsNew = ui.Button("新建场景…", UiButtonKind.Primary, UiIcon.Add);
        ui.Anchor("scenes.new");
        ui.SameRow();
        var wantsWorld = ui.Button("新建世界…", icon: UiIcon.Region, tooltip: "由多个区域组成，走到哪里加载到哪里");
        ui.Anchor("scenes.new_world");
        ui.SameRow();
        var cancelled = ui.Button("取消");
        if (picked == null && !wantsNew && !wantsWorld && !cancelled)
            return;
        Close(ui);
        if (wantsNew)
            _app.AskNewScene();
        else if (wantsWorld)
            _app.AskNewWorld();
        else if (picked != null)
            _app.Guarded(() => _app.OpenScene(picked));
    }

    private string? DrawSceneList(Ui ui)
    {
        string? picked = null;
        var any = false;
        foreach (var (path, label) in _scenes)
        {
            if (_filter.Text.Length > 0 && !label.Contains(_filter.Text, StringComparison.OrdinalIgnoreCase))
                continue;
            any = true;
            var isOpen = string.Equals(path, _app.Editor.Document.Path, StringComparison.OrdinalIgnoreCase);
            if (ui.TreeRow(path, label, new UiRowLook(WorldFile.IsWorld(path) ? UiIcon.World : UiIcon.Room) { Selected = isOpen }).Clicked)
                picked = path;
            ui.Anchor(Names.Scene(label));
        }
        if (!any)
            ui.EmptyState(UiIcon.World, _scenes.Count == 0 ? "还没有场景，先新建一个" : "没有匹配的场景");
        return picked;
    }

    private void DrawUnsaved(Ui ui)
    {
        var open = true;
        using var dialog = ui.Modal(UnsavedId, "还有没保存的改动", ref open, new UiPlacement(UiAnchor.Center, 420f, 0f));
        if (!dialog.Visible)
        {
            _open = null;
            return;
        }
        foreach (var file in _app.Editor.Document.DirtyFiles)
            ui.Clipped(Path.GetFileName(file));
        if (_app.Tools.TuningEdits > 0)
            ui.Text($"{_app.Tools.TuningEdits} 个参数");
        ui.Space();
        var saves = ui.Button("保存", UiButtonKind.Primary) || ui.EnterPressed;
        ui.Anchor("unsaved.save");
        ui.SameRow();
        var discards = ui.Button("不保存");
        ui.Anchor("unsaved.discard");
        ui.SameRow();
        var cancelled = ui.Button("取消") || ui.CancelPressed;
        if (!saves && !discards && !cancelled)
            return;
        Close(ui);
        if (cancelled || (saves && !_app.Save()))
            return;
        _then!();
    }

    private void DrawConflicts(Ui ui)
    {
        var open = true;
        using var dialog = ui.Modal(ConflictsId, "外部也改了同样的地方", ref open, new UiPlacement(UiAnchor.Center, 620f, 0f));
        if (!dialog.Visible || ui.CancelPressed)
        {
            // Closing keeps what is open, like the first button.
            if (dialog.Visible)
                ui.CloseModal();
            _open = null;
            _conflicts = [];
            return;
        }
        ui.Muted("文件在编辑器外面被改过，这些地方和没保存的改动撞上了：");
        using (var list = ui.Scroll("##conflicts", Math.Clamp(28f * _conflicts.Count + 10f, 60f, 300f)))
        {
            foreach (var conflict in _conflicts)
            {
                if (list.Visible)
                    ui.Clipped(Describe(conflict));
            }
        }
        ui.Space();
        var keeps = ui.Button("保留我的", UiButtonKind.Primary);
        ui.Anchor("conflicts.mine");
        ui.SameRow();
        var takes = ui.Button("采用外部的");
        ui.Anchor("conflicts.theirs");
        if (!keeps && !takes)
            return;
        Close(ui);
        var answered = _conflicts;
        _conflicts = [];
        // Refused: the message says why, and nothing is decided yet.
        if (takes && !_app.Editor.Document.TakeTheirs(answered))
            ShowConflicts(answered);
    }

    private static string Describe(MergeConflict conflict)
    {
        var file = Path.GetFileName(conflict.File);
        if (conflict.IsWholeFile)
            return $"{file}：两边合不到一起，只能整个文件选一边";
        return $"{file} {SceneNames.NameOf(conflict.Entity)} {conflict.Key}：我的 {Side(conflict.Mine)}，外部 {Side(conflict.Theirs)}";
    }

    private static string Side(string? text) => text switch
    {
        null => "删除",
        "" => "有改动",
        _ => text,
    };
}
