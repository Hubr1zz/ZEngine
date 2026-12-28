#if DEBUG
using System.Diagnostics;
using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Streaming;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>
/// --edit (development builds): the level editor (docs/编辑器.md, <see cref="EditorApp"/>) around the current
/// <see cref="IGame"/>. This class owns what every window run has — window, device, hot reload, feedback, UI scripts — and the
/// loop; the editor draws the scene and the panels.
/// </summary>
internal static class EditorRun
{
    // Counted over the whole process, for UI scripts that open a scene with other parameters.
    private static readonly long _runStart = Stopwatch.GetTimestamp();
    private static int _frame;

    public static int Run(Options options, IGame game, string? root)
    {
        using var window = RunWindow.Open("ZEngine 编辑器", options);
        using var gpu = GpuDevice.Create(new SurfaceSource(window.Hwnd, window.HInstance));
        if (game.InputMap != null)
            window.OpenGamepads(Console.Out);
        HotReloadHost.UseShaderSources(root);
        var script = UiScript.FromEnvironment();
        var scenePath = options.SceneGiven ? ContentPaths.Resolve(options.Scene, root) ?? throw new FileNotFoundException($"scene file not found: {options.Scene}") : null;
        while (true)
        {
            var (code, next) = Run(options, game, root, window, gpu, script, scenePath);
            if (next == null)
                return code;
            scenePath = next;
        }
    }

    /// <summary>The parameter file of a scene: <c>--params</c>, else the file of the same name next to it, else the testbed's default.</summary>
    public static string? ParamsFor(Options options, string? scenePath, string? root)
    {
        if (options.Params == null && scenePath != null && Path.ChangeExtension(scenePath, ".params") is var own && File.Exists(own))
            return Path.GetFullPath(own);
        return Program.ResolveParams(options, root, out _);
    }

