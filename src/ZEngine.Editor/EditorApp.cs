using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>
/// The level editor (docs/编辑器.md): owns the open document, what is drawn of it, the panels and play mode. The host
/// (<see cref="IEditorHost"/>) runs the window loop and calls, every frame after the window's events: <see cref="BeginFrame"/>,
/// <see cref="ToolsHost.Update"/> (which draws the UI through <see cref="IToolsShell"/>), <see cref="EndFrame"/>, <see cref="Render"/>.
/// </summary>
public sealed partial class EditorApp : IToolsShell, IDisposable
{
    private const float PollSeconds = 0.5f;

    private readonly Window _window;
    private readonly EditorSurface _surface;
    private readonly EditorLocalState _local;
    private readonly SceneBuilder _builder;
    private readonly ViewportPanel _viewport;
    private readonly HierarchyPanel _hierarchy;
    private readonly InspectorPanel _inspector;
    private readonly AssetPanel _assetPanel;
    private readonly DecorPanel _decorPanel;
    private readonly RegionPanel _regionPanel;
    private readonly NameDialog _nameDialog = new();
    private readonly SceneDialogs _dialogs;
    private readonly PlayController _play;
    private readonly List<(DocumentMessage Message, double Since)> _messages = [];
    private readonly List<string> _crumbs = [];
    private readonly Stack<CameraPose> _returnPoses = [];
    private CameraPose _viewPose;
    private EditorExtensions _extensions = new();
    private SceneClip? _clip;
    private string? _shownError;
    private string _title = "";
    private double _time;
    private double _nextPoll;
    private int _shownVersion = -1;
    private ComposedScene? _shownStreamed;
    private int _crumbVersion = -1;
    private int _assetVersion = -1;
    private bool _isScratch;

    /// <param name="scenePath">The scene to open; null opens the one of last time, or asks.</param>
    public EditorApp(GpuDevice gpu, Window window, RenderTarget target, ToolsHost tools, IEditorHost host, RenderSettings settings, SceneBuilder builder, string bakeDirectory, string? scenePath, TextWriter log)
    {
        _window = window;
        _builder = builder;
        Tools = tools;
        Settings = settings;
        _local = new EditorLocalState(host.LocalFolder);
        var document = OpenAtStart(host, scenePath);
        View = new SceneView(gpu, target.Format, builder, settings, bakeDirectory, document.Composed, log);
        _surface = new EditorSurface(gpu, target, tools);
        View.Renderer.Overlay = _surface;
        Editor = new EditorContext(host, document, new EditorCamera(View.Scene.DefaultCamera())) { Drawn = View.Scene, Palettes = new PaletteLibrary(host.AssetRoot), LookAt = Focus, NewPicture = label => new EditorPicture(gpu, tools, target.Format, label) };
        _viewPose = Editor.Camera.Pose;
        Assets = new AssetCatalog(Editor, _extensions);
        Editor.Catalog = Assets;
        Editor.RegionPalettes = new RegionPaletteView(Editor, View);
        _viewport = new ViewportPanel(this, Editor, _local);
        _hierarchy = new HierarchyPanel(this, Editor);
        _inspector = new InspectorPanel(this, Editor);
        _assetPanel = new AssetPanel(this);
        _decorPanel = new DecorPanel(this);
        _regionPanel = new RegionPanel(this, Editor);
        _dialogs = new SceneDialogs(this);
        _play = new PlayController(this);
        ReloadExtensions();
        if (_isScratch)
            _dialogs.ShowScenes();
        tools.SetShell(this, _local.ReadLayout());
    }

    /// <summary>The editor as panels and extensions see it.</summary>
    public EditorContext Editor { get; }

    public RenderSettings Settings { get; }

    /// <summary>What is drawn; hosts pass reloaded shaders and parameters to its renderer.</summary>
    public SceneView View { get; }

    /// <summary>Moisture that regions of the open world have by default; null = the world has no moisture field.</summary>
    internal MoistureSettings? WorldMoisture => _builder.WorldMoisture;

    /// <summary>The person chose to leave and nothing unsaved stands in the way.</summary>
    public bool IsClosing { get; private set; }

    /// <summary>With <see cref="IsClosing"/>: the scene to open in a new editor, because it has other parameters.</summary>
    public string? NextScene { get; private set; }

