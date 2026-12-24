using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Editor;

/// <summary>An edit that makes no sense; the message tells the person why, in Chinese. Nothing was changed.</summary>
public sealed class EditRefusedException(string message) : Exception(message);

/// <summary>
/// The changes a command may make, in the ids people see (<c>entity.x</c>, or <c>entity.x.bulb</c> for a part of a prefab
/// instance, which becomes an override). Only valid inside <see cref="SceneDocument.Edit"/> or a <see cref="SceneGesture"/>.
/// Values a person set are marked <c>@tuned</c> (D19); pass <c>human: false</c> for values a tool derived.
/// </summary>
public sealed partial class SceneEdit
{
    private readonly SceneDocument _document;
    private ComposedScene? _composed;

    internal SceneEdit(SceneDocument document, ComposedScene composed)
    {
        _document = document;
        _composed = composed;
    }

    /// <summary>The scene with the changes of this edit so far.</summary>
    public ComposedScene Scene => _composed ??= ComposedScene.Compose(_document.Files, Prefabs);

    /// <summary>The open prefab, the scene, or the region new things are written in until their place decides.</summary>
    private SceneFile File => _document.Target;

    private PrefabLibrary Prefabs => _document.Prefabs;

    // ---- Entities ----

    /// <summary>Adds an empty entity below <paramref name="parent"/> (in a prefab: below its root). Returns its id; the name gets a number when it is taken.</summary>
    public string Add(string name, string? parent = null, Matrix4x4? world = null)
    {
        var id = UniqueId(name);
        HomeOf(parent).AddEntity(id);
        Attach(id, parent, world);
        return id;
    }

    /// <summary>Adds an instance of a prefab.</summary>
    public string AddInstance(string prefabId, string? parent = null, Matrix4x4? world = null, string? name = null)
    {
        var id = UniqueId(name ?? prefabId[SceneNames.PrefabPrefix.Length..]);
        HomeOf(parent).AddInstance(id, prefabId);
        Attach(id, parent, world);
        return id;
    }

    /// <summary>Removes entities with everything below them. A part of a prefab instance goes from that instance only.</summary>
    public void Remove(params IReadOnlyList<string> ids)
    {
        var scene = Scene;
        var gone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
            Collect(Find(scene, id), gone);
        if (File.IsPrefab && gone.Contains(File.PrefabRoot.Id))
            throw new EditRefusedException("预制体的根物体不能删除");
        if (gone.Select(id => Find(scene, id)).FirstOrDefault(IsRegion) is { } region)
            throw new EditRefusedException($"“{region.Name}”是区域的边界，要连同区域一起移除，请用区域面板");
        var files = gone.Where(SceneNames.IsFileEntityId).ToArray();
        foreach (var id in files)
            FileOf(id).RemoveEntity(id);
        foreach (var id in ids)
        {
            var entity = Find(scene, id);
            var isCovered = entity.Parent != null && gone.Contains(entity.Parent.Id);
            if (entity.Source.Child.Length > 0 && !isCovered)
                PrefabOperations.RemovePart(entity.Source.File, entity.Source.Source.Id, entity.Source.Child, Prefabs);
        }
        foreach (var file in _document.Files)
            PrefabOperations.ClearReferences(file, gone);
        if (File.IsPrefab)
        {
            foreach (var id in files)
                PrefabOperations.MapPart(_document.LoadAllFiles(), File.PrefabId, SceneNames.NameOf(id), null);
            // Users of this prefab also name the parts of the instances inside it.
            foreach (var part in gone.Select(id => Find(scene, id)).Where(entity => entity.Source.Child.Length > 0))
                PrefabOperations.MapPart(_document.LoadAllFiles(), File.PrefabId, PathInPrefab(part), null);
        }
        Touch();
    }

    private string PathInPrefab(ComposedEntity part)
    {
        var instance = part.Source.Source.Id;
        return instance == File.PrefabRoot.Id ? part.Source.Child : $"{SceneNames.NameOf(instance)}.{part.Source.Child}";
    }