    // One editor with one parameter file; returns the scene to go on with when the person opens one that has another.
    private static (int Code, string? Next) Run(Options options, IGame game, string? root, Window window, GpuDevice gpu, UiScript? script, string? scenePath)
    {
        var outDir = Path.GetFullPath(options.Out ?? "out");
        var scenes = new SceneHost(game, root, TestContent.Folders);
        using var audio = root == null ? null : new AudioHost(scenes.ContentFolders, options.NoAudio);
        var host = new EditorGameHost(options, game, root, outDir, audio, scenes);
        var paramsPath = host.ParamsPath = ParamsFor(options, scenePath ?? EditorApp.LastScene(host), root);
        var settings = new RenderSettings();
        if (paramsPath != null)
            settings.Apply(ParamFile.Load(paramsPath), Console.Out);
        settings.DayTimes = ContentPaths.LoadDayRates(root, game).Times;
        var palettes = new PaletteSource(settings, Path.GetDirectoryName(paramsPath) ?? Environment.CurrentDirectory, Console.Out) { IsLenient = true };
        var atmosphere = new AtmosphereSource(settings, palettes, Console.Out);
        host.Palettes = scene => palettes.For(scene, host.AssetRoot);
        using var target = RunWindow.CreateTarget(gpu, window, options);
        using var tools = new ToolsHost(window, gpu, target.Format, Console.Out);
        tools.Nav.HasPicture = true;
        host.CreateMenu = actions => new GameMenu(window, gpu, target.Format, game, root, options, automated: true, actions, audio?.System, (_, _) => { }, embedded: true);
        var builder = new SceneBuilder(host.AssetRoot, paramsPath, ContentPaths.ParticleDirectory(root), options.Seed, host.Palettes) { AddExtras = TerrainView.Add };
        using var app = new EditorApp(gpu, window, target, tools, host, settings, builder, ContentPaths.BakeDirectory(options.BakeDir, root), scenePath, Console.Out);
        if (options.Camera is { } camera)
            app.Editor.Camera.Jump(camera);
        var watcher = paramsPath == null ? null : new ParamWatcher(paramsPath, Console.Out);
        if (paramsPath != null)
            tools.AddParams(paramsPath, watcher, ApplyParams);
        if (TestContent.ThemePath(root) is { } theme)
            tools.WatchTheme(theme);
        var hot = new HotReloadHost(outDir, root, app.View.Renderer, watcher, ApplyParams) { CodeUpdated = app.ReloadExtensions };
        app.View.RendererReplaced += hot.Use;
        tools.SetHotReload(hot.Journal, hot.RestartTooltip(false));
        var weather = new WeatherTool(tools, settings, atmosphere, ContentPaths.LoadWeatherRates(root, game));
        Console.WriteLine($"editor: {game.Name}, {app.Editor.Document.Path} on {gpu.AdapterName} ({gpu.BackendName})");

        Readback? picture = null;
        Readback? screen = null;
        var restarting = false;
        var clock = Stopwatch.GetTimestamp();
        var lastRendered = true;
        try
        {
            while (!app.IsClosing)
            {
                var shot = script?.Run(_frame++, Stopwatch.GetElapsedTime(_runStart).TotalSeconds, window, tools, ((EditorPlay?)app.Session)?.Menu);
                window.PumpEvents(FramePacing.IdleWaitMs(WindowRun.IsMinimized(window.Input), lastRendered));
                if (script is { Quit: true })
                    break;
                var input = window.Input;
                if (watcher != null && watcher.Poll())
                    ApplyParams(watcher.Current);
                if (palettes.Poll(settings))
                {
                    app.View.PalettesChanged(palettes.Current);
                    hot.PalettesReloaded(palettes);
                }
                atmosphere.Poll(settings);
                hot.Poll();
                if (input.Resized && input.Width > 0 && input.Height > 0)
                    target.Resize(input.Width, input.Height);
                var now = Stopwatch.GetTimestamp();
                var seconds = Stopwatch.GetElapsedTime(clock, now).TotalSeconds;
                clock = now;
                var session = (EditorPlay?)app.Session;
                if (session != null)
                    session.Frozen = tools.FeedbackOpen;
                app.SoundPaused = tools.FeedbackOpen;
                // Scripted runs keep the fixed render clock so their pictures repeat.
                app.FrameSeconds = script == null ? seconds : null;
                app.BeginFrame(input, seconds);
                audio?.Poll(seconds);
                tools.FeedbackEnabled = session != null;
                tools.Update(seconds);
                app.EndFrame();
                // The play button may have started or ended it.
                session = (EditorPlay?)app.Session;
                weather.Update(app.View.Renderer, session?.Play, seconds);
                session?.ShowCells(tools.Stream, app.ViewPose);
                NavView.Show(tools.Nav, session?.Play.World, session?.Play.Game ?? game);
                if (tools.TakeRestartRequest())
                    app.RequestRestart();
                if (app.TakeRestart() && hot.Restart(app.Editor.Camera.Pose, null))
                {
                    restarting = true;
                    break;
                }
                var feedback = session != null && (tools.TakeFeedbackRequest() || session.Play.FeedbackRequested(input));
                if (WindowRun.IsMinimized(input))
                {
                    lastRendered = true;
                    continue;
                }
                if (shot != null)
                    tools.Capture = screen = Sized(screen, gpu, target);
                if (feedback)
                    picture = Sized(picture, gpu, (int)app.Editor.Camera.Size.X, (int)app.Editor.Camera.Size.Y);
                var stats = app.Render(feedback ? picture : null);
                lastRendered = stats.Rendered;
                tools.Capture = null;
                if (shot != null && stats.Rendered)
                    SaveShot(shot);
                if (feedback)
                    SaveFeedback(session!.Play, stats.Rendered ? picture : null);
            }
        }
        finally
        {
            picture?.Dispose();
            screen?.Dispose();
            if (!restarting && app.NextScene == null)
                hot.Quit();
        }
        Console.WriteLine($"editor: {_frame} frame(s)");
        if (app.NextScene != null)
            return (ExitCodes.Success, app.NextScene);
        if (gpu.UnexpectedErrorCount > 0)
        {
            Console.Error.WriteLine($"error: {gpu.UnexpectedErrorCount} wgpu error(s) reported");
            return (ExitCodes.RuntimeError, null);
        }
        return (script is { Failures: > 0 } ? ExitCodes.RuntimeError : ExitCodes.Success, null);

        void ApplyParams(ParamFile file)
        {
            settings.Apply(file, Console.Out);
            app.SettingsChanged();
        }

        // The window as shown, UI included.
        void SaveShot(string name)
        {
            screen!.Read(target.IsBgra);
            var path = Path.Combine(outDir, name);
            PngWriter.Write(path, screen.Width, screen.Height, screen.Pixels);
            Console.WriteLine($"ui-script: captured {path}");
        }

        void SaveFeedback(PlaySession play, Readback? shown)
        {
            if (play.SaveFeedback(outDir, app.ViewPose, shown) is not { } saved)
                return;
            var entry = saved.Entry;
            tools.OpenFeedback(new FeedbackPanelData(saved.Directory, entry.Tick, entry.PlayerPosition, entry.Commit, entry.CommitDirty, shown?.Width ?? 0, shown?.Height ?? 0, shown?.Pixels), note => PlaySession.WriteNote(saved.Directory, note));
        }
    }

