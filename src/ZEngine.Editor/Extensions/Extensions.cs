using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// Shows a component in the viewport: icon, lines, shapes. One object per class, made once; <see cref="Draw"/> runs every
/// frame for every entity with the component. Found and registered by the source generator (docs/编辑器.md).
/// </summary>
/// <example><code>
/// public sealed class DoorGizmo : IGizmo&lt;DoorComponent&gt;
/// {
///     public void Draw(GizmoContext gizmo, in DoorComponent door)
///     {
///         gizmo.Icon(UiIcon.Edit, gizmo.Theme.Accent);
///         if (gizmo.Selected)
///             gizmo.Box(door.Size, gizmo.Theme.Accent);
///     }
/// }
/// </code></example>
public interface IGizmo<T> where T : struct
{
    void Draw(GizmoContext gizmo, in T component);
}

/// <summary>Draws a component in the inspector in place of the automatic fields. Mark the class with <see cref="InspectorAttribute"/>.</summary>
/// <example><code>
/// [Inspector(typeof(DoorComponent))]
/// public sealed class DoorInspector : IInspector
/// {
///     public void Draw(InspectorContext inspector)
///     {
///         inspector.Fields();
///         if (inspector.Ui.Button("打开"))
///             inspector.Set("open", "1");
///     }
/// }
/// </code></example>
public interface IInspector
{
    void Draw(InspectorContext inspector);
}

/// <summary>Names the component an <see cref="IInspector"/> draws.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class InspectorAttribute(Type component) : Attribute
{
    public Type Component { get; } = component;
}

/// <summary>A panel of the editor, docked beside the others and listed in the 窗口 menu. Mark the class with <see cref="PanelAttribute"/>.</summary>
public abstract class EditorPanel
{
    /// <summary>Draws the contents every frame while the panel is visible.</summary>
    public abstract void Draw(EditorContext editor, Ui ui);
}

/// <summary>Id (for the saved layout), title and first place of an <see cref="EditorPanel"/>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PanelAttribute(string id, string title) : Attribute
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    public UiDockSide Side { get; set; } = UiDockSide.Right;

    /// <summary>Shown from the start, not only after choosing it in the 窗口 menu.</summary>
    public bool Open { get; set; }
}

/// <summary>Puts a static method <c>void Name(EditorContext)</c> into the menu bar: <c>"工具/摆一排柱子"</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class MenuItemAttribute(string path) : Attribute
{
    public string Path { get; } = path;
}

/// <summary>
/// Offers something without a file in the asset panel: on a static method <c>string Name(SceneEdit edit, Matrix4x4 world)</c>
/// that adds it there and returns its id. It runs again for every move of the mouse; only the last result stays.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AssetItemAttribute(string name, string label, string group) : Attribute
{
    public string Name { get; } = name;

    public string Label { get; } = label;

    /// <summary>Heading in the asset panel.</summary>
    public string Group { get; } = group;

    public UiIcon Icon { get; set; } = UiIcon.Cube;

    /// <summary>Distance in meters kept from the surface it is dropped on.</summary>
    public float Clearance { get; set; }
}

/// <summary>Makes a file type appear in the asset panel and tells what dragging one into the viewport creates.</summary>
public interface IAssetImporter
{
    /// <summary>File extensions, separated by spaces: <c>.glb .gltf</c>.</summary>
    string Extensions { get; }

    /// <summary>Heading in the asset panel.</summary>
    string Group { get; }

    UiIcon Icon { get; }

    /// <summary>Distance in meters kept from the surface it is dropped on, for things without a mesh.</summary>
    float Clearance => 0f;

    /// <summary>Adds an entity for the file and returns its id.</summary>
    /// <remarks>Runs again for every move of the mouse while the file is dragged; only the last result stays.</remarks>
    string Place(SceneEdit edit, AssetFile file, Matrix4x4 world);
}

/// <summary>A file dragged from the asset panel.</summary>
/// <param name="Path">Relative to the project folder, as component fields store it.</param>
/// <param name="FullPath">To read it.</param>
public readonly record struct AssetFile(string Path, string FullPath)
{
    /// <summary>The file name without folder and extension.</summary>
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

/// <summary>Something without a file that the asset panel offers: a box, a light.</summary>
/// <param name="Name">Name of the entity it creates.</param>
/// <param name="Place">Adds the entity and returns its id.</param>
public sealed record BuiltinItem(string Name, string Label, string Group, UiIcon Icon, Func<SceneEdit, Matrix4x4, string> Place, float Clearance = 0f);