    /// <summary>Gives an entity another name; references, and for a prefab its users, follow. Returns the new id.</summary>
    public string Rename(string id, string name)
    {
        var entity = Find(Scene, id);
        if (entity.Source.Child.Length > 0)
            throw new EditRefusedException("这是预制体里的部件，请打开预制体改名");
        if (!SceneNames.IsSegment(name))
            throw new EditRefusedException($"名字“{name}”不行：用小写字母开头，只含小写字母、数字和下划线");
        var newId = SceneNames.EntityPrefix + name;
        if (newId == id)
            return id;
        if (TryFile(newId) != null)
            throw new EditRefusedException($"已经有叫“{name}”的物体");
        if (IsRegion(entity))
            _document.SetWorldText(WorldText.RenameRegion(OpenWorld().Text, id, newId));
        var isRoot = File.IsPrefab && File.PrefabRoot.Id == id;
        var home = FileOf(id);
        home.RenameEntity(id, newId);
        foreach (var file in _document.Files.Where(file => file != home))
            PrefabOperations.RenameReferences(file, new Dictionary<string, string>(StringComparer.Ordinal) { [id] = newId });
        if (File.IsPrefab && !isRoot)
            PrefabOperations.MapPart(_document.LoadAllFiles(), File.PrefabId, SceneNames.NameOf(id), name);
        Touch();
        return newId;
    }

    /// <summary>Hangs an entity below another, or on the top level; it stays where it is in the world.</summary>
    public void SetParent(string id, string? parent)
    {
        var entity = Find(Scene, id);
        if (entity.Source.Child.Length > 0)
            throw new EditRefusedException("预制体里的部件不能换父物体，请打开预制体改");
        if (File.IsPrefab && parent == null)
            parent = File.PrefabRoot.Id;
        if (entity.Parent?.Id == parent || parent == id)
            return;
        for (var above = parent == null ? null : Find(Scene, parent); above != null; above = above.Parent)
        {
            if (above.Id == id)
                throw new EditRefusedException("不能把物体挂到它自己下面的物体上");
        }
        var world = entity.World;
        // Children are written in the file of what they hang on.
        if (parent != null && FileOf(parent) is var target && target != entity.Source.File)
        {
            if (entity.Parent != null)
            {
                FileOf(id).SetParent(id, null);
                Touch();
                SetWorld(id, world, human: false);
            }
            RegionMove.Move(Scene, id, target);
        }
        FileOf(id).SetParent(id, parent);
        Touch();
        SetWorld(id, world, human: false);
    }

    /// <summary>Copies entities in place, next to the originals. Returns the new ids of those given.</summary>
    public IReadOnlyList<string> Duplicate(params IReadOnlyList<string> ids)
    {
        var scene = Scene;
        var created = new List<string>();
        foreach (var entity in TopLevel(scene, ids))
        {
            if (File.IsPrefab && entity.Id == File.PrefabRoot.Id)
                throw new EditRefusedException("预制体只有一个根物体，不能复制它");
            var clip = SceneClip.Copy(scene, [entity.Id], keepParents: true)!;
            created.AddRange(Insert(clip, entity.Parent?.Id));
        }
        Touch();
        return created;
    }

    /// <summary>Adds the entities of a clip where they were in the world. Returns the new ids of its top-level entities.</summary>
    public IReadOnlyList<string> Paste(SceneClip clip)
    {
        var created = Insert(clip, File.IsPrefab ? File.PrefabRoot.Id : null);
        Touch();
        return created;
    }

    // ---- Components and fields ----

    /// <summary>Adds a component with its default values; an entity that has it is left alone.</summary>
    public void AddComponent(string id, string component)
    {
        var (entity, child) = Locate(id, out var composed);
        if (composed.Source.Has(component))
            return;
        if (_document.WorldState != null && component == _document.Registry.Get<RegionComponent>().Id)
            throw new EditRefusedException("一个区域文件只有一个区域，请用区域面板新建区域");
        if (child.Length == 0)
            FileOf(entity).AddComponent(entity, component);
        else
            SetDefaults(entity, child, component);
        Touch();
    }

