using System.Diagnostics;
using System.Numerics;
using ZEngine.Tools.Kit;
using ZEngine.UI;

namespace ZEngine.Editor;

/// <summary>
/// The 界面 panel: makes the game's menus (<c>.ui</c>) without code or text. Left the control tree, in the middle the
/// screen as the game draws it, right the properties of the selected control. Every change goes to the file at once and on the
/// editor's undo stack. The engine's own screens are read-only until they are copied into the game.
/// </summary>
[Panel("ui", "界面", Side = UiDockSide.Center)]
internal sealed class UiPanel : EditorPanel, IDisposable
{
    private const float TreeWidth = 215f;
    private const float FieldsWidth = 300f;
    private const string DragKind = "ui.control";

    private static readonly (string Label, Vector2 Size)[] _sizes = [("1280 × 720", new(1280f, 720f)), ("1920 × 1080", new(1920f, 1080f)), ("2560 × 1440", new(2560f, 1440f)), ("窄窗口 480 × 640", new(480f, 640f))];

    private static readonly string[] _sizeAnchors = ["ui.size.0", "ui.size.1", "ui.size.2", "ui.size.3"];

    private readonly record struct Row(string Name, string Label, UiRowLook Look, string Anchor);

    private readonly List<Row> _rows = [];
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    private readonly NameDialog _nameDialog = new();
    private readonly UiPropertyFields _fields = new();
    private readonly UiSetting _scale = PlayerSettings.Create().Definition(PlayerSettings.UiScale);
    private UiPreview? _preview;
    private UiFileEdits? _file;
    private EditorContext _editor = null!;
    private Action<string> _tell = null!;
    private IReadOnlyList<UiScreenFile> _screens = [];
    private string[] _screenNames = [];
    private string? _loadError;
    private (UiScreenFile File, DateTime Written)? _failed;
    private string _selected = "";
    private string? _scrollTo;
    private (UiFileEdits? File, int Version, string Selected, int Toggles) _listed;
    private int _toggles;
    private int _styleVersion;
    private int _historyVersion;
    private int _assetVersion = -1;
    private Vector2 _lastMouse;
    private UiPictureView _view;
    private long _clock;
    private float _seconds;

    public override void Draw(EditorContext editor, Ui ui)
    {
        _editor = editor;
        Begin(ui);
        var preview = _preview!;
        DrawBar(ui, preview);
        DrawNotice(ui);
        if (_file == null)
        {
            if (ui.EmptyState(UiIcon.Edit, "还没有打开界面。从左上角选一个，或新建", "新建菜单界面"))
                AskNew(UiTemplates.Menu);
        }
        else
            DrawFile(ui, preview, _file);
        _nameDialog.Draw(ui);
    }

    // ---- state -----------------------------------------------------------------------------------------------

    private void Begin(Ui ui)
    {
        if (_preview == null)
        {
            _tell = text => _editor.Say(text, isProblem: true);
            _preview = new UiPreview(_editor, _tell);
            _styleVersion = _preview.Screens.Version;
            ListScreens();
            if (_screens.FirstOrDefault(screen => screen.IsGame) is { } first)
                Open(first);
            else if (_screens.Count > 0)
                Open(_screens[0]);
        }
        var now = Stopwatch.GetTimestamp();
        _seconds = _clock == 0 ? 0f : MathF.Min((float)Stopwatch.GetElapsedTime(_clock, now).TotalSeconds, 0.25f);
        _clock = now;
        if (!ui.WidgetActive)
            _file?.Commit();
        Poll();
        // Keys such as Delete would otherwise reach the selected object of the scene.
        if (ui.PanelFocused)
            _editor.TakeKeys();
    }

    private void Poll()
    {
        // An undo or redo wrote the file.
        var undone = _historyVersion != _editor.Document.History.Version;
        _historyVersion = _editor.Document.History.Version;
        _file?.Poll(_seconds, undone);
        if (_failed is { } failed && File.GetLastWriteTimeUtc(failed.File.Path) != failed.Written)
            Open(failed.File);
        _preview!.Screens.Poll(_seconds);
        if (_preview.Screens.Version != _styleVersion)
        {
            _styleVersion = _preview.Screens.Version;
            _file?.Rebuild();
        }
        if (_assetVersion == _editor.Catalog.Version)
            return;
        _assetVersion = _editor.Catalog.Version;
        ListScreens();
    }