    /// <summary>The scene that was open last on this computer, or null.</summary>
    public static string? LastScene(IEditorHost host) => new EditorLocalState(host.LocalFolder).LastScene;

    /// <summary>The running game, or null.</summary>
    public IPlaySession? Session => _play.Session;

    /// <summary>The running game shows a menu of its own over the picture.</summary>
    internal bool GameMenuOpen => _play.Session?.GameUi is { IsVisible: true };

    /// <summary>The camera of this frame: the editor's, or the game's while it runs.</summary>
    public CameraPose ViewPose => _viewPose;

    internal ToolsHost Tools { get; }

    internal AssetCatalog Assets { get; }

    internal EditorExtensions Extensions => _extensions;

    internal UiImage Picture => _surface.Image;

    internal IReadOnlyList<string> Crumbs => _crumbs;

    internal bool HasUnsaved => Editor.Document.IsDirty && !(_isScratch && !Editor.Document.History.HasSceneChanges);

    private SceneDocument Document => Editor.Document;

    // ---- frame -----------------------------------------------------------------------------------------------

    /// <summary>Files changed outside, the camera, and the game's ticks; before the UI is drawn.</summary>
    public void BeginFrame(Input input, double deltaSeconds)
    {
        _time += deltaSeconds;
        if (_time >= _nextPoll)
        {
            _nextPoll = _time + PollSeconds;
            if (Editor.Palettes.Poll())
                Assets.Invalidate(_extensions);
            PollFiles();
        }
        if (Document.Version != _assetVersion)
        {
            _assetVersion = Document.Version;
            if (Document.Prefabs.Ids.Count() != _prefabCount)
                Assets.Invalidate(_extensions);
            _prefabCount = Document.Prefabs.Ids.Count();
        }
        Assets.Poll();
        if (input.TakeQuitRequest())
            RequestClose();
        _viewport.Fly(input, (float)deltaSeconds);
        _viewPose = _play.Update(input, Editor.Camera.Pose, _viewport.Picture, deltaSeconds);
        UpdateAudio((float)deltaSeconds);
    }

    private int _prefabCount = -1;
    private string? _shownBroken;

    /// <summary>Takes over what the UI changed: the undo step of a finished drag, the drawn scene, the size of the picture.</summary>
    public void EndFrame()
    {
        ShowChanges();
        Editor.RegionPalettes.EndFrame();
        View.Poll(_viewport.IsDragging || Editor.IsPreviewing);
        if (View.Error != _shownError)
        {
            _shownError = View.Error;
            if (_shownError != null)
                Editor.Say($"画面没有更新：{_shownError}", isProblem: true);
        }
        if (View.BrokenModels != _shownBroken)
        {
            _shownBroken = View.BrokenModels;
            if (_shownBroken != null)
                Editor.Say(_shownBroken, isProblem: true);
        }
        var room = _viewport.Room;
        _surface.Resize((int)room.X, (int)room.Y);
        ShowTitle();
        if (Tools.TakeLayout() is { } layout)
            _local.WriteLayout(layout);
    }

    /// <summary>Real seconds since the previous frame for wind, particles and water (<see cref="Renderer.FrameSeconds"/>); null = 1/60 s a frame (tests, scripted runs).</summary>
    public double? FrameSeconds { get; set; }

    /// <summary>Draws the scene into the viewport's picture and the UI into the window.</summary>
    /// <param name="picture">Filled with the viewport's picture, without UI.</param>
    public FrameStats Render(Readback? picture = null)
    {
        Editor.Camera.Update(_viewport.Room, Settings.FovDegrees, _viewPose);
        _play.Session?.Apply(View.Renderer);
        View.Renderer.GameUi = _play.Session?.GameUi;
        _viewport.Outline(_surface.Outline, View.Scene);
        _surface.Renderer = View.Renderer;
        _surface.ViewProjection = Editor.Camera.ViewProjection;
        _surface.CameraPosition = _viewPose.Position;
        _surface.Grid.Visible = ShowsGrid && !Editor.IsPlaying;
        _surface.Grid.Spacing = _viewport.GridSpacing;
        View.Renderer.FrameSeconds = FrameSeconds;
        var own = Settings.DebugView;
        Settings.DebugView = _viewport.DebugView ?? own;
        var stats = View.Renderer.Render(_surface, _viewPose, Settings, picture);
        Settings.DebugView = own;
        return stats;
    }