    public void RemoveComponent(string id, string component)
    {
        var (entity, child) = Locate(id, out var composed);
        if (component == SceneNames.TransformId)
            throw new EditRefusedException("每个物体都要有位置，变换不能删除");
        if (IsRegion(composed) && component == _document.Registry.Get<RegionComponent>().Id)
            throw new EditRefusedException("世界里的每个文件都要有一个区域，这个组件不能删除");
        if (IsFromPrefab(id, component))
            throw new EditRefusedException("这个组件来自预制体，请打开预制体删除");
        FileOf(entity).RemoveComponent(entity, component, child);
        Touch();
    }

    /// <summary>True when the entity comes out of a prefab that has the component itself.</summary>
    public bool IsFromPrefab(string id, string component)
    {
        var (entity, child) = Locate(id, out _);
        return FileOf(entity).Get(entity).Prefab is { } prefab && Prefabs.Expand(prefab.Text).Find(child)?.Has(component) == true;
    }

    /// <summary>Writes one field as scene text; on a prefab instance this is an override. Adds the component when it is missing.</summary>
    public void Set(string id, string component, string field, string text, bool human = true)
    {
        var (entity, child) = Locate(id, out var composed);
        if (composed.Source.Values.TryGetValue(new FieldPath("", component, field), out var now) && now.Text == text)
            return;
        AddComponent(id, component);
        FileOf(entity).Set(entity, new FieldPath(child, component, field), text, human ? true : null);
        Touch();
        // The solid of a box that was as large as the box stays so; one made different on purpose is left alone.
        if (component == "box" && field == "size" && composed.TryGet<BoxComponent>(out var box) && composed.TryGet<ColliderComponent>(out var solid) && solid.Shape == ColliderShape.Box && solid.Size == box.Size)
            Set(id, "collider", "size", text, human);
    }

    /// <summary>Writes the fields of <paramref name="component"/> that differ from what the entity has.</summary>
    public void Set<T>(string id, T component, bool human = true) where T : struct
    {
        var type = _document.Registry.Get<T>();
        // Fields that have the value already are left out here: asking Set costs a composition of the scene for each
        // one after the first that changed something.
        var values = Find(Scene, id).Source.Values;
        foreach (var (field, text) in type.Write(component))
        {
            if (values.TryGetValue(new FieldPath("", type.Id, field), out var now) && now.Text == text)
                continue;
            Set(id, type.Id, field, text, human);
        }
    }

    /// <summary>Adds or removes the <c>@tuned</c> mark of a field; the value stays.</summary>
    public void SetTuned(string id, string component, string field, bool tuned)
    {
        var (entity, child) = Locate(id, out var composed);
        var path = new FieldPath(child, component, field);
        if (!composed.Source.Values.TryGetValue(path with { Child = "" }, out var now))
            throw new EditRefusedException($"物体没有 {component}.{field}");
        FileOf(entity).Set(entity, path, now.Text, tuned);
        Touch();
    }

    /// <summary>Moves an entity to a place in the world; below a parent the local values follow.</summary>
    public void SetWorld(string id, in Matrix4x4 world, bool human = true)
    {
        var entity = Find(Scene, id);
        var near = entity.Transform;
        var next = SceneTransform.FromMatrix(SceneTransform.ToLocal(world, entity.Parent?.World), near);
        if (Vector3.Distance(next.Position, near.Position) < 1e-4f)
            next.Position = near.Position;
        if (Vector3.Distance(next.Rotation, near.Rotation) < 2e-3f)
            next.Rotation = near.Rotation;
        if (Vector3.Distance(next.Scale, near.Scale) < 2e-4f)
            next.Scale = near.Scale;
        Set(id, next, human);
    }

    // ---- Prefabs ----

    /// <summary>Turns an entity and everything below it into a new prefab file; an instance stays in its place under the same id.</summary>
    public void CreatePrefab(string id, string prefabPath)
    {
        RefuseInPlay();
        var entity = Find(Scene, id);
        if (entity.Source.Child.Length > 0)
            throw new EditRefusedException("这是预制体里的部件；请打开预制体，在那里把它存为新的预制体");
        if (File.IsPrefab && File.PrefabRoot.Id == id)
            throw new EditRefusedException("这已经是预制体的根物体");
        var prefabId = SceneFile.PrefabIdOf(prefabPath);
        if (!SceneNames.IsPrefabId(prefabId))
            throw new EditRefusedException("预制体的名字用小写字母开头，只含小写字母、数字和下划线");
        if (Prefabs.Contains(prefabId))
            throw new EditRefusedException($"已经有叫“{prefabId[SceneNames.PrefabPrefix.Length..]}”的预制体");
        var home = FileOf(id);
        var created = PrefabOperations.CreatePrefab(home, id, prefabPath, Prefabs);
        foreach (var file in _document.Files.Where(file => file != home))
            PrefabOperations.RenameReferences(file, created.Renamed);
        if (File.IsPrefab)
        {
            foreach (var (from, to) in created.Renamed)
                PrefabOperations.MapPart(_document.LoadAllFiles(), File.PrefabId, SceneNames.NameOf(from), SceneNames.NameOf(to));
        }
        Touch();
    }

