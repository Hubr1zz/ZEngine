using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Tools.Kit;

namespace ZEngine.Games.Empty.Editor;

/// <summary>Viewport: an icon, the text beside it, and the area it speaks about.</summary>
public sealed class NoteGizmo : IGizmo<NoteComponent>
{
    public void Draw(GizmoContext gizmo, in NoteComponent note)
    {
        var color = note.Done ? gizmo.Theme.TextMuted : gizmo.Theme.Warning;
        gizmo.Icon(note.Done ? UiIcon.Check : UiIcon.Edit, color);
        if (note.Text.Length > 0 && (!note.Done || gizmo.Selected))
            gizmo.Label(note.Text);
        if (!gizmo.Selected)
            return;
        gizmo.Box(note.Area, color);
        if (gizmo.IsScaling)
            gizmo.SizeHandles("note", "area", note.Area, color);
    }
}

/// <summary>Inspector: the fields as usual, and a button for what is done most.</summary>
[Inspector(typeof(NoteComponent))]
public sealed class NoteInspector : IInspector
{
    public void Draw(InspectorContext inspector)
    {
        inspector.Field("text");
        inspector.Field("area");
        var done = inspector.Get<NoteComponent>().Done;
        if (inspector.Ui.Button(done ? "重新打开" : "做完了", icon: done ? UiIcon.Undo : UiIcon.Check))
            inspector.Set("done", done ? "0" : "1");
        inspector.Ui.Anchor("note.done");
    }
}

/// <summary>Panel: every note of the scene, open ones first. Clicking one selects it and looks at it.</summary>
[Panel("notes", "便签", Side = UiDockSide.Right)]
public sealed class NotesPanel : EditorPanel
{
    private readonly List<(string Id, NoteComponent Note)> _notes = [];
    private ComposedScene? _scene;

    public override void Draw(EditorContext editor, Ui ui)
    {
        Refresh(editor.Scene);
        if (_notes.Count == 0)
        {
            ui.EmptyState(UiIcon.Edit, "还没有便签。菜单“工具 → 在这里贴便签”，或把 .todo 文件拖进视口");
            return;
        }
        foreach (var (id, note) in _notes)
        {
            var look = new UiRowLook(note.Done ? UiIcon.Check : UiIcon.Edit) { Selected = editor.Selection.Contains(id), Tone = note.Done ? UiTone.Muted : UiTone.Primary };
            if (!ui.TreeRow(id, note.Text.Length > 0 ? note.Text : "（没写内容）", look).Clicked)
                continue;
            editor.Selection.Set(id);
            editor.LookAtSelection();
        }
    }

    // The scene is a new object after every change, so the list is only made then.
    private void Refresh(ComposedScene scene)
    {
        if (_scene == scene)
            return;
        _scene = scene;
        _notes.Clear();
        foreach (var entity in scene.Entities)
        {
            if (entity.TryGet<NoteComponent>(out var note))
                _notes.Add((entity.Id, note));
        }
        _notes.Sort((a, b) => a.Note.Done == b.Note.Done ? string.CompareOrdinal(a.Id, b.Id) : a.Note.Done.CompareTo(b.Note.Done));
    }
}

/// <summary>Menu item: a note where the editor camera looks.</summary>
public static class NoteMenu
{
    [MenuItem("工具/在这里贴便签")]
    public static void Add(EditorContext editor)
    {
        var id = "";
        var place = Matrix4x4.CreateTranslation(editor.Camera.Position + editor.Camera.Forward * 4f);
        if (editor.Edit("贴便签", edit => id = Place(edit, "", place)))
            editor.Selection.Set(id);
    }

    internal static string Place(SceneEdit edit, string text, in Matrix4x4 world)
    {
        var id = edit.Add("note", null, world);
        edit.Set(id, new NoteComponent { Text = text });
        return id;
    }
}

/// <summary>File type: a <c>.todo</c> text dragged into the viewport becomes one note per line.</summary>
public sealed class TodoImporter : IAssetImporter
{
    public string Extensions => ".todo";

    public string Group => "便签";

    public UiIcon Icon => UiIcon.List;

    public float Clearance => 1f;

    public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world)
    {
        var first = "";
        foreach (var line in File.ReadLines(file.FullPath))
        {
            var text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
                continue;
            var id = NoteMenu.Place(edit, text, world);
            first = first.Length > 0 ? first : id;
            world.Translation += Vector3.UnitX;
        }
        return first.Length > 0 ? first : NoteMenu.Place(edit, "", world);
    }
}