    private void ListScreens()
    {
        var screens = _preview!.Screens.List();
        if (screens.SequenceEqual(_screens))
            return;
        _screens = screens;
        _screenNames = [.. screens.Select(screen => screen.Name)];
    }

    private void Open(UiScreenFile screen)
    {
        _file?.Commit();
        _preview!.Stop();
        (_loadError, _failed, _file) = (null, null, null);
        try
        {
            _file = new UiFileEdits(screen, _preview.Screens, () => _editor.Document.History, _tell);
            Select(_file.Document.Root.Name);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            _loadError = $"打不开这个界面，改好文件后会自动打开：{e.Message}";
            _failed = (screen, File.GetLastWriteTimeUtc(screen.Path));
        }
    }

    private void Select(string name)
    {
        _selected = name;
        _scrollTo = name;
        for (var node = _file!.Document.Find(name); node != null && node != _file.Document.Root; node = _file.Document.Find(node.Parent))
        {
            if (_closed.Remove(node.Parent))
                _toggles++;
        }
    }

    private bool CanEdit => _file is { File.IsGame: true, Error: null } && !_editor.IsPlaying && !_preview!.IsTrying;

    // ---- bar -------------------------------------------------------------------------------------------------

    private void DrawBar(Ui ui, UiPreview preview)
    {
        DrawScreenMenu(ui);
        ui.SameRow(UiSpace.Xs);
        DrawNewMenu(ui);
        ui.SameRow(UiSpace.Lg);
        DrawSizeMenu(ui, preview);
        ui.SameRow(UiSpace.Xs);
        DrawScaleMenu(ui, preview);
        if (_file != null)
            DrawZoom(ui);
        ui.SameRow(UiSpace.Lg);
        using (ui.Disabled(_file == null || _file.Error != null))
        {
            if (ui.Button(preview.IsTrying ? "结束试用" : "试用", preview.IsTrying ? UiButtonKind.Attention : UiButtonKind.Primary, preview.IsTrying ? UiIcon.Stop : UiIcon.Play, "像玩家一样点这个菜单；里面改的设置不会保存"))
                ToggleTrial(preview);
        }
        ui.Anchor("ui.try");
        if (_file is not { File.IsGame: true })
            return;
        ui.SameRow();
        ui.AlignToFields();
        ui.Clipped("改动自动保存，Ctrl+Z 撤销", UiTone.Muted);
    }

    private void DrawZoom(Ui ui)
    {
        ui.SameRow(UiSpace.Xs);
        if (ui.Button($"{_view.Shown * 100f:0}%", UiButtonKind.Quiet, UiIcon.Search, "预览缩放：滚轮放大缩小，按住右键拖动。点这里回到整个画面"))
            _view.Zoom = 0f;
        ui.Anchor("ui.zoom");
    }

    private void DrawScreenMenu(Ui ui)
    {
        using var menu = ui.Menu(_file?.File.Name ?? "选择界面", UiIcon.OpenFile, "切换要编辑的界面");
        if (!menu.Visible)
        {
            ui.Anchor("ui.screens");
            return;
        }
        for (var game = 0; game < 2; game++)
        {
            ui.Muted(game == 0 ? "这个游戏的" : "引擎自带的");
            var any = false;
            foreach (var screen in _screens)
            {
                if (screen.IsGame != (game == 0))
                    continue;
                any = true;
                if (ui.MenuItem(screen.Name, _file?.File == screen))
                    Open(screen);
                ui.Anchor(Names.UiScreen(screen.Name));
            }
            if (!any)
                ui.Text("（没有）", UiTone.Muted);
        }
    }