    /// <summary>Makes a drag or typed value that has ended one undo step and draws what changed.</summary>
    internal void ShowChanges()
    {
        var dragging = _viewport.IsDragging || Editor.IsPreviewing;
        if (_play.Session == null)
            View.Show(Document.Composed, dragging);
        else if (View.IsStreamed)
        {
            View.Show(Document.Composed, dragging);
            if (!dragging && _shownStreamed != Document.Composed)
                ShowStreamed();
        }
        else if (Document.Version != _shownVersion)
        {
            View.Show(Document.Composed, dragging);
            // What cannot be shown leaves the picture of before, with the game's things in it.
            if (View.Error == null)
                ShowPlayAgain();
        }
        _shownVersion = Document.Version;
        Editor.Drawn = View.Scene;
    }

    private void ShowPlayAgain()
    {
        try
        {
            ShowPlay();
        }
        catch (Exception e) when (SceneView.IsContentError(e))
        {
            _play.Abort(e);
        }
    }

    /// <summary>Adds the game's things to the drawn scene.</summary>
    internal void ShowPlay()
    {
        if (ShowStreamed())
            return;
        var scene = View.CopyForPlay();
        _play.Session!.AddTo(scene);
        View.ShowPlay(scene);
        _shownVersion = Document.Version;
    }

    // The world as edited (a single scene is a world of one region): opened anew, so it waits for the end of a drag.
    // False when the session does not stream: a scene that is loaded whole.
    private bool ShowStreamed()
    {
        try
        {
            if (_play.Session!.OpenStreamed(Document.Composed, Document.World) is not { } scene)
                return false;
            _shownStreamed = Document.Composed;
            View.ShowStreamed(scene);
        }
        catch (Exception e) when (View.IsStreamed && SceneView.IsContentError(e))
        {
            _shownStreamed = Document.Composed;
            Editor.Say($"画面没有更新：{e.Message}", isProblem: true);
        }
        return true;
    }

    /// <summary>Back to the scene text alone.</summary>
    internal void ShowEdit()
    {
        _shownStreamed = null;
        View.EndStreamed();
        View.Renderer.SetOccluders([]);
        View.Renderer.ClearMovers();
        View.Renderer.ResetEmitterShares();
        View.Show(Document.Composed, dragging: false);
        _viewPose = Editor.Camera.Pose;
    }

    /// <summary>Parameters were changed (by the 调参 panel or on disk).</summary>
    public void SettingsChanged() => View.SettingsChanged();

    /// <summary>Registers every extension again (a code hot reload changed them).</summary>
    public void ReloadExtensions()
    {
        var fresh = new EditorExtensions();
        try
        {
            BuiltinItems.Register(fresh, Settings);
            GeneratedExtensions.Register(fresh);
            Editor.Host.RegisterExtensions(fresh);
        }
        catch (ArgumentException e)
        {
            Editor.Say($"编辑器扩展没有全部载入：{e.Message}", isProblem: true);
        }
        DisposePanels();
        _extensions = fresh;
        Assets.Invalidate(fresh);
        foreach (var panel in fresh.Panels)
            _local.SetDefaultOpen(panel.Id, panel.Open);
        foreach (var overlay in fresh.Overlays)
            _local.SetDefaultOpen(overlay.OpenKey, overlay.Open);
    }

    private void DisposePanels()
    {
        foreach (var panel in _extensions.Panels)
            (panel.Content as IDisposable)?.Dispose();
    }

    private void PollFiles()
    {
        if (Editor.IsPlaying || Editor.IsPreviewing || _viewport.IsDragging || !Assets.TakeContentChange())
            return;
        var conflicts = Document.PollDisk();
        if (conflicts.Count > 0)
            _dialogs.ShowConflicts(conflicts);
    }