    /// <summary>Renames a prefab: its file and every use of it in all scenes and prefabs.</summary>
    public void RenamePrefab(string prefabId, string name)
    {
        RefuseInPlay();
        var newId = SceneNames.PrefabPrefix + name;
        if (!SceneNames.IsPrefabId(newId))
            throw new EditRefusedException("预制体的名字用小写字母开头，只含小写字母、数字和下划线");
        if (newId == prefabId)
            return;
        if (Prefabs.Contains(newId))
            throw new EditRefusedException($"已经有叫“{name}”的预制体");
        var old = Prefabs.Get(prefabId);
        var renamed = PrefabOperations.RenamePrefab(prefabId, newId, Prefabs, _document.LoadAllFiles());
        _document.Retarget(old, renamed);
        Touch();
    }

    /// <summary>Back to the prefab's value of one field.</summary>
    public void Revert(string id, string component, string field)
    {
        var (entity, child) = Locate(id, out _);
        PrefabOperations.Revert(FileOf(entity), entity, new FieldPath(child, component, field), Prefabs);
        Touch();
    }

    /// <summary>Back to the prefab in everything except where the instance stands; removed parts come back.</summary>
    public void RevertAll(string id)
    {
        var instance = InstanceOf(id);
        PrefabOperations.RevertAll(FileOf(instance), instance, Prefabs);
        Touch();
    }

    /// <summary>Moves one override into the prefab, so every instance gets it.</summary>
    public void Apply(string id, string component, string field)
    {
        var (entity, child) = Locate(id, out _);
        PrefabOperations.Apply(FileOf(entity), entity, new FieldPath(child, component, field), Prefabs);
        Touch();
    }

    /// <summary>Moves every override and removal into the prefab except where the instance stands.</summary>
    public void ApplyAll(string id)
    {
        var instance = InstanceOf(id);
        var file = FileOf(instance);
        PrefabOperations.ApplyAll(file, instance, Prefabs);
        foreach (var child in file.Get(instance).Removed.Keys.ToArray())
            PrefabOperations.ApplyRemoval(file, instance, child, Prefabs, _document.LoadAllFiles());
        Touch();
    }

    /// <summary>Brings back a part that was removed from the instance.</summary>
    public void RestorePart(string id, string child)
    {
        var instance = InstanceOf(id);
        PrefabOperations.RestorePart(FileOf(instance), instance, child, Prefabs);
        Touch();
    }

    // ---- Helpers ----

    /// <summary>A free id made from <paramref name="name"/>: <c>lamp</c>, <c>lamp_2</c>, <c>lamp_3</c> ...</summary>
    public string UniqueId(string name)
    {
        var stem = ToName(name);
        var id = SceneNames.EntityPrefix + stem;
        if (TryFile(id) == null)
            return id;
        var underscore = stem.LastIndexOf('_');
        if (underscore > 0 && stem.AsSpan(underscore + 1).IndexOfAnyExceptInRange('0', '9') < 0 && underscore + 1 < stem.Length)
            stem = stem[..underscore];
        for (var number = 2; ; number++)
        {
            id = $"{SceneNames.EntityPrefix}{stem}_{number}";
            if (TryFile(id) == null)
                return id;
        }
    }

