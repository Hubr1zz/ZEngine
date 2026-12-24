using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// Everything that extends the editor, its own parts included. Filled by the generated <c>&lt;Module&gt;Extensions.Register</c>
/// of every editor module; a code hot reload fills a new one (<see cref="EditorApp.ReloadExtensions"/>).
/// </summary>
public sealed class EditorExtensions
{
    internal sealed record Panel(string Id, string Title, UiDockSide Side, bool Open, EditorPanel Content);

    internal sealed record MenuEntry(string Label, Action<EditorContext> Run);

    internal sealed record Overlay(string Id, string Title, bool Open, EditorOverlay Content)
    {
        /// <summary>Its name in <see cref="EditorLocalState"/>. Asked every frame, so the text is only made once.</summary>
        public string OpenKey { get; } = "overlay." + Id;

        /// <summary>It threw: not drawn again until the extensions are loaded anew.</summary>
        public bool Broken { get; set; }
    }

    internal abstract class Gizmo
    {
        public bool Broken { get; set; }

        public abstract string Name { get; }

        public abstract bool Applies(ComposedEntity entity);

        public abstract void Draw(GizmoContext context);
    }

    private sealed class Gizmo<T>(IGizmo<T> gizmo) : Gizmo where T : struct
    {
        public override string Name => gizmo.GetType().Name;

        public override bool Applies(ComposedEntity entity) => entity.Has<T>();

        public override void Draw(GizmoContext context)
        {
            if (context.Entity.TryGet<T>(out var component))
                gizmo.Draw(context, component);
        }
    }

    private readonly Dictionary<Type, IInspector> _inspectors = [];

    internal List<Gizmo> Gizmos { get; } = [];

    internal List<Panel> Panels { get; } = [];

    internal List<Overlay> Overlays { get; } = [];

    /// <summary>The entries of each menu, in the order they were added.</summary>
    internal List<(string Menu, List<MenuEntry> Entries)> Menus { get; } = [];

    internal List<IAssetImporter> Importers { get; } = [];

    internal List<BuiltinItem> Items { get; } = [];

    public void AddGizmo<T>(IGizmo<T> gizmo) where T : struct => Gizmos.Add(new Gizmo<T>(gizmo));

    /// <summary>A later one for the same component replaces the earlier.</summary>
    public void AddInspector(Type component, IInspector inspector) => _inspectors[component] = inspector;

    public void AddPanel(string id, string title, UiDockSide side, bool open, EditorPanel panel)
    {
        if (Panels.Exists(other => other.Id == id))
            throw new ArgumentException($"two editor panels have the id '{id}'", nameof(id));
        Panels.Add(new Panel(id, title, side, open, panel));
    }

    /// <summary>Something drawn over the viewport, switched on and off in the 窗口 menu.</summary>
    public void AddOverlay(string id, string title, bool open, EditorOverlay overlay)
    {
        if (Overlays.Exists(other => other.Id == id))
            throw new ArgumentException($"two editor overlays have the id '{id}'", nameof(id));
        Overlays.Add(new Overlay(id, title, open, overlay));
    }

    /// <param name="path">Menu and entry: <c>工具/摆一排柱子</c>.</param>
    public void AddMenuItem(string path, Action<EditorContext> run)
    {
        var slash = path.IndexOf('/');
        if (slash <= 0 || slash == path.Length - 1)
            throw new ArgumentException($"menu path '{path}' must be 菜单/条目", nameof(path));
        var menu = path[..slash];
        var place = Menus.FindIndex(other => other.Menu == menu);
        if (place < 0)
        {
            place = Menus.Count;
            Menus.Add((menu, []));
        }
        Menus[place].Entries.Add(new MenuEntry(path[(slash + 1)..], run));
    }

    public void AddImporter(IAssetImporter importer) => Importers.Add(importer);

    /// <summary>Offers something without a file in the asset panel.</summary>
    public void AddItem(BuiltinItem item) => Items.Add(item);

    internal IInspector? InspectorOf(ComponentType type) => _inspectors.GetValueOrDefault(type.DataType);

    /// <summary>The importer for a file, by its extension; null when none takes it.</summary>
    internal IAssetImporter? ImporterOf(string path)
    {
        // The last one wins, so a game can replace one of the editor's own.
        for (var i = Importers.Count - 1; i >= 0; i--)
        {
            foreach (var extension in Importers[i].Extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return Importers[i];
            }
        }
        return null;
    }
}