    private void ShowTitle()
    {
        if (Document.Open.Count != _crumbs.Count || _crumbVersion != Document.Version)
        {
            _crumbVersion = Document.Version;
            _crumbs.Clear();
            foreach (var open in Document.Open)
                _crumbs.Add(Path.GetFileNameWithoutExtension(_crumbs.Count == 0 ? Document.Path : open.File.Path));
        }
        var name = _crumbs[0];
        var unsaved = HasUnsaved;
        if (_title.Length > 0 && unsaved == _titleUnsaved && name == _titleName)
            return;
        _titleUnsaved = unsaved;
        _titleName = name;
        _title = unsaved ? $"● {name} - ZEngine 编辑器" : $"{name} - ZEngine 编辑器";
        _window.SetTitle(_title);
    }

    private bool _restarts;
    private bool _titleUnsaved;
    private string _titleName = "";

    // ---- files -----------------------------------------------------------------------------------------------

    private SceneDocument OpenAtStart(IEditorHost host, string? path)
    {
        if (path != null)
            return SceneDocument.Load(path, host.Registry, host.AssetFolders);
        if (_local.LastScene is { } last && File.Exists(last))
        {
            try
            {
                return SceneDocument.Load(last, host.Registry, host.AssetFolders);
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
            {
                // Broken since last time, or a region's file is gone: the person picks another one.
            }
        }
        _isScratch = true;
        return NewDocument(host, FreeScenePath(host, "untitled"), Settings.Exposure);
    }

    private static string FreeScenePath(IEditorHost host, string name)
    {
        var path = ScenePath(host, name);
        for (var i = 2; File.Exists(path); i++)
            path = ScenePath(host, $"{name}_{i}");
        return path;
    }

    internal static string ScenePath(IEditorHost host, string name) => Path.Combine(host.ContentFolder, "scenes", name + SceneFile.SceneExtension);

    internal static string WorldPath(IEditorHost host, string name) => Path.Combine(host.ContentFolder, "worlds", name, name + WorldFile.Extension);

    // A camera and a sun, so the first thing dropped in can be seen.
    private static SceneDocument NewDocument(IEditorHost host, string path, float exposure)
    {
        var document = WorldFile.IsWorld(path) ? SceneDocument.CreateNewWorld(path, host.Registry, host.AssetFolders) : SceneDocument.CreateNew(path, host.Registry, host.AssetFolders);
        document.Edit("新建场景", edit =>
        {
            var camera = edit.Add("camera", null, LookFrom(new Vector3(6f, 3.2f, 8f), new Vector3(0f, 1f, 0f)));
            edit.Set(camera, "camera", "default", "1", human: false);
            var sun = edit.Add("sun", null, LookFrom(new Vector3(0f, 6f, 0f), new Vector3(-3f, 0f, -4f)));
            edit.Set(sun, "light", "type", "directional", human: false);
            edit.Set(sun, "light", "intensity", FieldText.Format(BuiltinItems.SunIntensity / exposure), human: false);
        });
        document.History.Clear();
        document.Selection.Clear();
        return document;
    }

    private static Matrix4x4 LookFrom(Vector3 position, Vector3 target)
    {
        Matrix4x4.Invert(Matrix4x4.CreateLookAt(position, target, Vector3.UnitY), out var world);
        return world;
    }

    /// <summary>Creates a scene file and opens it; null, or why not.</summary>
    internal string? CreateScene(string name) => Create(name, ScenePath(Editor.Host, name));

    /// <summary>Creates a world with one region in a folder of its own and opens it; null, or why not.</summary>
    internal string? CreateWorld(string name) => Create(name, WorldPath(Editor.Host, name));

    private string? Create(string name, string path)
    {
        if (!SceneNames.IsSegment(name))
            return "名字只能用小写字母、数字和下划线，以字母开头";
        if (File.Exists(path) || (WorldFile.IsWorld(path) && Directory.Exists(Path.GetDirectoryName(path))))
            return $"已经有 {name} 了";
        var document = NewDocument(Editor.Host, path, Settings.Exposure);
        try
        {
            document.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"写不了 {path}：{e.Message}";
        }
        Use(document);
        return null;
    }

    /// <summary>Opens a scene in place of the current one; what is unsaved there is lost.</summary>
    internal bool OpenScene(string path)
    {
        try
        {
            Use(SceneDocument.Load(path, Editor.Host.Registry, Editor.Host.AssetFolders));
            return true;
        }
        catch (Exception e) when (e is FormatException or IOException)
        {
            Editor.Say($"打不开 {Path.GetFileName(path)}：{e.Message}", isProblem: true);
            return false;
        }
    }

    private void Use(SceneDocument document)
    {
        _viewport.CancelDrags();
        if (!Editor.Host.HasSameParams(document.Path))
        {
            // Look and palettes come from another file: the host starts the editor again around that scene.
            NextScene = _local.LastScene = document.Path;
            IsClosing = true;
            return;
        }
        _isScratch = false;
        _returnPoses.Clear();
        Editor.Document = document;
        View.Show(document.Composed, dragging: false);
        Editor.Drawn = View.Scene;
        Editor.Camera.Jump(View.Scene.DefaultCamera());
        _crumbVersion = -1;
        _assetVersion = -1;
        Assets.Invalidate(_extensions);
        _local.LastScene = document.Path;
    }

    internal bool Save()
    {
        Editor.Commit();
        if (Editor.IsPlaying)
        {
            Editor.Say("试玩中不能保存，先停止（F5）", isProblem: true);
            return false;
        }
        if (Document.IsInGesture)
            return false;
        // Somebody else may have written the files since the last look: merged first, never overwritten.
        if (Document.PollDisk() is { Count: > 0 } conflicts)
        {
            _dialogs.ShowConflicts(conflicts);
            Editor.Say("没有保存：先决定撞上的改动用哪边", isProblem: true);
            return false;
        }
        try
        {
            CompleteMaterials();
            var files = Document.Save();
            _isScratch = false;
            _local.LastScene = Document.Path;
            var saved = files.Count == 0 ? "" : $"已保存 {string.Join("、", files.Select(Path.GetFileName))}";
            try
            {
                Tools.SaveTuning();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                // The scene files are on disk by now: say so, or "nothing saved" would invite a discard.
                Editor.Say($"{(saved.Length == 0 ? "" : saved + "；")}调参没有保存：{e.Message}", isProblem: true);
                return false;
            }
            Editor.Say(saved.Length == 0 ? "没有要保存的改动" : saved);
            return true;
        }
        catch (PartialSaveException e)
        {
            Editor.Say($"只保存了一部分：{string.Join("、", e.Written.Select(Path.GetFileName))} 已写入，其余没有写入（{e.Message}）。再保存一次补齐", isProblem: true);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Editor.Say($"没有保存：{e.Message}", isProblem: true);
            return false;
        }
    }

    // The game reads .materials strictly: every material of the scene needs an entry.
    private void CompleteMaterials()
    {
        var files = Document.Regions.Where(region => File.Exists(MaterialsFile.PathFor(region.Path))).ToArray();
        if (files.Length == 0)
            return;
        // A model that did not load has no materials here: syncing now would park its entries, and the game could not read
        // the scene once the model is back. The files wait for a save with every model loaded.
        var scene = View.Scene;
        var incomplete = View.Error != null || View.BrokenModels != null;
        if (Document.Open.Count != 1)
        {
            var cache = new SceneCache { Broken = [] };
            scene = _builder.Load(ComposedScene.Compose([.. Document.Regions], Document.Prefabs), cache, TextWriter.Null);
            incomplete = cache.Broken.Count > 0;
        }
        if (incomplete)
            return;
        var synced = files.Select(file => MaterialsFile.Sync(scene, file.Path, file.Path, DecorLibrary.MaterialsOf(scene.Source!.Of(file), Editor.AssetRoot))).ToArray();
        var added = synced.SelectMany(sync => sync.Added).Distinct(StringComparer.Ordinal).ToArray();
        var included = synced.SelectMany(sync => sync.Included).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (included.Length > 0)
            Editor.Say($"已引用素材库材质：{string.Join("、", included)}");
        if (added.Length > 0)
            Editor.Say($"材质文件补了 {string.Join("、", added)}，先用默认值");
    }

    /// <summary>Leaves the editor, asking first when something is unsaved.</summary>
    public void RequestClose() => Guarded(() => IsClosing = true);

    /// <summary>Starts the program again, asking first when something is unsaved.</summary>
    public void RequestRestart() => Guarded(() => _restarts = true);

    /// <summary>True once when <see cref="RequestRestart"/> may go ahead.</summary>
    public bool TakeRestart()
    {
        var restarts = _restarts;
        _restarts = false;
        return restarts;
    }

    /// <summary>Runs <paramref name="then"/> now, or after the person decided about unsaved changes.</summary>
    internal void Guarded(Action then)
    {
        Editor.Commit();
        if (Editor.IsPlaying)
        {
            Editor.Say("先停止试玩（F5）", isProblem: true);
            return;
        }
        if (HasUnsaved || Tools.TuningEdits > 0)
            _dialogs.ShowUnsaved(then);
        else
            then();
    }

    // ---- prefabs ---------------------------------------------------------------------------------------------

    internal void OpenPrefab(string prefabId)
    {
        Editor.Commit();
        var depth = Document.Open.Count;
        if (!Document.OpenPrefab(prefabId) || Document.Open.Count <= depth)
            return;
        _returnPoses.Push(Editor.Camera.Pose);
        View.Show(Document.Composed, dragging: false);
        Editor.Drawn = View.Scene;
        FrameAll();
    }

    /// <summary>Back to a step of the breadcrumbs, with the camera where it was.</summary>
    internal void Return(int index)
    {
        Editor.Commit();
        if (!Document.Return(index))
            return;
        CameraPose? pose = null;
        while (_returnPoses.Count > index)
            pose = _returnPoses.Pop();
        if (pose is { } known)
            Editor.Camera.Jump(known);
    }

    // Looks at everything from the front and above; for something opened by itself at the origin.
    private void FrameAll()
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var drawn = Editor.Drawn;
        for (var i = 0; i < drawn.Instances.Count; i++)
            ScenePicker.AddBounds(drawn, i, ref min, ref max);
        if (min.X > max.X)
            (min, max) = (new Vector3(-0.5f), new Vector3(0.5f));
        Editor.Camera.Jump(new CameraPose(Vector3.Zero, 35f * MathF.PI / 180f, -22f * MathF.PI / 180f));
        Editor.Camera.Focus(min, max, Settings.FovDegrees);
    }

