using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Tools.Assets;

namespace ZTestbed;

/// <summary>
/// <c>ZTestbed scenes ...</c>: checks and normalizes <c>.scene</c> and <c>.prefab</c> files (docs/场景格式.md), checks <c>.world</c> files, parses <c>.params</c> files that are named, and writes
/// the first scene text of a glTF file. Exit codes: 0 success, 1 a file is wrong, 2 bad arguments.
/// </summary>
internal static class SceneCommand
{
    public const string Name = "scenes";

    public const string Usage = """
        ZTestbed scenes check [--game <name>] [<file> ...]    read and compose the files (default: all of the testbed and the game); report every error with its line; a .params file is only parsed. Without files also: the game's content names no file outside its own and its shared folders
        ZTestbed scenes format [--game <name>] [<file> ...]   the same, then rewrite each file in the stable order with its missing fields filled in
        ZTestbed scenes refs [--game <name>] [--root <dir>]   print the files outside the game's own folder that its scenes, prefabs, .materials files, models and particle types name (and the folder of particle.types in its .params files), one per line (what a published game needs besides its folder); fails when one is missing or outside its shared folders. --root: the content root to look in (default: the repository)
        ZTestbed scenes import <model.glb> <new.scene>        new scene text: the model as an entity and one entity per light of the model
        ZTestbed scenes stats <file.world>                    derive the cells of a streamed world and print how many there are and what they weigh
        ZTestbed scenes bake <file.world> [<file.params>]     bake the indirect light of all regions the cache does not have (default: the .params beside the world)
        """;

    public static int Run(string[] args, string? root)
    {
        var rest = args.ToList();
        var gameName = GameCatalog.Default;
        var option = rest.IndexOf("--game");
        if (option >= 0 && option + 1 < rest.Count)
        {
            gameName = rest[option + 1];
            rest.RemoveRange(option, 2);
        }
        option = rest.IndexOf("--root");
        if (option >= 0 && option + 1 < rest.Count)
        {
            root = Path.GetFullPath(rest[option + 1]);
            rest.RemoveRange(option, 2);
        }
        var command = rest.Count > 0 ? rest[0] : "";
        var isImport = command == "import" && rest.Count == 3;
        var isStats = command == "stats" && rest.Count == 2 && WorldFile.IsWorld(rest[1]);
        var isBake = command == "bake" && rest.Count is 2 or 3 && WorldFile.IsWorld(rest[1]);
        var isRefs = command == "refs" && rest.Count == 1;
        if ((!isImport && !isStats && !isBake && !isRefs && command is not ("check" or "format")) || !GameCatalog.TryCreate(gameName, out var game))
        {
            Console.Error.WriteLine(Usage);
            return ExitCodes.ArgumentError;
        }
        var host = new SceneHost(game, root, TestContent.Folders);
        try
        {
            if (isRefs)
                return References(host, game);
            if (isImport)
                return Import(host, rest[1], rest[2], root);
            if (isStats)
            {
                WorldStats.Print(WorldFile.Load(ContentPaths.Resolve(rest[1], root) ?? rest[1]), host, root);
                return ExitCodes.Success;
            }
            if (isBake)
                return Bake(host, rest[1], rest.ElementAtOrDefault(2), root);
            return Check(host, game, rest[1..], root, command == "format");
        }
        catch (Exception e) when (e is FormatException or IOException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
    }

    private static int Bake(SceneHost host, string world, string? parameters, string? root)
    {
        var path = ContentPaths.Resolve(world, root) ?? world;
        var name = parameters ?? Path.ChangeExtension(path, ".params");
        var paramsPath = ContentPaths.Resolve(name, root) ?? name;
        var file = ParamFile.Load(paramsPath);
        var settings = new RenderSettings();
        settings.Apply(file, Console.Out);
        using var session = StreamSession.Open(path, host, root, false, 1, file);
        session.CreateScene(new PaletteSource(settings, Path.GetDirectoryName(paramsPath)!, Console.Out));
        if (session.Probes == null)
            throw new FormatException($"{paramsPath}: probe.enabled is not 1, so there is nothing to bake");
        session.Probes.BakeAll();
        Console.WriteLine($"probes: all {session.Probes.States.Count} region(s) are baked");
        return ExitCodes.Success;
    }

    private static int References(SceneHost host, IGame game)
    {
        var references = ContentReferences.Collect(host.AssetRoot, game.AssetRoot, host.ScanPrefabs());
        var problems = ContentReferences.Problems(references, host.AssetRoot, host.GameFolders);
        foreach (var problem in problems)
            Console.Error.WriteLine(problem);
        foreach (var reference in references.Where(reference => !ContentReferences.IsUnder(reference.File, game.AssetRoot)))
            Console.WriteLine(reference.File);
        return problems.Count == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private static int Check(SceneHost host, IGame game, List<string> files, string? root, bool format)
    {
        var isAll = files.Count == 0;
        if (isAll)
            files = AllFiles(host, game);
        var prefabs = host.ScanPrefabs();
        var failed = 0;
        foreach (var name in files)
        {
            var path = ContentPaths.Resolve(name, root) ?? name;
            try
            {
                if (path.EndsWith(".params", StringComparison.OrdinalIgnoreCase))
                {
                    ParamFile.Load(path);
                    continue;
                }
                if (WorldFile.IsWorld(path))
                {
                    CheckWorld(WorldFile.Load(path), prefabs);
                    continue;
                }
                var file = SceneFile.Load(path, host.Registry);
                foreach (var missing in file.MissingFields)
                    Console.WriteLine(missing);
                if (file.IsPrefab)
                    prefabs.Expand(file.PrefabId);
                else
                    ComposedScene.Compose([file], prefabs);
                if (!format || file.ToText() == File.ReadAllText(path))
                    continue;
                file.Save();
                Console.WriteLine($"scenes: formatted {name}");
            }
            catch (Exception e) when (e is FormatException or IOException)
            {
                failed++;
                Console.Error.WriteLine(e.Message);
            }
        }
        // Read above already: a file that does not read is counted there, not again here.
        if (isAll && failed == 0)
        {
            var problems = ContentReferences.Problems(ContentReferences.Collect(host.AssetRoot, game.AssetRoot, prefabs), host.AssetRoot, host.GameFolders);
            foreach (var problem in problems)
                Console.Error.WriteLine(problem);
            failed += problems.Count;
        }
        Console.WriteLine($"scenes: {files.Count} file(s), {failed} with errors");
        return failed == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private static void CheckWorld(WorldFile world, PrefabLibrary prefabs)
    {
        var scene = ComposedScene.Load(world, prefabs);
        var map = RegionMap.FromScene(scene);
        var problems = map.CheckPassages(world);
        if (problems.Count > 0)
            throw new FormatException(string.Join('\n', problems));
        foreach (var misplaced in map.Misplaced(scene))
            Console.WriteLine($"{misplaced.Entity.Source.File.Path}:{misplaced.Entity.Source.Source.Line}: warning: {misplaced.Entity.Id} stands in {misplaced.Owner.Id}");
    }

    private static List<string> AllFiles(SceneHost host, IGame game)
    {
        return [.. host.ContentFolders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)).Where(IsSceneText).Order(StringComparer.Ordinal)];
    }

    private static bool IsSceneText(string path) => SceneHost.IsScene(path) || WorldFile.IsWorld(path) || path.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase);