    private static Readback Sized(Readback? readback, GpuDevice gpu, RenderTarget target) => Sized(readback, gpu, target.Width, target.Height);

    private static Readback Sized(Readback? readback, GpuDevice gpu, int width, int height)
    {
        if (readback != null && readback.Width == width && readback.Height == height)
            return readback;
        readback?.Dispose();
        return new Readback(gpu, width, height);
    }
}

/// <summary>The current game as the editor sees it: its component types, folders, extensions and worlds.</summary>
internal sealed class EditorGameHost : IEditorHost
{
    private readonly Options _options;
    private readonly IGame _game;
    private readonly string? _root;
    private readonly AudioHost? _audio;
    private readonly SceneHost _scenes;

    public EditorGameHost(Options options, IGame game, string? root, string outDir, AudioHost? audio, SceneHost scenes)
    {
        _options = options;
        _game = game;
        _root = root;
        _audio = audio;
        _scenes = scenes;
        Registry = _scenes.Registry;
        AssetRoot = Path.GetFullPath(_scenes.AssetRoot);
        ContentFolder = Path.GetFullPath(options.Content ?? _scenes.ContentFolders[0]);
        Directory.CreateDirectory(ContentFolder);
        AssetFolders = [.. _scenes.ContentFolders.Select(Path.GetFullPath).Prepend(ContentFolder).Distinct(StringComparer.OrdinalIgnoreCase)];
        LocalFolder = Path.Combine(outDir, "editor", game.Name);
    }

    /// <summary>The parameter file in use.</summary>
    public string? ParamsPath { get; set; }

    public ComponentRegistry Registry { get; }

    public string AssetRoot { get; }

    public IReadOnlyList<string> AssetFolders { get; }

    public string ContentFolder { get; }

    public string LocalFolder { get; }

    public AudioSystem? Audio => _audio?.System;

    public string TestSound => "demo_knock";

    public bool HasSameParams(string scenePath) => string.Equals(EditorRun.ParamsFor(_options, scenePath, _root), ParamsPath, StringComparison.OrdinalIgnoreCase);

    public void RegisterExtensions(EditorExtensions extensions) => GameCatalog.RegisterEditor(_game.Name, extensions);

    /// <summary>The palettes the editor draws with.</summary>
    public Func<ComposedScene, PaletteSet> Palettes { get; set; } = _ => new PaletteSet(Palette.Default, Palette.Default, RegionPalettes.None);

    /// <summary>Makes the game's menu for a play session from its actions; null leaves the game without one.</summary>
    public Func<ActionInput, GameMenu>? CreateMenu { get; set; }

    public IPlaySession StartPlay(ComposedScene scene, WorldFile? world)
    {
        var session = new EditorPlay(_options, _game, _scenes, scene, world, ParamsPath, _root, Palettes, CreateMenu);
        if (_audio != null)
            session.Play.Presentation.Audio = _audio.System;
        return session;
    }
}

/// <summary>
/// A <see cref="PlaySession"/> inside the editor. A scene with creatures runs as that scene's world, any other one as the
/// game's own world with the player's marker, the same as <c>--play</c>. A <c>.world</c> runs streamed: the simulation loads
/// the cells around the player from the content at the start, the picture what the camera sees of the content as edited.
/// A single scene runs the same way, as a world of its one region (<see cref="StreamSession.OpenSingle(ComposedScene, SceneHost, string?, bool, int, ParamFile?)"/>),
/// unless it holds what cannot be in a world yet: then it is played whole, in the picture the editor draws.
/// Esc and the gamepad's start button open the game's menu over the picture (<see cref="GameMenu"/>); the game stands still
/// while it is open, as in <c>--play</c>.
/// </summary>
internal sealed class EditorPlay : IPlaySession
{
    private readonly ParamFile? _params;
    private readonly string? _paramsPath;
    private readonly string? _root;
    private readonly ulong _seed;
    private readonly Func<ComposedScene, PaletteSet> _palettes;
    private readonly StreamSession? _stream;
    private readonly StreamView? _cells;
    private readonly SceneHost _scenes;
    private bool _paused;
    private bool _frozen;