    internal void AskCreatePrefab()
    {
        if (Editor.Active is not { } entity)
            return;
        var id = entity.Id;
        _nameDialog.Ask("存为预制体", $"写到 {Folder("prefabs")}，原地留下它的一个实例", SceneEdit.ToName(entity.Name), "存为预制体", name =>
        {
            if (!SceneNames.IsSegment(name))
                return "名字只能用小写字母、数字和下划线，以字母开头";
            var path = Path.Combine(Editor.Host.ContentFolder, "prefabs", name + SceneFile.PrefabExtension);
            return Try($"存为预制体 {name}", edit => edit.CreatePrefab(id, path));
        });
    }

    internal void AskNewRegion(string beside) => _nameDialog.Ask("新建区域", $"放在 {SceneNames.NameOf(beside)} 东边的空处，一样大；内容写进同名的 .scene 文件", "", "新建", name =>
    {
        string? id = null;
        var error = Try($"新建区域 {name}", edit =>
        {
            var map = RegionMap.FromScene(edit.Scene);
            var region = map.Find(beside)!;
            id = edit.AddRegion(name, SceneEdit.FreePlaceBeside(map, region), region.Max - region.Min);
        });
        if (id == null || error != null)
            return error;
        Editor.Selection.Set(id);
        Focus();
        return null;
    });

