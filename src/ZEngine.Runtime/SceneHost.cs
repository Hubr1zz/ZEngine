using ZEngine.Animation;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Runtime;

/// <summary>
/// Where a run's component types, prefabs and other content come from: every engine module that has components, the
/// current game's own, and the content folders: the game's asset folder (<see cref="IGame.AssetRoot"/>) first, then the
/// shared ones it declares (<see cref="IGame.SharedContent"/>), then what the shell adds (the development shell: its test
/// content). Loads <c>.scene</c> files.
/// </summary>
public sealed class SceneHost
{
    private readonly string[] _simulationComponents;

    /// <param name="root">The content root (<see cref="ContentPaths"/>); null: the working directory.</param>
    /// <param name="extraContent">Further content folders, relative to the content root.</param>
    public SceneHost(IGame game, string? root, IReadOnlyList<string>? extraContent = null)
    {
        AssetRoot = root ?? Environment.CurrentDirectory;
        GameFolders = [game.AssetRoot, .. game.SharedContent];
        ContentFolders = [.. GameFolders.Concat(extraContent ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Select(folder => Path.Combine(AssetRoot, folder))];
        CoreComponents.Register(Registry);
        AudioComponents.Register(Registry);
        RenderComponents.Register(Registry);
        SimulationComponents.Register(Registry);
        AnimationComponents.Register(Registry);
        game.RegisterComponents(Registry);
        var simulation = new ComponentRegistry();
        SimulationComponents.Register(simulation);
        game.RegisterComponents(simulation);
        _simulationComponents = [.. simulation.Types.Select(type => type.Id)];
    }

    /// <summary>Folder that asset paths in components are relative to: the content root.</summary>
    public string AssetRoot { get; }

    /// <summary>The folders prefabs, sounds and the mix are looked for in, the game's own first.</summary>
    public IReadOnlyList<string> ContentFolders { get; }

    /// <summary>The folders the game's content may name files in, relative to the content root: its own, then the shared ones it declares.</summary>
    public IReadOnlyList<string> GameFolders { get; }

    public ComponentRegistry Registry { get; } = new();

    public static bool IsScene(string path) => path.EndsWith(SceneFile.SceneExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the scene file and the prefabs it uses from disk; fields the text leaves out are logged (run <c>scenes format</c>).</summary>
    public ComposedScene Load(string path)
    {
        var scene = ComposedScene.Load(path, ScanPrefabs());
        foreach (var missing in scene.Files.SelectMany(file => file.MissingFields))
            Console.WriteLine($"scene: {missing}");
        return scene;
    }

    /// <summary>The scene for the head of a replay: its file and the hash of what the simulation reads from it.</summary>
    /// <param name="reference">The file as <see cref="ContentPaths.Reference"/> names it.</param>
    /// <param name="world">The world file the scene was composed from, or null.</param>
    public ReplayScene Stamp(string reference, ComposedScene scene, WorldFile? world = null) => new(reference, SceneFingerprint.Compute(scene, _simulationComponents, AssetRoot, world));

    public PrefabLibrary ScanPrefabs() => PrefabLibrary.Scan(Registry, ContentFolders);
}

/// <summary>
/// Hot reload of a scene's text: polls the region and prefab files and swaps in the lights of the new text. Everything
/// else (models, boxes, particles, creatures) is built once, so those changes need a restart. In a streamed world the cells
/// are not cut again and nothing is baked again (<see cref="StreamSession.Rewrite"/>).
/// </summary>
public sealed class SceneWatcher
{
    private readonly SceneHost _host;
    private readonly StreamSession? _stream;
    private readonly string _path;
    private readonly int _modelLights;
    private ComposedScene _scene;
    private (DateTime Write, long Length)[] _stamps;

    /// <param name="stream">The streamed world that <paramref name="scene"/> is the picture of, or null for a scene loaded whole.</param>
    public SceneWatcher(SceneHost host, Scene scene, StreamSession? stream = null)
    {
        _host = host;
        _stream = stream;
        _scene = scene.Source!;
        _path = _scene.Files[0].Path;
        if (stream == null)
            _modelLights = scene.Lights.Count - SceneLoader.ReadLights(_scene).Count();
        _stamps = Stamps();
    }

    /// <summary>Told about the new text: what else follows it besides the lights (the sound).</summary>
    public Action<ComposedScene>? Reloaded { get; set; }

    /// <summary>Call once per frame; text that does not read keeps the previous lights and logs why.</summary>
    public void Poll(Scene scene, Renderer renderer)
    {
        if (!Changed())
            return;
        ComposedScene next;
        try
        {
            next = _stream?.Rewrite(_host) ?? _host.Load(_path);
        }
        catch (IOException)
        {
            // Still being written by an editor; retry next poll.
            return;
        }
        catch (FormatException e)
        {
            _stamps = Stamps();
            Console.Error.WriteLine($"scene: not reloaded, keeping the previous one: {e.Message}");
            return;
        }
        _scene = next;
        _stamps = Stamps();
        if (_stream == null)
            renderer.SetLights([.. scene.Lights.Take(_modelLights), .. SceneLoader.ReadLights(next)]);
        renderer.SetPostZones(PostZones.FromScene(next));
        Reloaded?.Invoke(next);
        if (_stream == null)
            Console.WriteLine($"scene: {_path} reloaded (lights, post zones and sound; restart for everything else)");
        else if (_stream.FollowsLights)
            Console.WriteLine($"scene: {_path} reloaded (lights, post zones and sound; the indirect light follows near the camera, everything else needs a restart, 间接光在相机附近跟上，其余改动要重开)");
        else
            Console.WriteLine($"scene: {_path} reloaded (lights, post zones and sound; the baked indirect light and everything else need a restart, 间接光和其余改动要重开)");
    }

    private bool Changed()
    {
        var paths = _scene.SourcePaths;
        for (var i = 0; i < paths.Count; i++)
        {
            // A missing file is about to be written again or was deleted: the loaded scene stays either way.
            if (Stamp(paths[i]) is var stamp && stamp != default && stamp != _stamps[i])
                return true;
        }
        return false;
    }

    private (DateTime Write, long Length)[] Stamps() => [.. _scene.SourcePaths.Select(Stamp)];

    private static (DateTime Write, long Length) Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
    }
}