    public EditorPlay(Options options, IGame game, SceneHost scenes, ComposedScene scene, WorldFile? world, string? paramsPath, string? root, Func<ComposedScene, PaletteSet> palettes, Func<ActionInput, GameMenu>? createMenu = null)
    {
        _root = root;
        _seed = options.Seed;
        _palettes = palettes;
        _paramsPath = paramsPath;
        _params = paramsPath == null ? null : ParamFile.Load(paramsPath);
        _scenes = scenes;
        _stream = world == null ? StreamSession.OpenSingle(scene, scenes, root, realTime: true, options.LoadSlowdown, _params) : StreamSession.Open(world, scene, scenes, root, realTime: true, options.LoadSlowdown, _params);
        _cells = _stream == null ? null : new StreamView(_stream);
        try
        {
            // The simulation runs in what was opened: for a single scene, the scene with its region.
            if (_stream != null)
                (scene, world) = (_stream.Content.Scene, _stream.Content.File);
            var hasCreatures = scene.Each<CreatureComponent>().Any();
            if (hasCreatures && world == null && scene.Single<TerrainComponent>() == null)
                throw new FormatException("生物要站在地面上：给场景放一块“地面”");
            var creatures = hasCreatures ? CreatureView.Load(root, game, scene, options.Seed, world) : null;
            var path = world?.Path ?? scene.Files[0].Path;
            Play = new PlaySession(options.ForScene(path), null, paramsPath, root, creatures, game, scenes.Stamp(ContentPaths.Reference(path, root), scene, world), _stream, hasCreatures ? null : scene, world);
        }
        catch
        {
            _stream?.Dispose();
            throw;
        }
        Menu = createMenu?.Invoke(Play.PlayerInput.Actions);
    }

    public PlaySession Play { get; }

    /// <summary>The game's menu, or null.</summary>
    public GameMenu? Menu { get; }

    public IFrameUi? GameUi => Menu?.Renderer;

    public bool TakeEndRequest() => Menu != null && Menu.TakeQuitRequest();

    /// <summary>The feedback panel is open: the game stands still without showing as paused.</summary>
    public bool Frozen
    {
        set
        {
            _frozen = value;
            Freeze();
        }
    }

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            Freeze();
        }
    }

    // The open menu stops the ticks like the feedback panel does: not shown as paused, and not in a recorded clip.
    private void Freeze() => Play.Paused = _paused || _frozen || Menu is { IsOpen: true };

    public long Tick => Play.Tick;

    public World World => Play.World;

    public IGame Game => Play.Game;

    public void AddTo(Scene drawn) => Play.AddTo(drawn);

    public Scene? OpenStreamed(ComposedScene scene, WorldFile? world)
    {
        if (_stream == null)
            return null;
        var palettes = _palettes(scene);
        if (world == null)
        {
            if (SingleRegion.TryWrap(scene, _scenes.AssetRoot, TextWriter.Null) is not var (single, wrapped))
                throw new FormatException($"{string.Join("、", SingleRegion.WholeOnly(scene))} 还不能进世界：停止试玩再开始，这个场景会整份载入");
            (world, scene) = (single, wrapped);
        }
        var drawn = _stream.CreateScene(world, scene, palettes);
        if (_params != null)
        {
            Weathering.ApplyIfPresent(drawn, _params, palettes.Open, TextWriter.Null);
            ParticleScene.ApplyIfPresent(drawn, _params, _seed, ContentPaths.ParticleDirectory(_root), TextWriter.Null);
            RainScene.AddWorldEmitters(drawn, _params, Path.GetDirectoryName(_paramsPath)!, TextWriter.Null);
        }
        Play.AddTo(drawn);
        return drawn;
    }

    /// <summary>Fills the 流式格子 view.</summary>
    public void ShowCells(StreamPanel panel, CameraPose camera) => _cells?.Show(panel, camera, Play.World, Play.Game);

    public void Update(Input input, CameraPose camera, PlayPicture picture, double deltaSeconds)
    {
        Freeze();
        Play.Update(input, camera, deltaSeconds);
        Menu?.Update(input, deltaSeconds, _frozen, new MenuArea(picture.Origin, (int)picture.Size.X, (int)picture.Size.Y));
    }

    public void Step() => Play.StepOnce();

    public void Apply(Renderer renderer) => Play.ApplyTransforms(renderer);

    public CameraPose View(CameraPose fly, double deltaSeconds) => Play.ViewPose(fly, deltaSeconds);

    public void Dispose()
    {
        Play.PrintSummary();
        Menu?.Dispose();
        // The editor's audio stays: it must not ask a world that is gone.
        Play.Presentation.Audio = null;
        Play.World.Dispose();
        _cells?.Reset();
        _stream?.Dispose();
    }
}
#endif