    internal void AskRenamePrefab(string prefabId)
    {
        var old = prefabId[SceneNames.PrefabPrefix.Length..];
        _nameDialog.Ask($"改名 {old}", "用到它的场景和预制体会一起改，保存时写文件", old, "改名", name =>
        {
            if (name == old)
                return null;
            if (!SceneNames.IsSegment(name))
                return "名字只能用小写字母、数字和下划线，以字母开头";
            var error = Try($"预制体 {old} 改名为 {name}", edit => edit.RenamePrefab(prefabId, name));
            Assets.Invalidate(_extensions);
            return error;
        });
    }

    private string Folder(string name) => Path.GetRelativePath(Editor.AssetRoot, Path.Combine(Editor.Host.ContentFolder, name)).Replace('\\', '/');

    // An edit asked for in a dialog: the reason it was refused belongs there, not in the corner.
    private string? Try(string name, Action<SceneEdit> change)
    {
        TakeMessages();
        if (Editor.Edit(name, change))
            return null;
        return Document.TryTakeMessage(out var message) ? message.Text : "没有生效";
    }

    // ---- objects ---------------------------------------------------------------------------------------------

    /// <summary>Display name of a change to some entities: <c>移动 lamp</c>, <c>移动 3 个物体</c>.</summary>
    internal static string NameFor(string verb, IReadOnlyList<string> ids) => ids.Count == 1 ? $"{verb} {SceneNames.NameOf(ids[0])}" : $"{verb} {ids.Count} 个物体";