    private void DrawNewMenu(Ui ui)
    {
        using var menu = ui.Menu("新建", UiIcon.Add, "在游戏的 assets/ui 里新建一个界面");
        if (!menu.Visible)
        {
            ui.Anchor("ui.new");
            return;
        }
        if (ui.MenuItem("菜单（压暗画面，居中面板）…", enabled: !_editor.IsPlaying))
            AskNew(UiTemplates.Menu);
        ui.Anchor("ui.new.menu");
        if (ui.MenuItem("空白…", enabled: !_editor.IsPlaying))
            AskNew(UiTemplates.Blank);
        ui.Anchor("ui.new.blank");
    }

    private static void DrawSizeMenu(Ui ui, UiPreview preview)
    {
        var current = 0;
        for (var i = 0; i < _sizes.Length; i++)
        {
            if (_sizes[i].Size == preview.Size)
                current = i;
        }
        using var menu = ui.Menu(_sizes[current].Label, UiIcon.Image,  "预览多大的游戏窗口");
        if (!menu.Visible)
        {
            ui.Anchor("ui.size");
            return;
        }
        for (var i = 0; i < _sizes.Length; i++)
        {
            if (ui.MenuItem(_sizes[i].Label, i == current))
                preview.Size = _sizes[i].Size;
            ui.Anchor(_sizeAnchors[i]);
        }
    }

    private void DrawScaleMenu(Ui ui, UiPreview preview)
    {
        var current = (int)preview.Settings.Get(_scale.Id);
        using var menu = ui.Menu($"界面 {_scale.Choices[current].Label}", UiIcon.Scale,  "玩家在设置里选的界面大小");
        if (!menu.Visible)
        {
            ui.Anchor("ui.scale");
            return;
        }
        for (var i = 0; i < _scale.Choices.Count; i++)
        {
            if (ui.MenuItem(_scale.Choices[i].Label, i == current))
                preview.Settings.Set(_scale.Id, i);
            ui.Anchor(Names.UiScale(_scale.Choices[i].Word));
        }
    }

    private void ToggleTrial(UiPreview preview)
    {
        if (preview.IsTrying)
            preview.Stop();
        else if (_file!.Commit())
            preview.Start(_file.File.Name);
    }

    private void DrawNotice(Ui ui)
    {
        if (_loadError != null)
            ui.Notice(UiTone.Error, _loadError);
        if (_file == null)
            return;
        if (_file.Error != null)
            ui.Notice(UiTone.Error, $"文件写坏了，下面是上一个好的版本，改好文件后会自动恢复：{_file.Error}");
        else if (_editor.IsPlaying)
            ui.Notice(UiTone.Warning, "试玩中，界面只能看。停止试玩后再改");
        else if (!_file.File.IsGame && ui.Notice(UiTone.Muted, "这是引擎自带的界面，所有游戏共用，这里只能看", "复制到这个游戏再改"))
            CopyToGame();
        ui.Anchor("ui.notice");
    }

    // ---- files -----------------------------------------------------------------------------------------------

    private void AskNew(Func<string, string> template) => _nameDialog.Ask("新建界面", "文件名，也是按钮打开它时用的名字", "", "新建", name =>
    {
        if (!UiDocument.IsValidName(name))
            return "只能用小写字母、数字和下划线，以字母开头";
        return Create(name, template(name), "已经有这个名字的界面");
    });

    private void CopyToGame()
    {
        var file = _file!.File;
        if (Create(file.Name, _file.Document.Text, "游戏里已经有这个界面") is { } problem)
            _tell(problem);
        else
            _editor.Say($"已复制到 {_file.File.Shown}，这个游戏从现在起用它");
    }

