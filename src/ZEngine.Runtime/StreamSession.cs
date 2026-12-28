using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Runtime;

/// <summary>
/// A streamed world in a run (a <c>.world</c> file, or a <c>.scene</c> file as a world of its one region): opens it, gives
/// simulation worlds their <see cref="WorldStream"/> and makes the picture. Dispose it after the simulation worlds and the renderer.
/// </summary>
public sealed class StreamSession : IDisposable
{
    private readonly LoadQueue _queue;

    /// <summary>Its own thread: a bake takes seconds, and loading must not wait for it.</summary>
    private readonly LoadQueue _bakes = new(1);

    /// <summary>What the light is baked with; null = no probes in the picture.</summary>
    private readonly RenderSettings? _probes;
    private readonly CellSource _cells;
    private readonly bool _realTime;
    private WorldPresentation? _presentation;

    /// <summary>What the simulation runs in: the content the session began with.</summary>
    private readonly string _cacheRoot;
    private readonly string _assetRoot;
    private readonly ParamFile? _parameters;

    private StreamSession(WorldContent content, string reference, LoadQueue queue, bool realTime, string assetRoot, string cacheRoot, ParamFile? parameters)
    {
        _parameters = parameters;
        if (parameters != null)
        {
            var settings = new RenderSettings();
            settings.Apply(parameters, TextWriter.Null);
            _probes = settings.ProbeEnabled ? settings : null;
        }
        _assetRoot = assetRoot;
        _cacheRoot = cacheRoot;
        Content = content;
        Reference = reference;
        _queue = queue;
        _realTime = realTime;
        _cells = new CellSource(content, queue, realTime ? Console.Out : TextWriter.Null);
    }

    public WorldContent Content { get; }

    /// <summary>The world file as replays and states name it.</summary>
    public string Reference { get; }

    /// <summary>Cells still waiting to be read.</summary>
    public int Pending => _queue.Pending;

    /// <summary>How often the simulation had to wait for a cell.</summary>
    public int Waits => _cells.Waits;

    /// <summary>What the picture holds; null before <see cref="CreateScene(PaletteSource)"/>.</summary>
    public PresentationStats? Picture => _presentation?.Stats;

    /// <summary>The indirect light of the picture; null without probes.</summary>
    public WorldProbes? Probes => _presentation?.Probes;

    /// <summary>What <see cref="CreateScene(PaletteSource)"/> made last, with the windows around the camera.</summary>
    public Scene? Scene => _presentation?.Scene;

    /// <summary>Counts the pictures made: a new one knows nothing of what the game changed (<see cref="Presentation"/> tells it again).</summary>
    public int PictureVersion { get; private set; }

    /// <summary>The indirect light of the picture follows lamps that change (<see cref="WorldPresentation.FollowsLights"/>).</summary>
    public bool FollowsLights => _presentation?.FollowsLights == true;

    /// <summary>The lamps of the picture that the game can change; null before there is a picture.</summary>
    public WorldLights? Lights => _presentation?.Lights;

    /// <summary>The movable things of the picture; null before there is a picture.</summary>
    public WorldObjects? Objects => _presentation?.Objects;

    /// <param name="realTime">A window that plays: late cells are logged and the picture never waits after its first frame. Otherwise (headless) everything waits.</param>
    /// <param name="slowdown">--load-slowdown.</param>
    /// <param name="parameters">Render parameters, for what the picture derives from the regions (rain map, moisture field); null when nothing is drawn.</param>
    public static StreamSession Open(string path, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        var file = WorldFile.Load(path);
        return Open(file, ComposedScene.Load(file, host.ScanPrefabs()), host, root, realTime, slowdown, parameters);
    }

    /// <summary>
    /// Opens one <c>.scene</c> file as a world of one region that is kept whole (<see cref="SingleRegion"/>); null when it holds
    /// something that cannot be in a world yet and is to be loaded whole (<see cref="SingleRegion.WholeOnly"/>).
    /// </summary>
    public static StreamSession? OpenSingle(string scenePath, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        if (SingleRegion.TryOpen(scenePath, host.ScanPrefabs(), host.AssetRoot, Console.Out) is not var (file, scene))
            return null;
        return Open(file, scene, host, root, realTime, slowdown, parameters);
    }

    /// <summary>The same for a scene in memory (the editor's, with what is not saved yet).</summary>
    public static StreamSession? OpenSingle(ComposedScene edited, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        if (SingleRegion.TryWrap(edited, host.AssetRoot, Console.Out) is not var (file, scene))
            return null;
        return Open(file, scene, host, root, realTime, slowdown, parameters);
    }

