using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>Copied entities as scene text, so they can also be pasted into a text editor or come from one.</summary>
public sealed class SceneClip
{
    private const string Name = "clipboard.scene";

    private readonly SceneFile _file;

    private SceneClip(SceneFile file)
    {
        _file = file;
    }

    /// <summary>Entities whose parent is not in the clip have none; their transform is their place in the world.</summary>
    public IReadOnlyCollection<SceneEntity> Entities => _file.Entities;

    public string Text => _file.ToText();

    /// <summary>Copies entities with everything below them; null when nothing of <paramref name="ids"/> exists.</summary>
    /// <param name="keepParents">The top ones keep their transform relative to their parent, for pasting below the same one.</param>
    public static SceneClip? Copy(ComposedScene scene, IReadOnlyList<string> ids, bool keepParents = false)
    {
        var clip = SceneFile.Create(Name, scene.Registry);
        foreach (var entity in SceneEdit.TopLevel(scene, ids))
            Add(clip, scene, entity, keepParents ? KeepLocal : ToWorld);
        return clip.Entities.Count == 0 ? null : new SceneClip(clip);
    }

    /// <summary>Reads a clip from text (the system clipboard); null when the text is not scene text.</summary>
    public static SceneClip? Parse(string text, ComponentRegistry registry)
    {
        if (!text.Contains(SceneNames.EntityPrefix, StringComparison.Ordinal))
            return null;
        try
        {
            var file = SceneFile.Parse(text, Name, registry);
            return file.Entities.Count == 0 ? null : new SceneClip(file);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private enum Place
    {
        World,
        Local,
        Below,
    }

    private const Place ToWorld = Place.World;
    private const Place KeepLocal = Place.Local;

    private static void Add(SceneFile clip, ComposedScene scene, ComposedEntity entity, Place place)
    {
        if (entity.Source.Child.Length == 0)
        {
            var copy = entity.Source.Source.CloneAs(entity.Id);
            copy.Parent = place == Place.Below ? copy.Parent! with { Text = IdIn(clip, entity.Parent!) } : null;
            clip.Insert(copy);
        }
        else if (place == Place.Below && SceneNames.FileEntityOf(entity.Id) is var instance && clip.Find(instance) != null)
        {
            // Comes with the instance it is a part of.
        }
        else
            Flatten(clip, entity, place);
        if (place == Place.World && entity.Parent != null)
            clip.SetComponent(IdIn(clip, entity), SceneTransform.FromMatrix(entity.World, entity.Transform));
        foreach (var child in entity.Children)
            Add(clip, scene, child, Place.Below);
    }

    /// <summary>A part of an instance that is copied alone becomes an ordinary entity with the values it has.</summary>
    private static void Flatten(SceneFile clip, ComposedEntity entity, Place place)
    {
        var copy = new SceneEntity(FlatId(entity));
        if (place == Place.Below)
            copy.Parent = new SceneValue(IdIn(clip, entity.Parent!));
        foreach (var (path, value) in entity.Source.Values)
            copy.MutableValues[path] = new SceneValue(value.Text, value.Tuned);
        clip.Insert(copy);
    }

    private static string IdIn(SceneFile clip, ComposedEntity entity) => entity.Source.Child.Length == 0 || clip.Find(SceneNames.FileEntityOf(entity.Id)) != null ? entity.Id : FlatId(entity);

    private static string FlatId(ComposedEntity entity) => SceneNames.EntityPrefix + entity.Name.Replace('.', '_');
}