    // Null when it worked, else what to tell the person.
    private string? Create(string name, string text, string taken)
    {
        var folder = _preview!.Folder;
        var path = Path.Combine(folder.Directory, name + UiDocument.Extension);
        try
        {
            if (File.Exists(path))
                return taken;
            Directory.CreateDirectory(folder.Directory);
            UiFileEdit.Save(path, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"写不了 {path}：{e.Message}";
        }
        ListScreens();
        Open(_screens.First(screen => screen.IsGame && screen.Name == name));
        return null;
    }

    // ---- the open screen -------------------------------------------------------------------------------------

    private void DrawFile(Ui ui, UiPreview preview, UiFileEdits file)
    {
        if (file.Document.Find(_selected) == null)
            Select(file.Document.Root.Name);
        // In a narrow panel all three parts give way.
        var room = ui.AvailableWidth / ui.Scale;
        var narrow = MathF.Min(room / 900f, 1f);
        var (tree, fields) = (TreeWidth * narrow, FieldsWidth * narrow);
        var gap = ui.Gap(UiSpace.Sm) / ui.Scale;
        using (var side = ui.Side("##ui.tree", tree))
        {
            if (side.Visible)
                DrawTree(ui, file);
        }
        ui.SameRow();
        using (var side = ui.Side("##ui.canvas", MathF.Max(room - tree - fields - 2f * gap, 80f)))
        {
            if (side.Visible)
                DrawCanvas(ui, preview, file);
        }
        ui.SameRow();
        using (var side = ui.Side("##ui.fields", 0f))
        {
            if (side.Visible)
                DrawFields(ui, preview, file);
        }
        if (CanEdit)
            Shortcuts(ui);
    }

    private void Shortcuts(Ui ui)
    {
        if (!ui.PanelFocused)
            return;
        if (ui.Pressed(UiKey.Delete))
            Remove();
        if (ui.Pressed(UiKey.D, ctrl: true))
            Duplicate();
    }

    // ---- tree ------------------------------------------------------------------------------------------------

    private void DrawTree(Ui ui, UiFileEdits file)
    {
        using (ui.Disabled(!CanEdit))
        {
            DrawAddMenu(ui);
            var isRoot = _selected == file.Document.Root.Name;
            using (ui.Disabled(isRoot))
            {
                ui.SameRow(UiSpace.Xs);
                if (ui.IconButton(UiIcon.Up, "上移：和上一个控件换位置"))
                    Shift(-1);
                ui.Anchor("ui.up");
                ui.SameRow(UiSpace.Xs);
                if (ui.IconButton(UiIcon.Down, "下移：和下一个控件换位置"))
                    Shift(1);
                ui.Anchor("ui.down");
                ui.SameRow(UiSpace.Xs);
                if (ui.IconButton(UiIcon.Delete, "删除（Delete）"))
                    Remove();
                ui.Anchor("ui.delete");
            }
        }
        using var scroll = ui.Scroll("##ui.rows");
        if (!scroll.Visible)
            return;
        ListRows(file);
        for (var i = 0; i < _rows.Count; i++)
        {
            // True when the tree changed while it is drawn.
            if (DrawRow(ui, _rows[i]))
                return;
        }
    }

    private bool DrawRow(Ui ui, in Row row)
    {
        var (name, label, look, anchor) = row;
        var did = ui.TreeRow(name, label, look);
        ui.Anchor(anchor);
        if (_scrollTo == name)
        {
            ui.ScrollToHere();
            _scrollTo = null;
        }
        if (CanEdit && look.Depth > 0)
            ui.DragSource(DragKind, name, look.Icon, label);
        if (CanEdit && ui.DropTarget(DragKind, out var dragged, out _))
        {
            Drop(dragged, name);
            return true;
        }
        if (did.Toggled)
        {
            if (!_closed.Remove(name))
                _closed.Add(name);
            _toggles++;
            return true;
        }
        if (did.Picked)
            _selected = name;
        using var menu = ui.ContextMenu(name, did.ContextMenu);
        return menu.Visible && DrawControlMenu(ui, look.Depth == 0);
    }

    private bool DrawControlMenu(Ui ui, bool isRoot)
    {
        var edits = CanEdit && !isRoot;
        var copied = ui.MenuItem("复制一份", enabled: edits, shortcut: "Ctrl+D");
        ui.Anchor("ui.duplicate");
        var removed = ui.MenuItem("删除", enabled: edits, shortcut: "Delete");
        if (copied)
            Duplicate();
        if (removed)
            Remove();
        return copied || removed;
    }

    private void DrawAddMenu(Ui ui)
    {
        using var menu = ui.Menu("添加", UiIcon.Add, "选中容器时加到里面，否则加在选中的控件后面");
        if (!menu.Visible)
        {
            ui.Anchor("ui.add");
            return;
        }
        for (var type = UiControlType.Column; type <= UiControlType.Dropdown; type++)
        {
            if (type == UiControlType.Column)
                ui.Muted("容器");
            if (type == UiControlType.Text)
                ui.Muted("内容");
            if (ui.MenuItem(UiSchema.Types[(int)type].Label))
                Add(type);
            ui.Anchor(Names.UiAdd(UiSchema.Word(type)));
        }
    }

    private void ListRows(UiFileEdits file)
    {
        var key = (file, file.Version, _selected, _toggles);
        if (key == _listed)
            return;
        _listed = key;
        _rows.Clear();
        ListRow(file.Document, file.Document.Root, 0);
    }

    private void ListRow(UiDocument document, UiNode node, int depth)
    {
        var children = document.ChildrenOf(node.Name).ToList();
        var open = !_closed.Contains(node.Name);
        var look = new UiRowLook(UiTemplates.Icon(node.Type))
        {
            Depth = depth,
            Open = children.Count == 0 ? null : open,
            Selected = node.Name == _selected,
            Tone = node.Get("visible") == "false" ? UiTone.Muted : UiTone.Primary,
            Note = Short(node.Get("text")) ?? UiSchema.Types[(int)node.Type].Label,
        };
        _rows.Add(new Row(node.Name, node.Name, look, Names.UiRow(node.Name)));
        if (!open)
            return;
        foreach (var child in children)
            ListRow(document, child, depth + 1);
    }

    private static string? Short(string? text) => text is { Length: > 8 } ? text[..7] + "…" : text;

    // ---- changes ---------------------------------------------------------------------------------------------

    private void Add(UiControlType type)
    {
        var document = _file!.Document;
        var selected = document.Find(_selected)!;
        var inside = UiSchema.IsContainer(selected.Type);
        var parent = inside ? selected : document.Find(selected.Parent)!;
        var name = document.FreeName(UiSchema.Word(type));
        if (_file.Edit($"添加{UiSchema.Types[(int)type].Label}", before => before.AddControl(name, type, parent.Name, inside ? null : selected.Name, UiTemplates.Start(type, parent.Type))))
            Select(name);
    }

    private void Remove()
    {
        var name = _selected;
        var document = _file!.Document;
        if (document.Root.Name == name)
            return;
        var siblings = document.ChildrenOf(document.Find(name)!.Parent).Select(node => node.Name).ToList();
        var place = siblings.IndexOf(name);
        // What stood behind it is selected next, so that Delete can be pressed again.
        var next = siblings.Count == 1 ? document.Find(name)!.Parent : siblings[place == siblings.Count - 1 ? place - 1 : place + 1];
        if (_file.Edit($"删除 {name}", before => before.Remove(name)))
            Select(next);
    }

    private void Duplicate()
    {
        var copy = "";
        if (_selected != _file!.Document.Root.Name && _file.Edit($"复制 {_selected}", before => before.Duplicate(_selected, out copy)))
            Select(copy);
    }

    private void Shift(int by)
    {
        var name = _selected;
        var document = _file!.Document;
        var parent = document.Find(name)!.Parent;
        var siblings = document.ChildrenOf(parent).Select(node => node.Name).ToList();
        var place = siblings.IndexOf(name) + by;
        if (place < 0 || place >= siblings.Count)
            return;
        var before = by < 0 ? siblings[place] : siblings.ElementAtOrDefault(place + 1);
        if (_file.Edit($"移动 {name}", old => old.Move(name, parent, before)))
            _scrollTo = name;
    }

    // On a container: into it. On anything else: in front of it.
    private void Drop(string dragged, string target)
    {
        var document = _file!.Document;
        var node = document.Find(target)!;
        if (dragged == target || document.IsInside(target, dragged))
        {
            _tell("控件不能放进自己里面");
            return;
        }
        var into = UiSchema.IsContainer(node.Type);
        if (_file.Edit($"移动 {dragged}", before => before.Move(dragged, into ? target : node.Parent, into ? null : target)))
            Select(dragged);
    }

    private void Rename(string name, string wanted)
    {
        wanted = wanted.Trim();
        if (!UiDocument.IsValidName(wanted))
            _tell("控件名只能用小写字母、数字和下划线，以字母开头");
        else if (_file!.Document.Find(wanted) != null)
            _tell($"已经有叫 {wanted} 的控件");
        else if (_file.Edit($"改名 {name} → {wanted}", before => before.Rename(name, wanted)))
            Select(wanted);
    }

    // ---- properties ------------------------------------------------------------------------------------------

    private void DrawFields(Ui ui, UiPreview preview, UiFileEdits file)
    {
        var node = file.Document.Find(_selected)!;
        using var off = ui.Disabled(!CanEdit);
        var name = node.Name;
        var renamed = ui.TextLine(new UiField("名字") { Tooltip = "文件里的控件名，小写字母、数字和下划线" }, ref name).Changed;
        ui.Anchor("ui.field.name");
        ui.Readout(new UiField("类型") { Tooltip = "控件种类。要换种类，添加一个新的再删掉这个" }, UiSchema.Types[(int)node.Type].Label);
        if (renamed)
            Rename(node.Name, name);
        else
            _fields.Draw(ui, _editor, file, node, preview, _screenNames);
    }

    // ---- picture ---------------------------------------------------------------------------------------------

    private void DrawCanvas(Ui ui, UiPreview preview, UiFileEdits file)
    {
        if (preview.IsTrying)
        {
            DrawTrial(ui, preview);
            return;
        }
        preview.Show(file.Screen);
        var mouse = ui.Picture("##ui.picture", preview.Image, preview.Size, ref _view);
        var shrink = _view.Shown;
        ui.Anchor("ui.canvas");
        ui.BeginPictureMarks();
        var hit = mouse.Hovered ? file.Screen.ControlAt(mouse.Mouse) : null;
        if (hit != null && hit.Name != _selected)
            Frame(ui, hit, shrink, ui.Theme.TextSecondary, 1f);
        if (file.Screen.Find(_selected) is { } selected)
            Frame(ui, selected, shrink, ui.Theme.Accent, 2f);
        foreach (var row in _rows)
        {
            if (file.Screen.Find(row.Name) is { } control && control.Rect != default)
                ui.MarkAnchor(Names.UiCanvas(row.Name), control.Rect.Center * shrink);
        }
        ui.EndMarks();
        if (mouse.Pressed && hit != null)
            Select(hit.Name);
    }

    private static void Frame(Ui ui, UiControl control, float shrink, Vector4 color, float width)
    {
        var rect = control.Rect;
        if (rect != default)
            ui.MarkFrame(new Vector2(rect.X, rect.Y) * shrink, new Vector2(rect.Right, rect.Bottom) * shrink, color, width);
    }

    private void DrawTrial(Ui ui, UiPreview preview)
    {
        var mouse = ui.Picture("##ui.picture", preview.Image, preview.Size, ref _view, wheelZooms: false);
        var shrink = _view.Shown;
        ui.Anchor("ui.canvas");
        var pressed = UiButtons.None;
        if (ui.Pressed(UiKey.Up))
            pressed |= UiButtons.Up;
        if (ui.Pressed(UiKey.Down))
            pressed |= UiButtons.Down;
        if (ui.Pressed(UiKey.Enter))
            pressed |= UiButtons.Confirm;
        if (ui.Pressed(UiKey.Escape))
            pressed |= UiButtons.Back;
        // The mouse outside the picture points at nothing.
        var place = mouse.Hovered || mouse.Held ? mouse.Mouse : new Vector2(-1f);
        var ended = preview.Try(new UiFrameInput(pressed, UiButtons.None, place, place != _lastMouse, mouse.Pressed, mouse.Held, mouse.Wheel), _seconds);
        _lastMouse = place;
        if (preview.Shown is { } screen)
        {
            var nodes = screen.Document.Nodes;
            for (var i = 0; i < nodes.Count; i++)
            {
                if (screen.Find(nodes[i].Name) is { } control && control.Rect != default)
                    ui.MarkAnchor(Names.UiCanvas(control.Name), control.Rect.Center * shrink);
            }
        }
        if (ended == null)
            return;
        preview.Stop();
        _editor.Say(ended);
    }

    public void Dispose() => _preview?.Dispose();
}