    /// <summary>A <c>.world</c> streams, and so does a <c>.scene</c> (<see cref="OpenSingle(string, SceneHost, string?, bool, int, ParamFile?)"/>); null for anything else.</summary>
    public static StreamSession? OpenFile(string path, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        if (WorldFile.IsWorld(path))
            return Open(path, host, root, realTime, slowdown, parameters);
        return SceneHost.IsScene(path) ? OpenSingle(path, host, root, realTime, slowdown, parameters) : null;
    }

    /// <summary>Opens a world as it is in memory (the editor's, with what is not saved yet).</summary>
    public static StreamSession Open(WorldFile file, ComposedScene scene, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        var cache = ContentPaths.StreamCacheDirectory(root);
        var content = OpenContent(file, scene, host.AssetRoot, cache, parameters);
        return new StreamSession(content, ContentPaths.Reference(file.Path, root), new LoadQueue(slowdown: slowdown), realTime, host.AssetRoot, cache, parameters);
    }

    private static WorldContent OpenContent(WorldFile file, ComposedScene scene, string assetRoot, string cacheRoot, ParamFile? parameters)
    {
        var rain = parameters == null ? null : RainScene.ReadSettings(parameters, scene);
        return WorldContent.Open(file, scene, assetRoot, cacheRoot, Console.Out, rain, parameters == null ? null : MoistureSettings.Read(parameters));
    }

    /// <summary>The renderer's scene: the regions' materials with <paramref name="palettes"/>, lights and cameras; the meshes stream in.</summary>
    public Scene CreateScene(PaletteSource palettes) => CreateScene(Content, palettes.For(Content.Scene, _assetRoot), false);

    /// <summary>
    /// The picture of <paramref name="scene"/>, an edited version of the world being played; the simulation stays in
    /// <see cref="Content"/>. Throws, and keeps the old picture, when it cannot be shown.
    /// </summary>
    public Scene CreateScene(WorldFile file, ComposedScene scene, PaletteSet palettes) => CreateScene(scene == Content.Scene ? Content : OpenContent(file, scene, _assetRoot, _cacheRoot, _parameters), palettes, true);

    private Scene CreateScene(WorldContent content, PaletteSet palettes, bool allowGaps)
    {
        PictureVersion++;
        _presentation = new WorldPresentation(content, palettes.Open, _queue, !_realTime, Console.Out, allowGaps, _probes == null ? null : (_bakes, _probes));
        (_presentation.Scene.PaletteOpen, _presentation.Scene.PaletteClosed, _presentation.Scene.RegionPalettes) = palettes;
        return _presentation.Scene;
    }

    /// <summary>
    /// Reads the text of the world again, after an edit on disk, and shows its lights as written now
    /// (<see cref="WorldPresentation.Rewrite"/>); the simulation and the cells stay as opened. Returns the scene as read, for
    /// what else follows the text. Throws what reading it throws, and then changes nothing.
    /// </summary>
    public ComposedScene Rewrite(SceneHost host)
    {
        var edited = Read(host);
        _presentation?.Rewrite(edited);
        return edited;
    }

    private ComposedScene Read(SceneHost host)
    {
        var path = Content.File.Path;
        if (WorldFile.IsWorld(path))
            return ComposedScene.Load(WorldFile.Load(path), host.ScanPrefabs());
        if (SingleRegion.TryOpen(path, host.ScanPrefabs(), host.AssetRoot, TextWriter.Null) is not var (_, scene))
            throw new FormatException($"{path} now holds what cannot be in a world yet: open it again, it is then loaded whole");
        return scene;
    }

    /// <summary>Connects a world to the loaded data: its stream from a state or replay, or a new one. Waits for the cells around the focus.</summary>
    public void Attach(World world, IGame game)
    {
        var stream = world.Get<WorldStream>();
        if (stream == null)
            world.AddModule(stream = new WorldStream(Reference));
        if (stream.Reference != Reference)
            throw new FormatException($"the state belongs to {stream.Reference}, not to {Reference}");
        stream.Bind(world, _cells, game.Focus);
    }

    public string Summary()
    {
        var text = FormattableString.Invariant($"stream: the simulation waited {_cells.Waits} time(s) for a cell, {_cells.WaitedMs:F1} ms in all");
        if (_presentation?.Stats is not { } stats)
            return text;
        return text + FormattableString.Invariant($"; picture: {stats.Shown} of {stats.Wanted} part(s), {stats.GpuBytes / 1048576.0:F1} MB on the GPU");
    }

    public void Dispose()
    {
        _presentation?.Stop();
        _bakes.Dispose();
        _cells.Dispose();
        _queue.Dispose();
    }
}