    /// <summary>Any text as a name: lower case, other characters as underscores.</summary>
    public static string ToName(string text)
    {
        var name = new string([.. text.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_')]).Trim('_');
        if (name.Length == 0)
            return "object";
        return name[0] is >= '0' and <= '9' ? "n" + name : name;
    }

    /// <summary>The given entities without those that lie below another of them.</summary>
    public static IEnumerable<ComposedEntity> TopLevel(ComposedScene scene, IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            if (scene.Find(id) is not { } entity)
                continue;
            var above = entity.Parent;
            while (above != null && !ids.Contains(above.Id))
                above = above.Parent;
            if (above == null)
                yield return entity;
        }
    }

    private static ComposedEntity Find(ComposedScene scene, string id) => scene.Find(id) ?? throw new EditRefusedException($"没有物体“{SceneNames.NameOf(id)}”");

    private static void Collect(ComposedEntity entity, HashSet<string> ids)
    {
        if (!ids.Add(entity.Id))
            return;
        foreach (var child in entity.Children)
            Collect(child, ids);
    }

    /// <summary>The file that writes an entity, or the instance a part belongs to.</summary>
    private SceneFile? TryFile(string id)
    {
        var entity = SceneNames.FileEntityOf(id);
        foreach (var file in _document.Files)
        {
            if (file.Find(entity) != null)
                return file;
        }
        return null;
    }

    private SceneFile FileOf(string id) => TryFile(id) ?? throw new EditRefusedException($"没有物体“{SceneNames.NameOf(id)}”");

    private SceneFile HomeOf(string? parent) => parent == null ? File : FileOf(parent);

    private (string Entity, string Child) Locate(string id, out ComposedEntity composed)
    {
        composed = Find(Scene, id);
        return (composed.Source.Source.Id, composed.Source.Child);
    }

    private void RefuseInPlay()
    {
        if (_document.IsPlaying)
            throw new EditRefusedException("试玩中不能新建预制体或给它改名，先停止试玩");
    }

    private string InstanceOf(string id)
    {
        var entity = SceneNames.FileEntityOf(id);
        if (TryFile(entity)?.Find(entity)?.Prefab == null)
            throw new EditRefusedException("它不是预制体的实例");
        return entity;
    }

    private void Attach(string id, string? parent, Matrix4x4? world)
    {
        if (parent == null && File.IsPrefab && File.Entities.Count > 1)
            parent = File.PrefabRoot.Id == id ? null : File.Entities.First(entity => entity.Parent == null && entity.Id != id).Id;
        if (parent != null)
            FileOf(id).SetParent(id, parent);
        Touch();
        if (world is { } place)
            SetWorld(id, place);
    }

    private List<string> Insert(SceneClip clip, string? parent)
    {
        if (_document.WorldState != null && clip.Entities.Any(entity => entity.Has(_document.Registry.Get<RegionComponent>().Id)))
            throw new EditRefusedException("区域不能复制，请用区域面板新建区域");
        var home = HomeOf(parent);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in clip.Entities)
        {
            var id = UniqueId(SceneNames.NameOf(entity.Id));
            names.Add(entity.Id, id);
            home.Insert(entity.CloneAs(id));
        }
        var tops = new List<string>();
        foreach (var entity in clip.Entities)
        {
            var copy = home.Get(names[entity.Id]);
            if (copy.Parent == null)
            {
                tops.Add(copy.Id);
                copy.Parent = parent == null ? null : new SceneValue(parent);
            }
            else
                copy.Parent = copy.Parent with { Text = Map(copy.Parent.Text)! };
            foreach (var (path, value) in copy.Values.ToArray())
            {
                if (value.Text != EntityRef.None && home.TypeOf(path.Component).Find(path.Field)!.Kind == FieldKind.Entity)
                    copy.MutableValues[path] = value with { Text = Map(value.Text) ?? EntityRef.None };
            }
        }
        return tops;

        // A reference inside the clip follows the copy, one to something else stays while that exists.
        string? Map(string id)
        {
            var entity = SceneNames.FileEntityOf(id);
            if (names.TryGetValue(entity, out var renamed))
                return renamed + id[entity.Length..];
            return TryFile(entity) != null ? id : null;
        }
    }

    private void SetDefaults(string entity, string child, string component)
    {
        var file = FileOf(entity);
        foreach (var field in file.TypeOf(component).Fields)
            file.Set(entity, new FieldPath(child, component, field.Name), field.DefaultText);
    }

    private void Touch() => Refresh();
}
