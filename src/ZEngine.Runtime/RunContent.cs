using System.Diagnostics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// What a run shows: the render parameters, the palettes and the scene, loaded in the order of docs/架构地图.md 第 3 节.
/// <see cref="Open"/> reads the scene, <see cref="Finish"/> applies what is computed from the whole of it. A scene is the
/// name of a built-in one, the name of a scene of the game (<see cref="IGame.Scenes"/>) or a file; a <c>.world</c> file
/// streams, and so does a <c>.scene</c> file, as a world of its one region (<see cref="Stream"/>, docs/场景与世界合一.md).
/// Dispose it after the window run.
/// </summary>
public sealed class RunContent : IDisposable
{
    private readonly string? _scenePath;
    private readonly ulong _seed;
    private readonly long _loadStart;

    private RunContent(IGame game, string? root, string? paramsPath, RenderSettings settings, PaletteSource palettes, AtmosphereSource atmosphere, SceneHost host, CreatureView? creatures, StreamSession? stream, Scene scene, string? scenePath, ulong seed, long loadStart)
    {
        Game = game;
        Root = root;
        ParamsPath = paramsPath;
        Settings = settings;
        Palettes = palettes;
        Atmosphere = atmosphere;
        Host = host;
        Creatures = creatures;
        Stream = stream;
        Scene = scene;
        _scenePath = scenePath;
        _seed = seed;
        _loadStart = loadStart;
    }

    public IGame Game { get; }

    /// <summary>The content root (<see cref="ContentPaths"/>), or null.</summary>
    public string? Root { get; }

    /// <summary>Full path of the parameter file in use, or null: built-in defaults.</summary>
    public string? ParamsPath { get; }

    public RenderSettings Settings { get; }

    public PaletteSource Palettes { get; }

    /// <summary>The atmosphere profiles, polled for hot reload.</summary>
    public AtmosphereSource Atmosphere { get; }

    /// <summary>The scene brings its own palette (some built-in ones): the palette files are not applied to it.</summary>
    public bool OwnPalette { get; private set; }

    public SceneHost Host { get; }

    /// <summary>The creatures, when the scene is one the game names (<see cref="IGame.Scenes"/>) or has creatures and is played.</summary>
    public CreatureView? Creatures { get; }

    /// <summary>The streamed world, or null for a scene that is loaded whole: a built-in one, a model file, or a <c>.scene</c> with what cannot be in a world yet.</summary>
    public StreamSession? Stream { get; }

    public Scene Scene { get; }

    /// <summary>Milliseconds from <see cref="Open"/> to the end of <see cref="Finish"/>.</summary>
    public double LoadMs { get; private set; }

    /// <summary>
    /// Whether <paramref name="name"/> can be shown: a built-in scene or a scene of the game (<paramref name="path"/> null),
    /// or a file that exists (<paramref name="path"/> its full path).
    /// </summary>
    public static bool TryResolveScene(IGame game, string name, string? root, out string? path)
    {
        path = null;
        if (BuiltinScenes.Names.Contains(name) || CreatureView.IsScene(game, name))
            return true;
        path = ContentPaths.Resolve(name, root);
        return path != null;
    }

    /// <summary>--params if given (must exist), else the .params beside a .world, else <paramref name="fallback"/> under the content root (a shell's default), else none.</summary>
    public static string? ResolveParams(RunOptions options, string? root, string? fallback, out string error)
    {
        error = "";
        if (options.Params != null)
        {
            var path = ContentPaths.Resolve(options.Params, root);
            if (path == null)
                error = $"params file not found: {options.Params}";
            return path;
        }
        if (WorldFile.IsWorld(options.Scene) && ContentPaths.Resolve(Path.ChangeExtension(options.Scene, ".params"), root) is { } ofWorld)
            return ofWorld;
        if (root != null && fallback != null)
        {
            var defaultPath = Path.Combine(root, fallback);
            if (File.Exists(defaultPath))
                return defaultPath;
        }
        Console.WriteLine(fallback == null ? "note: no params file for this scene; using built-in defaults" : "note: no params file found (repository root not located); using built-in defaults");
        return null;
    }

