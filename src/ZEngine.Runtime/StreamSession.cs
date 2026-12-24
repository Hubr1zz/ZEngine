using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Runtime;

/// <summary>
/// A streamed world (a <c>.world</c> file) in a run: opens it, gives simulation worlds their <see cref="WorldStream"/> and
/// makes the picture. Dispose it after the simulation worlds and the renderer.
/// </summary>
public sealed class StreamSession : IDisposable
{
    private const float EyeHeight = 1.5f;
    private const float FollowDistance = 4f;

    /// <summary>The same for a creature, which is the size of a dog (m).</summary>
    private const float CreatureEyeHeight = 0.5f;
    private const float CreatureFollowDistance = 2.5f;
    private const float WallGap = 0.2f;

    private readonly LoadQueue _queue;

    /// <summary>Its own thread: a bake takes seconds, and loading must not wait for it.</summary>
    private readonly LoadQueue _bakes = new(1);

    /// <summary>What the light is baked with; null = no probes in the picture.</summary>
    private readonly RenderSettings? _probes;
    private readonly CellSource _cells;
    private readonly bool _realTime;
    private WorldPresentation? _presentation;

    /// <summary>The game was asked for its movable things since the picture was made.</summary>
    private bool _hasMoved;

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

    /// <param name="realTime">A window that plays: late cells are logged and the picture never waits after its first frame. Otherwise (headless) everything waits.</param>
    /// <param name="slowdown">--load-slowdown.</param>
    /// <param name="parameters">Render parameters, for what the picture derives from the regions (rain map, moisture field); null when nothing is drawn.</param>
    public static StreamSession Open(string path, SceneHost host, string? root, bool realTime, int slowdown, ParamFile? parameters)
    {
        var file = WorldFile.Load(path);
        return Open(file, ComposedScene.Load(file, host.ScanPrefabs()), host, root, realTime, slowdown, parameters);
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
        _hasMoved = false;
        _presentation = new WorldPresentation(content, palettes.Open, _queue, !_realTime, Console.Out, allowGaps, _probes == null ? null : (_bakes, _probes));
        (_presentation.Scene.PaletteOpen, _presentation.Scene.PaletteClosed, _presentation.Scene.RegionPalettes) = palettes;
        return _presentation.Scene;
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

    /// <summary>Once per frame: the lamps as the game has them now (<see cref="IGame.ChangeLights"/>).</summary>
    public void ChangeLights(IGame game, World world)
    {
        if (_presentation is not { Lights: var lights })
            return;
        lights.Begin();
        game.ChangeLights(world, lights);
        lights.End();
    }

    /// <summary>After every tick: the movable things as the game has them now (<see cref="IGame.MoveObjects"/>).</summary>
    public void MoveObjects(IGame game, World world)
    {
        if (_presentation is not { Objects: var objects })
            return;
        _hasMoved = true;
        objects.Begin();
        game.MoveObjects(world, objects);
        objects.End();
    }

    /// <summary>Once per frame: how far it is into the next tick (<paramref name="alpha"/>).</summary>
    public void ShowObjects(IGame game, World world, float alpha)
    {
        if (_presentation == null)
            return;
        // A new picture of a world that may stand still.
        if (!_hasMoved)
            MoveObjects(game, world);
        _presentation.Objects.Alpha = alpha;
    }

    /// <summary>The view over the shoulder of the player: <paramref name="fly"/>'s direction from behind <paramref name="player"/>, in front of walls.</summary>
    public static CameraPose Follow(World world, Vector3 player, CameraPose fly, bool isCreature)
    {
        var eye = player + new Vector3(0f, isCreature ? CreatureEyeHeight : EyeHeight, 0f);
        var back = -MathUtil.ForwardFromYawPitch(fly.Yaw, fly.Pitch);
        var distance = isCreature ? CreatureFollowDistance : FollowDistance;
        if (world.Get<WorldStream>() is { } solids && solids.Raycast(eye, back * distance, out var hit))
            distance = MathF.Max(hit.Fraction * distance - WallGap, 0f);
        return fly with { Position = eye + back * distance };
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
