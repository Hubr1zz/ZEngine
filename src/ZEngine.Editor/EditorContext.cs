using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The editor as extensions and its own panels see it: what is open, what is selected, and the only ways to change it
/// (<see cref="Edit"/>, <see cref="Preview"/>), which are undoable.
/// </summary>
/// <example><code>
/// [MenuItem("工具/关掉选中的灯")]
/// public static void TurnOff(EditorContext editor) => editor.Edit("关灯", edit =>
/// {
///     foreach (var id in editor.Selection.Ids)
///         edit.Set(id, "light", "intensity", "0");
/// });
/// </code></example>
public sealed class EditorContext
{
    private SceneGesture? _live;
    private string _liveKey = "";

    internal EditorContext(IEditorHost host, SceneDocument document, EditorCamera camera)
    {
        Host = host;
        Document = document;
        Camera = camera;
    }

    internal IEditorHost Host { get; }

    internal Action? LookAt { get; set; }

    internal Func<string, EditorPicture>? NewPicture { get; init; }

    internal AssetCatalog Catalog { get; set; } = null!;

    /// <summary>The palette files as the panels show them.</summary>
    internal PaletteLibrary Palettes { get; init; } = null!;

    internal RegionPaletteView RegionPalettes { get; set; } = null!;

    /// <summary>A panel has the keys this frame.</summary>
    internal bool KeysTaken { get; set; }

    public SceneDocument Document { get; internal set; }

    public Selection Selection => Document.Selection;

    /// <summary>The open scene (or prefab) with prefabs merged in, as it is now.</summary>
    public ComposedScene Scene => Document.Composed;

    /// <summary>The selected entity the inspector shows, or null.</summary>
    public ComposedEntity? Active => Selection.Active is { } id ? Scene.Find(id) : null;

    /// <summary>The meshes on screen, for <see cref="ScenePicker"/>.</summary>
    public Scene Drawn { get; internal set; } = null!;

    public EditorCamera Camera { get; }

    /// <summary>The project folder; asset paths in components are relative to it.</summary>
    public string AssetRoot => Host.AssetRoot;

    /// <summary>The project's files, for <see cref="Ui.Asset"/>.</summary>
    public IAssetSource Assets => Catalog;

    public bool IsPlaying { get; internal set; }

    /// <summary>The running game, read only; null while nothing is played.</summary>
    public PlayView? Play { get; internal set; }

    /// <summary>One undoable change; <paramref name="name"/> is what the 编辑 menu shows. False (with a message to the person) when it was refused.</summary>
    public bool Edit(string name, Action<SceneEdit> change)
    {
        Commit();
        return Document.Edit(name, change);
    }

    /// <summary>
    /// A change by a widget that is still being dragged or typed in: calls with the same <paramref name="key"/> replace each
    /// other and become one undo step when the widget is let go.
    /// </summary>
    public bool Preview(string key, string name, Action<SceneEdit> change)
    {
        if (_live != null && _liveKey != key)
            Commit();
        if (_live == null && Document.IsInGesture)
            return false;
        _live ??= Document.Begin(name);
        _liveKey = key;
        return _live.Apply(change);
    }

    /// <summary>Moves the camera so that the selected entities fill the picture (the F key).</summary>
    public void LookAtSelection() => LookAt?.Invoke();

    /// <summary>A picture the calling panel draws itself and has to dispose; <paramref name="label"/> names it in GPU messages.</summary>
    public EditorPicture CreatePicture(string label) => NewPicture!(label);

    /// <summary>
    /// For a panel with a selection of its own, every frame it has the focus (<see cref="Ui.PanelFocused"/>): Delete, F, F2 and
    /// Ctrl+C, V and D then do nothing to the objects of the scene.
    /// </summary>
    public void TakeKeys() => KeysTaken = true;

    /// <summary>Tells the person something in the corner of the window.</summary>
    public void Say(string text, bool isProblem = false) => Document.Say(isProblem, text);

    /// <summary>A widget change is not an undo step yet.</summary>
    internal bool IsPreviewing => _live != null;

    internal void Commit()
    {
        var live = _live;
        _live = null;
        live?.Commit();
    }
}