    // Never overwrites: after the first import the scene text is the author's, not the model's.
    private static int Import(SceneHost host, string modelPath, string outPath, string? root)
    {
        if (ContentPaths.Resolve(modelPath, root) is not { } path || !SceneHost.IsScene(outPath) || File.Exists(outPath))
        {
            Console.Error.WriteLine($"error: '{modelPath}' must exist and '{outPath}' must be a new {SceneFile.SceneExtension} file");
            return ExitCodes.ArgumentError;
        }
        var model = GltfLoader.Load(path, Console.Out);
        var file = SceneFile.Create(outPath, host.Registry);
        var source = Path.GetRelativePath(host.AssetRoot, path).Replace('\\', '/');
        Add(file, SegmentOf(Path.GetFileNameWithoutExtension(path)), new ModelComponent { Source = source, Cameras = true }, new TransformComponent());
        foreach (var light in model.Lights)
        {
            var (yaw, pitch) = MathUtil.YawPitchFromForward(light.Direction);
            var component = new LightComponent
            {
                Type = light.Type,
                Color = light.Color,
                Intensity = light.Intensity,
                Range = float.IsFinite(light.Range) ? light.Range : 0f,
                InnerCone = light.InnerConeAngle * MathUtil.RadToDeg,
                OuterCone = light.OuterConeAngle * MathUtil.RadToDeg,
                VolIntensity = light.VolIntensity,
                VolRange = light.VolRange,
            };
            Add(file, SegmentOf(light.Name), component, new TransformComponent { Position = light.Position, Rotation = new(pitch * MathUtil.RadToDeg, yaw * MathUtil.RadToDeg, 0f) });
        }
        file.Save();
        Console.WriteLine($"scenes: wrote {file.Entities.Count} entities -> {Path.GetFullPath(outPath)}");
        return ExitCodes.Success;
    }

    private static void Add<T>(SceneFile file, string name, T component, TransformComponent transform) where T : struct
    {
        var id = SceneNames.EntityPrefix + name;
        for (var i = 2; file.Find(id) != null; i++)
            id = $"{SceneNames.EntityPrefix}{name}_{i}";
        file.AddEntity(id);
        file.SetComponent(id, transform);
        file.SetComponent(id, component);
    }

    /// <summary>A name of a glTF node as an entity name: lower case, everything else than letters and digits becomes '_'.</summary>
    private static string SegmentOf(string name)
    {
        var segment = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
        return SceneNames.IsSegment(segment) ? segment : "item_" + segment;
    }
}
