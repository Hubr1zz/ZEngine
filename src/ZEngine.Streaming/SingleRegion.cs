using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// One scene file as a world of one region (docs/场景与世界合一.md 2.2): how a <c>.scene</c> is opened. A file without a
/// <c>region</c> gets one in memory, around what it draws; nothing is written back. The world keeps every cell
/// (<see cref="WorldFile.Single"/>). A scene with something that cannot be in a world yet is loaded whole instead (<see cref="WholeOnly"/>).
/// </summary>
public static class SingleRegion
{
    /// <summary>The region is seen from anywhere: a scene alone has nothing else to show.</summary>
    private const float ViewDistance = 100000f;

    /// <summary>Kept around what is drawn (m), then the bounds go out to whole metres so that small edits do not move them.</summary>
    private const float Margin = 1f;

    /// <summary>Around the entities of a scene that draws nothing (m).</summary>
    private const float EmptyMargin = 8f;

    /// <summary>
    /// The components of <paramref name="scene"/> that keep it out of a world for now (docs/场景格式.md 第 9 节): a heightfield,
    /// grass, a grass sheet, water. Empty = it opens as a world.
    /// </summary>
    public static IReadOnlyList<string> WholeOnly(ComposedScene scene)
    {
        var found = new List<string>();
        if (scene.Each<HeightfieldComponent>().Any())
            found.Add("heightfield");
        if (scene.Each<GrassComponent>().Any())
            found.Add("grass");
        if (scene.Each<GrassSheetComponent>().Any())
            found.Add("grass_sheet");
        if (scene.Each<WaterComponent>().Any())
            found.Add("water");
        return found;
    }

    /// <summary>Reads <paramref name="scenePath"/> and composes it as the only region of its world; null when it must be loaded whole (logged).</summary>
    /// <param name="assetRoot">What the paths of its models are relative to.</param>
    public static (WorldFile World, ComposedScene Scene)? TryOpen(string scenePath, PrefabLibrary prefabs, string assetRoot, TextWriter log)
    {
        var file = SceneFile.Load(scenePath, prefabs.Registry);
        return TryWrap(file, prefabs, assetRoot, log);
    }

    /// <summary>The same for a scene in memory (the editor's, with scenes and prefabs that are not saved yet); its file is not changed.</summary>
    public static (WorldFile World, ComposedScene Scene)? TryWrap(ComposedScene scene, string assetRoot, TextWriter log)
    {
        var first = scene.Files[0];
        return TryWrap(SceneFile.Parse(first.ToText(), first.Path, scene.Registry), scene.Prefabs, assetRoot, log);
    }

    /// <summary>Reads <paramref name="scenePath"/> and composes it as the only region of its world; throws when it cannot be one.</summary>
    /// <param name="assetRoot">What the paths of its models are relative to.</param>
    public static (WorldFile World, ComposedScene Scene) Open(string scenePath, PrefabLibrary prefabs, string assetRoot, TextWriter log)
    {
        var file = SceneFile.Load(scenePath, prefabs.Registry);
        return Wrap(file, ComposedScene.Compose([file], prefabs), prefabs, assetRoot, log);
    }

    private static (WorldFile World, ComposedScene Scene)? TryWrap(SceneFile file, PrefabLibrary prefabs, string assetRoot, TextWriter log)
    {
        var scene = ComposedScene.Compose([file], prefabs);
        if (WholeOnly(scene) is not { Count: > 0 } whole)
            return Wrap(file, scene, prefabs, assetRoot, log);
        log.WriteLine($"world: {file.Path} is loaded whole, not as a world of one region: {string.Join(", ", whole)} cannot be in a world yet (整份载入：{string.Join("、", whole)} 还不能进世界)");
        return null;
    }

    private static (WorldFile World, ComposedScene Scene) Wrap(SceneFile file, ComposedScene scene, PrefabLibrary prefabs, string assetRoot, TextWriter log)
    {
        var scenePath = file.Path;
        if (scene.Each<RegionComponent>().Any())
            return (WorldFile.Single(scenePath), scene);
        var (min, max) = Bounds(scene, assetRoot);
        var id = FreeId(file);
        file.AddEntity(id);
        file.SetComponent(id, new TransformComponent { Position = (min + max) * 0.5f });
        file.SetComponent(id, new RegionComponent { Size = max - min, ViewDistance = ViewDistance });
        log.WriteLine(FormattableString.Invariant($"world: {scenePath} alone: region {id} from ({min.X:0.#}, {min.Y:0.#}, {min.Z:0.#}) to ({max.X:0.#}, {max.Y:0.#}, {max.Z:0.#}), not written to the file"));
        return (WorldFile.Single(scenePath, true), ComposedScene.Compose([file], prefabs));
    }

    // What the scene draws, its terrain included, or without that where its entities stand.
    private static (Vector3 Min, Vector3 Max) Bounds(ComposedScene scene, string assetRoot)
    {
        var loaded = SceneLoader.Load(scene, assetRoot, TextWriter.Null);
        TerrainView.Add(loaded, scene);
        var (min, max) = loaded.ComputeBounds();
        var margin = Margin;
        if (min == max)
        {
            margin = EmptyMargin;
            var any = false;
            foreach (var entity in scene.Entities)
            {
                if (!entity.Has<TransformComponent>())
                    continue;
                min = any ? Vector3.Min(min, entity.Position) : entity.Position;
                max = any ? Vector3.Max(max, entity.Position) : entity.Position;
                any = true;
            }
        }
        return (Floor(min - new Vector3(margin)), Ceiling(max + new Vector3(margin)));
    }

    private static Vector3 Floor(Vector3 value) => new(MathF.Floor(value.X), MathF.Floor(value.Y), MathF.Floor(value.Z));

    private static Vector3 Ceiling(Vector3 value) => new(MathF.Ceiling(value.X), MathF.Ceiling(value.Y), MathF.Ceiling(value.Z));

    // entity.<file name>, as far as that is a name, else entity.region; numbered when the file has it already.
    private static string FreeId(SceneFile file)
    {
        var name = Path.GetFileNameWithoutExtension(file.Path).ToLowerInvariant();
        if (!SceneNames.IsSegment(name))
            name = "region";
        var id = SceneNames.IdOf(name);
        for (var number = 2; file.Find(id) != null; number++)
            id = SceneNames.IdOf($"{name}_{number}");
        return id;
    }
}