    /// <summary>Loads the parameters, the palettes and the scene.</summary>
    /// <param name="scenePath">The scene's file, or null for a built-in scene or a scene of the game (<see cref="TryResolveScene"/>).</param>
    /// <param name="extraContent">Content folders of the shell besides the game's own, relative to the content root.</param>
    /// <param name="realTime">A window: a streamed world's late cells are logged and its picture never waits after the first frame. Otherwise everything waits.</param>
    public static RunContent Open(IGame game, RunOptions options, string? root, string? paramsPath, string sceneName, string? scenePath, IReadOnlyList<string>? extraContent, bool realTime)
    {
        var settings = new RenderSettings();
        if (paramsPath != null)
            settings.Apply(ParamFile.Load(paramsPath), Console.Out);
        settings.DayTimes = ContentPaths.LoadDayRates(root, game).Times;
        var palettes = new PaletteSource(settings, Path.GetDirectoryName(paramsPath) ?? Environment.CurrentDirectory, Console.Out);
        var atmosphere = new AtmosphereSource(settings, palettes, Console.Out);
        var loadStart = Stopwatch.GetTimestamp();
        var host = new SceneHost(game, root, extraContent);
        // A scene the game names is its file, and always played.
        var isNamed = CreatureView.IsScene(game, sceneName);
        var file = isNamed ? CreatureView.PathOf(game, sceneName, root) : scenePath;
        var stream = file == null ? null : StreamSession.OpenFile(file, host, root, realTime, options.LoadSlowdown, paramsPath == null ? null : ParamFile.Load(paramsPath));
        try
        {
            CreatureView? creatures = null;
            // Creatures exist only while the scene is played, like everything the game moves.
            if (stream != null && (options.Play || isNamed) && stream.Content.Scene.Each<CreatureComponent>().Any())
                creatures = CreatureView.Load(root, game, stream.Content.Scene, options.Seed, stream.Content.File);
            else if (stream == null && isNamed)
                creatures = CreatureView.Load(root, game, host, sceneName, options.Seed);
            var scene = (stream == null ? creatures?.Scene : null) ?? stream?.CreateScene(palettes) ?? LoadScene(sceneName, scenePath, host);
            return new RunContent(game, root, paramsPath, settings, palettes, atmosphere, host, creatures, stream, scene, scenePath, options.Seed, loadStart);
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gives the scene the palettes and applies its <c>.materials</c> and <c>.dressing</c>, then the moisture field,
    /// weathering, particles and rain of the parameters. The regions of a streamed world bring their materials, and its rain
    /// map and moisture field come with the camera.
    /// </summary>
    public void Finish()
    {
        var wholeScene = Stream == null;
        OwnPalette = wholeScene && UsePalettes(Scene, Palettes, _scenePath ?? Scene.Source?.Files[0].Path);
        if (wholeScene && ParamsPath != null)
            MoistureData.ApplyIfPresent(Scene, ParamFile.Load(ParamsPath), Console.Out);
        if (!OwnPalette && ParamsPath != null)
            Weathering.ApplyIfPresent(Scene, ParamFile.Load(ParamsPath), Palettes.Open, Console.Out);
        if (ParamsPath != null)
            ParticleScene.ApplyIfPresent(Scene, ParamFile.Load(ParamsPath), _seed, ContentPaths.ParticleDirectory(Root), Console.Out);
        if (!wholeScene && ParamsPath != null)
            RainScene.AddWorldEmitters(Scene, ParamFile.Load(ParamsPath), Path.GetDirectoryName(ParamsPath)!, Console.Out);
        if (wholeScene && ParamsPath != null)
            RainScene.ApplyIfPresent(Scene, ParamFile.Load(ParamsPath), Path.GetDirectoryName(ParamsPath)!, Console.Out);
        if (Stream != null)
            Creatures?.AddTo(Scene);
        LoadMs = Stopwatch.GetElapsedTime(_loadStart).TotalMilliseconds;
    }

    /// <summary>--cam, else --camera (file camera by index or name), else the scene default.</summary>
    public CameraPose ResolveCamera(RunOptions options, out string error)
    {
        error = "";
        if (options.Camera is { } pose)
            return pose;
        if (options.CameraName == null)
            return Scene.DefaultCamera();
        if (Scene.TryFindCamera(options.CameraName, out var camera))
        {
            Console.WriteLine($"camera: {camera.Name}");
            return camera.Pose;
        }
        var available = string.Join(", ", Scene.Cameras.Select((c, i) => $"{i}:{c.Name}"));
        if (available.Length == 0)
            available = "none";
        error = $"camera '{options.CameraName}' not found in scene (available: {available})";
        return default;
    }

    /// <summary>The probe bake cache folder of the run.</summary>
    public string BakeDirectory(RunOptions options) => ContentPaths.BakeDirectory(options.BakeDir, Root);

    public void Dispose() => Stream?.Dispose();

    private static Scene LoadScene(string name, string? path, SceneHost host)
    {
        if (path == null && BuiltinScenes.TryCreate(name, out var builtin))
            return builtin;
        if (SceneHost.IsScene(path!))
            return SceneLoader.Load(host.Load(path!), host.AssetRoot, Console.Out);
        return GltfLoader.Load(path!, Console.Out);
    }

    /// <summary>
    /// Gives the scene the params palettes and applies its .materials file (strict). Built-in scenes that bring their
    /// own palette (e.g. paletteplane) keep it; returns true for those.
    /// </summary>
    private static bool UsePalettes(Scene scene, PaletteSource palettes, string? scenePath)
    {
        if (scene.PaletteOpen != Palette.Default || scene.PaletteClosed != Palette.Default)
            return true;
        (scene.PaletteOpen, scene.PaletteClosed, scene.RegionPalettes) = palettes.For(scene.Source, scene.AssetRoot);
        Console.WriteLine($"palette: open {palettes.OpenName} ({palettes.Open.Rows.Count} rows), closed {palettes.ClosedName} ({palettes.Closed.Rows.Count} rows)");
        if (scenePath == null)
        {
            BuiltinScenes.ResolveRows(scene, palettes.Open);
            return false;
        }
        var materialsPath = MaterialsFile.ApplyIfPresent(scene, scenePath, palettes.Open);
        if (materialsPath != null)
            Console.WriteLine($"materials: {materialsPath}");
        else
            Console.WriteLine($"materials: no {Path.GetFileName(MaterialsFile.PathFor(scenePath))}, all materials use row 0");
        DressingFile.ApplyIfPresent(scene, scenePath, palettes.Open, Console.Out);
        return false;
    }
}
