using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Tools.Assets;

/// <summary>A file that content names. <paramref name="File"/> is relative to the content root, with '/'; <paramref name="From"/> says where it is named.</summary>
public readonly record struct ContentReference(string File, string From);

/// <summary>
/// The files the scene text of a content folder names: what <c>ZTestbed scenes refs</c> lists and a published game has to
/// carry. Only references with a type are seen: asset fields of components in <c>.scene</c> and <c>.prefab</c> files, the
/// prefabs they use, the include lines of their <c>.materials</c> files, the external buffers and images of models, and
/// what a particle type takes from its folder (the types of its hit line, the WGSL of its custom modules). Of the paths
/// written in a <c>.params</c> file only the folder of the rain's particle types is seen (<c>particle.types</c>: its
/// type texts and WGSL); other paths there and those in a <c>.dressing</c> or <c>.sound</c> file are not.
/// </summary>
public static class ContentReferences
{
    private const string ParamsExtension = ".params";
    private const string TypesKey = ParticleScene.Prefix + "types";

    private static readonly string[] _models = [".glb", ".gltf"];
    private static readonly string[] _particleFiles = [ParticleType.Extension, ".wgsl"];

    /// <summary>Every file named by the scene text below <paramref name="folder"/> (relative to <paramref name="root"/>, the content root), in ordinal order; a file named twice is listed where it is named first.</summary>
    /// <param name="prefabs">The prefabs the content can use; one from another folder is read for what it names too.</param>
    public static IReadOnlyList<ContentReference> Collect(string root, string folder, PrefabLibrary prefabs)
    {
        var found = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = Path.Combine(root, folder);
        var texts = new Queue<string>();
        if (Directory.Exists(start))
            texts = new Queue<string>(Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories).Where(path => IsText(path)).Select(Path.GetFullPath).Order(StringComparer.Ordinal));
        var seen = new HashSet<string>(texts, StringComparer.OrdinalIgnoreCase);
        while (texts.TryDequeue(out var path))
        {
            var file = SceneFile.Load(path, prefabs.Registry);
            foreach (var entity in file.Entities)
            {
                if (entity.Prefab is { } prefab && prefabs.Contains(prefab.Text))
                {
                    var prefabPath = Path.GetFullPath(prefabs.PathOf(prefab.Text));
                    found.TryAdd(Relative(root, prefabPath), $"{path}:{prefab.Line}: {entity.Id}");
                    if (seen.Add(prefabPath))
                        texts.Enqueue(prefabPath);
                }
                foreach (var (field, value) in entity.Values)
                {
                    if (prefabs.Registry.Find(field.Component)?.Find(field.Field) is { Kind: FieldKind.Asset } && value.Text.Length > 0 && value.Text != EntityRef.None)
                        found.TryAdd(Relative(root, Path.Combine(root, value.Text)), $"{path}:{value.Line}: {entity.Id}.{field.Key}");
                }
            }
            var materials = MaterialsFile.PathFor(path);
            if (file.IsPrefab || !File.Exists(materials))
                continue;
            foreach (var include in MaterialsFile.Read(File.ReadAllText(materials), materials).Includes)
                found.TryAdd(Relative(root, Path.Combine(root, include.Path)), $"{materials}: include.{include.Name}");
        }
        if (Directory.Exists(start))
        {
            foreach (var path in Directory.EnumerateFiles(start, "*" + ParamsExtension, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                AddParticleTypes(root, path, found);
        }
        foreach (var model in found.Keys.Where(file => _models.Any(extension => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))).ToArray())
        {
            var path = Path.Combine(root, model);
            if (!File.Exists(path))
                continue;
            foreach (var uri in GltfLoader.ExternalFiles(path))
                found.TryAdd(Relative(root, Path.Combine(Path.GetDirectoryName(path)!, uri)), $"{path}: {uri}");
        }
        foreach (var type in found.Keys.Where(file => file.EndsWith(ParticleType.Extension, StringComparison.OrdinalIgnoreCase)).ToArray())
            AddParticleFiles(root, Path.Combine(root, type), found);
        return [.. found.Select(pair => new ContentReference(pair.Key, pair.Value))];
    }

    /// <summary>Adds the folder a <c>.params</c> file takes the particle types of the rain from (<c>particle.types</c>, relative to the file): its type texts and WGSL; the folder itself when it is not there.</summary>
    private static void AddParticleTypes(string root, string path, SortedDictionary<string, string> found)
    {
        if (!ParamFile.TryParse(File.ReadAllText(path), out var file, out _) || !file.TryGetString(TypesKey, out var types))
            return;
        var folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, types));
        var from = $"{path}: {TypesKey}";
        if (!Directory.Exists(folder))
        {
            found.TryAdd(Relative(root, folder), from);
            return;
        }
        foreach (var type in Directory.EnumerateFiles(folder).Where(type => _particleFiles.Contains(Path.GetExtension(type), StringComparer.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            found.TryAdd(Relative(root, type), from);
    }

    /// <summary>Adds the files next to a particle type that it cannot be loaded without: the types of its hit line (and theirs) and the WGSL of custom modules.</summary>
    private static void AddParticleFiles(string root, string path, SortedDictionary<string, string> found)
    {
        if (!File.Exists(path) || !ParamFile.TryParse(File.ReadAllText(path), out var file, out _))
            return;
        var folder = Path.GetDirectoryName(path)!;
        foreach (var key in Enum.GetValues<ParticleStage>().Select(ParticleType.StageKey))
        {
            if (!file.TryGetString(key, out var modules))
                continue;
            foreach (var module in modules.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(module => module.StartsWith(ParticleType.CustomPrefix, StringComparison.Ordinal)))
                found.TryAdd(Relative(root, Path.Combine(folder, module[ParticleType.CustomPrefix.Length..] + ".wgsl")), $"{path}: {key} = {module}");
        }
        if (!file.TryGetString(ParticleType.HitKey, out var hits))
            return;
        foreach (var name in hits.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var hit = Path.Combine(folder, name + ParticleType.Extension);
            if (found.TryAdd(Relative(root, hit), $"{path}: {ParticleType.HitKey} = {name}"))
                AddParticleFiles(root, hit, found);
        }
    }

    /// <summary>What is wrong with the references, one line each: a file outside <paramref name="allowed"/> (folders relative to the content root), which a published game would not have, or a file that is not there.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyList<ContentReference> references, string root, IReadOnlyList<string> allowed)
    {
        var problems = new List<string>();
        foreach (var reference in references)
        {
            if (!allowed.Any(folder => IsUnder(reference.File, folder)))
                problems.Add($"{reference.From}: '{reference.File}' is outside the game's content ({string.Join(", ", allowed)}): a published game would not have it. Add its folder to IGame.SharedContent, or keep the file with the game");
            else if (!File.Exists(Path.Combine(root, reference.File)))
                problems.Add($"{reference.From}: '{reference.File}' not found");
        }
        return problems;
    }

    /// <summary>Whether <paramref name="file"/> is below <paramref name="folder"/>, both relative to the content root.</summary>
    public static bool IsUnder(string file, string folder) => file.StartsWith(folder.Replace('\\', '/').TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsText(string path) => path.EndsWith(SceneFile.SceneExtension, StringComparison.OrdinalIgnoreCase) || path.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase);

    private static string Relative(string root, string path) => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/');
}