    internal void AddEmpty()
    {
        string? id = null;
        var place = _viewport.PlaceInView(0f);
        if (Editor.Edit("新建空物体", edit => id = edit.Add("empty", null, Matrix4x4.CreateTranslation(place))))
            Editor.Selection.Set(id!);
    }

    /// <summary>Puts an asset on what is in the middle of the picture.</summary>
    internal void PlaceInView(string assetKey) => _viewport.PlaceInMiddle(assetKey);

    internal void Rename(string id, string name)
    {
        string? renamed = null;
        if (Editor.Edit($"改名 {SceneNames.NameOf(id)}", edit => renamed = edit.Rename(id, name)) && renamed != null)
            Editor.Selection.Set(renamed);
    }

    internal void AskRename()
    {
        if (Editor.Active is not { } entity || entity.Source.Child.Length > 0)
            return;
        var id = entity.Id;
        _nameDialog.Ask($"改名 {entity.Name}", "引用它的地方会一起改", entity.Name, "改名", name =>
        {
            string? renamed = null;
            var error = Try($"改名 {SceneNames.NameOf(id)}", edit => renamed = edit.Rename(id, name));
            if (renamed != null && error == null)
                Editor.Selection.Set(renamed);
            return error;
        });
    }

    internal void Focus() => _viewport.Focus();

    private void Copy(Ui ui)
    {
        _clip = SceneClip.Copy(Editor.Scene, Editor.Selection.Ids);
        if (_clip != null)
            ui.Clipboard = _clip.Text;
    }

    private void Paste(Ui ui)
    {
        var clip = SceneClip.Parse(ui.Clipboard, Document.Registry) ?? _clip;
        if (clip == null)
            return;
        IReadOnlyList<string> ids = [];
        if (Editor.Edit("粘贴", edit => ids = edit.Paste(clip)))
            Editor.Selection.Set([.. ids]);
    }

    private void Duplicate()
    {
        IReadOnlyList<string> ids = [];
        string[] originals = [.. Editor.Selection.Ids];
        if (originals.Length > 0 && Editor.Edit(NameFor("复制", originals), edit => ids = edit.Duplicate(originals)))
            Editor.Selection.Set([.. ids]);
    }

    private void Delete()
    {
        string[] ids = [.. Editor.Selection.Ids];
        if (ids.Length > 0)
            Editor.Edit(NameFor("删除", ids), edit => edit.Remove(ids));
    }

    private void Undo()
    {
        Editor.Commit();
        Document.Undo();
    }

    private void Redo()
    {
        Editor.Commit();
        Document.Redo();
    }

    // ---- light and listener ----------------------------------------------------------------------------------

    /// <summary>Shown over the picture while the light is not that of the scene; null when it is.</summary>
    internal string? LightText => View.Light switch
    {
        { Error: not null } => "光照烘焙失败",
        { State: LightState.Baking } => "光照烘焙中…",
        { State: LightState.Waiting } => "光照待更新",
        _ => null,
    };

    internal bool LightProblem => View.Light.Error != null;

    internal UiText LightTooltip => View.Light.Error is { } error ? error : $"间接光在后台重算，画面先用旧的；上次用了 {View.Light.LastSeconds:0} 秒";

    /// <summary>The ground grid (窗口 menu); the game never shows it.</summary>
    internal bool ShowsGrid { get; private set; } = true;

    /// <summary>Marks and outlines also while the game runs (窗口 menu).</summary>
    internal bool ShowsMarksInPlay { get; private set; }

    public void Dispose()
    {
        DisposePanels();
        _decorPanel.Dispose();
        Assets.Dispose();
        _surface.Dispose();
        View.Dispose();
        // Last: a streamed picture reads from it.
        _play.Session?.Dispose();
    }
}
