using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>A feedback entry as written by <see cref="PlaySession.SaveFeedback"/>: its folder (full path) and contents.</summary>
public sealed record SavedFeedback(string Directory, FeedbackEntry Entry);

/// <summary>
/// Playing: runs the game's world (<see cref="IGame.CreateWorld"/>) in fixed ticks under the window loop, draws the game's
/// player position (<see cref="IGame.Player"/>) as a marker box and saves playtest feedback entries (D18: last 5 s replay,
/// screenshot, entry.feedback) on F9 or the toolbar button; the note typed in the feedback panel is written back with
/// <see cref="WriteNote"/>. With a creature scene of the game (Proto: lizard or creatures) the world is that
/// scene instead of the marker. Keyboard and gamepad reach the game through <see cref="PlayerInput"/> and
/// <see cref="IGame.SampleInput"/>; the camera follows the player (<see cref="OrbitCamera"/>, C toggles the free camera), and edits to the creature files and the game's other scene files hot reload into the running world (the
/// replay recorder restarts there so every clip runs with one set of params). While <see cref="Paused"/> (feedback panel
/// open) no tick runs and nothing is recorded, so the pause is not in the replay, and the input context is the menu's.
/// </summary>
public sealed class PlaySession
{
    private const int GitTimeoutMs = 5000;
    private const string EntryFileName = "entry.feedback";

    /// <summary>Changes (tracked or untracked) only in what the build compiles; docs and art do not affect replays.</summary>
    private const string DirtyCheckArguments = "status --porcelain -- src games testbed/ZTestbed Directory.*";

    private readonly RunOptions _options;
    private readonly string? _paramsPath;
    private readonly string? _root;
    private readonly int _tickRate;
    private readonly FrameStepper _stepper;
    private readonly PlayerInput _input;
    private readonly IGame _game;
    private readonly World _world;
    private readonly CreatureView? _creatures;
    private readonly StreamSession? _stream;
    private readonly ReplayScene? _scene;
    private readonly ParamWatcher[] _creatureWatchers = [];
    private readonly ParamWatcher[] _gameWatchers = [];
    private ReplayRecorder _recorder;
#if DEBUG
    // Every input since tick 0, for 重启并回放 (the feedback recorder only keeps the last seconds).
    private readonly List<InputFrame> _sessionInputs = [];
#endif
    private readonly OrbitCamera _orbit = new();
    private readonly string? _cameraPath;
    private readonly string? _look;
    private ParamWatcher? _cameraWatcher;
    private bool _follows = true;
    private bool _isOrbitStarted;
    // What the camera follows, at the last two ticks: the slot of the creature (0 for a player that is none, -1 for nobody) and its position.
    private int _followed = -1;
    private Vector3 _followedPrevious;
    private Vector3 _followedCurrent;
    private string _commit = "unknown";
    private bool _commitDirty = true;
    private Vector3 _previous;
    private Vector3 _current;

    /// <summary>Creates the world and adds the marker instance to <paramref name="scene"/>; call before the Renderer is built. Without a scene the host calls <see cref="AddTo"/>.</summary>
    /// <param name="source">The scene text the session plays, for the head of its replays (<see cref="SceneHost.Stamp"/>); null for a built-in scene.</param>
    /// <param name="text">The composed scene, for a game that builds its world from it without creatures (<see cref="IGame.BuildsWorldFrom"/>); <paramref name="worldFile"/> is its <c>.world</c> file.</param>
    public PlaySession(RunOptions options, Scene? scene, string? paramsPath, string? root, CreatureView? creatures, IGame game, ReplayScene? source, StreamSession? stream = null, ComposedScene? text = null, WorldFile? worldFile = null)
    {
        _options = options;
        _paramsPath = paramsPath;
        _root = root;
        _tickRate = FixedTimestep.DefaultTickRate;
        if (paramsPath != null)
            _tickRate = FixedTimestep.ReadTickRate(ParamFile.Load(paramsPath));
        _game = game;
        _input = new PlayerInput(game, root);
        _look = game.LookControl;
        // Fails here, by name, when the game names an action it did not declare.
        if (_look != null)
            _input.Actions.Axis2D(_look);
        if (root != null)
            _cameraPath = Path.Combine(root, game.AssetRoot, OrbitCameraParams.FileName);
        PollCameraParams();
        _creatures = creatures;
        _world = creatures?.CreateWorld(options.Seed, _tickRate) ?? CreateWorld(game, text, worldFile, options.Seed, _tickRate, root);
        ContentPaths.LoadRates(_world, root, game);
        if (paramsPath != null)
            (DayHour, IsDayHeld) = RenderSettings.ReadDay(ParamFile.Load(paramsPath));
        _stream = stream;
        Presentation = new Presentation(game, stream);
        stream?.Attach(_world, game);
        if (stream != null && creatures != null)
            creatures.Connect(_world);
        _scene = source;
        _recorder = new ReplayRecorder(_tickRate);
        _stepper = new FrameStepper(_tickRate);
        _previous = PlayerPosition();
        _current = _previous;
        TrackFollowed();
        ResolveGit();
        if (creatures != null)
        {
            _creatureWatchers = [.. creatures.PlanFiles.Select(path => new ParamWatcher(path, Console.Out))];
            _gameWatchers = [.. creatures.GameFiles.Select(file => new ParamWatcher(file.FullPath, Console.Out))];
            Console.WriteLine($"play: {game.Name}, seed {options.Seed}, {_tickRate} Hz; {game.InputMap ?? "no input map"} steers {(game.PlayerCreature(_world) is { } steered ? $"creature {steered}" : "nothing (no creature is the player)")} (camera-relative), the right mouse button or the look stick turns the camera, C toggles the free camera, F9 saves feedback");
            return;
        }
        if (scene != null)
            AddTo(scene);
        Console.WriteLine($"play: {game.Name}, seed {options.Seed}, {_tickRate} Hz; controls from {game.InputMap ?? "no input map"} (camera-relative), F9 saves feedback");
    }

    /// <summary>Adds what only the running game shows: the creatures, or the player's marker box.</summary>
    public void AddTo(Scene scene)
    {
        MarkerIndex = -1;
        if (_creatures != null)
        {
            _creatures.AddTo(scene);
            return;
        }
        if (_game.Player(_world) == null)
            return;
        var meshIndex = scene.Meshes.Count;
        scene.Meshes.Add(BuiltinScenes.Box("sim.marker", new Vector3(-0.25f, 0f, -0.25f), new Vector3(0.25f, 0.5f, 0.25f)));
        var material = scene.Materials[scene.DefaultMaterialIndex()] with { Name = "sim.marker", Emissive = true, CastsShadows = false };
        var materialIndex = scene.Materials.Count;
        scene.Materials.Add(material);
        MarkerIndex = scene.Instances.Count;
        scene.Instances.Add(new MeshInstance(meshIndex, Matrix4x4.CreateTranslation(_current), new Vector4(1f, 0.45f, 0.1f, 1f), materialIndex));
    }

    /// <summary>Scene instance index of the marker box; -1 in creature mode and for a game without a player.</summary>
    public int MarkerIndex { get; private set; } = -1;

    /// <summary>The mapped actions; the host reads the menu actions here.</summary>
    public PlayerInput PlayerInput => _input;

    /// <summary>
    /// While true the simulation stands still (frames run no tick and their time is dropped) and the gameplay input context
    /// is closed (feedback panel open).
    /// </summary>
    public bool Paused
    {
        get => _stepper.Paused;
        set
        {
            _stepper.Paused = value;
            _input.Actions.Context = value ? InputContext.Menu : InputContext.Gameplay;
        }
    }

    public long Tick => _world.Tick;

    /// <summary>The game this session plays (replays of the session are parsed against it).</summary>
    public IGame Game => _game;

    /// <summary>Marker placement interpolated between the last two ticks.</summary>
    public Matrix4x4 MarkerTransform => Matrix4x4.CreateTranslation(Vector3.Lerp(_previous, _current, (float)_stepper.Alpha));

    public bool FeedbackRequested(Input input) => input.WasPressed(Key.F9);

    /// <summary>Moves the marker box or the creatures' bone boxes to the interpolated state, and tells a new picture what the game shows (<see cref="Presentation"/>).</summary>
    public void ApplyTransforms(Renderer renderer)
    {
        Presentation.Frame(_world, (float)_stepper.Alpha, renderer);
        if (_creatures != null)
        {
            _creatures.Apply(renderer, _world, (float)_stepper.Alpha);
            return;
        }
        if (MarkerIndex >= 0)
            renderer.SetInstanceTransform(MarkerIndex, MarkerTransform);
    }

    /// <summary>
    /// The camera to render with: the third-person camera (<see cref="OrbitCamera"/>) while there is a player to follow (the
    /// player's creature, or the player of a streamed world), else <paramref name="fly"/>; C switches between the two. It
    /// holds still while paused.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public CameraPose ViewPose(CameraPose fly, double deltaSeconds)
    {
        if (!IsFollowing)
            return fly;
        StartOrbit(fly);
        var target = Vector3.Lerp(_followedPrevious, _followedCurrent, (float)_stepper.Alpha);
        return _orbit.Follow(target, Paused ? 0f : (float)deltaSeconds, Solids());
    }

    /// <summary>The third-person camera is the one shown: it is switched on (C) and there is a player to follow.</summary>
    public bool IsFollowing => _follows && _followed >= 0;

    // Behind the creature, or along the free camera for a player that has no heading.
    private void StartOrbit(CameraPose fly)
    {
        if (_isOrbitStarted)
            return;
        _isOrbitStarted = true;
        var yaw = fly.Yaw;
        if (_creatures != null && _world.Get<CreatureField>() is { } field && field.Creatures[_followed] is { } creature)
            yaw = OrbitCamera.YawAlong(creature.Frame.Forward);
        _orbit.Reset(yaw);
    }

    // What the camera must not pass through: the terrain of a scene, or the solids of a streamed world.
    private ISurfaceQuery? Solids()
    {
        if (_world.Get<CreatureField>() is { } field)
            return field.Surface;
        return _world.Get<WorldStream>();
    }

    // Call when the world has changed (a tick): where the followed one was and is. A new one is followed from where it is.
    private void TrackFollowed()
    {
        var before = _followed;
        _followedPrevious = _followedCurrent;
        _followed = -1;
        if (_creatures != null)
        {
            if (_game.PlayerCreature(_world) is not { } player)
                return;
            _followed = player.Index;
            _followedCurrent = _world.Get<CreatureField>()!.PositionOf(player.Index);
        }
        else if (_stream != null && _game.Player(_world) is { } point)
        {
            _followed = 0;
            _followedCurrent = point;
        }
        if (_followed == before || _followed < 0)
            return;
        _followedPrevious = _followedCurrent;
        _orbit.Jump();
    }

    // The game's camera.params: picked up when it appears and whenever it changes; a broken edit keeps the previous numbers.
    private void PollCameraParams()
    {
        if (_cameraPath == null)
            return;
        if (_cameraWatcher == null)
        {
            if (!File.Exists(_cameraPath))
                return;
            _cameraWatcher = new ParamWatcher(_cameraPath, Console.Out);
        }
        else if (!_cameraWatcher.Poll())
            return;
        try
        {
            _orbit.Params = OrbitCameraParams.Read(_cameraWatcher.Current, _cameraPath);
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"camera params error: {e.Message} (keeping the previous values)");
        }
    }

    /// <summary>
    /// The developer's rain (天气 panel), sent as the weather.rain input every tick: null leaves the rain to the game
    /// (<see cref="GameRain"/>), a value overrides it (0 = no rain). A game's exe never sets it.
    /// </summary>
    public float? RainOverride { get; set; }

    /// <summary>The rain the game asks for now (its <see cref="IWeatherDriver"/>), or null when the game does not decide the rain.</summary>
    public float? GameRain => _world.Get<IWeatherDriver>()?.RainTarget(_world);

    /// <summary>The simulation's weather as plain numbers for the renderer.</summary>
    public RainState Weather
    {
        get
        {
            var weather = _world.Get<WeatherField>()?.Weather ?? default;
            return new(weather.Rain, weather.Surface, weather.Puddle, weather.DrySecondsElapsed);
        }
    }

    /// <summary>Hour the clock is set to with the next tick (天气 panel, and day.hour of the parameters at the start), then null; sent as the day.hour input.</summary>
    public float? DayHour { get; set; }

    /// <summary>The clock stands still (天气 panel; at the start day.flow = 0 of the parameters), sent as the day.hold input every tick.</summary>
    public bool IsDayHeld { get; set; }

    /// <summary>The simulation's clock, or null when the game's worlds have none.</summary>
    public DayField? Day => _world.Get<DayField>();

    /// <summary>Whether the game's worlds carry weather (the 天气 panel then drives the simulation; otherwise a local preview).</summary>
    public bool HasWeather => _world.Get<WeatherField>() != null;

    /// <summary>
    /// What the game shows and sounds of its world (<see cref="IGame.Present"/>), asked after every tick <see cref="Update"/>
    /// runs. The host connects the audio to it. Ticks fast-forwarded by --resume are not heard.
    /// </summary>
    public Presentation Presentation { get; }

    public World World => _world;

    /// <summary>Samples this frame's input once and runs the ticks the elapsed time covers.</summary>
    public void Update(Input input, CameraPose camera, double deltaSeconds)
    {
        PollCameraParams();
        _input.Update(input, deltaSeconds);
        // Movement is relative to the camera the player sees.
        _input.ViewYaw = camera.Yaw;
        if (IsFollowing)
        {
            StartOrbit(camera);
            if (!Paused)
                _orbit.Turn(new Vector2(input.MouseDeltaX, input.MouseDeltaY) * _input.Actions.MouseGain, _look == null ? Vector2.Zero : _input.Actions.Axis2D(_look), (float)deltaSeconds);
            _input.ViewYaw = _orbit.Yaw;
        }
        var frame = SampleFrame();
        if (input.WasPressed(Key.C))
            _follows = !_follows;
        for (var plan = 0; plan < _creatureWatchers.Length; plan++)
        {
            if (_creatureWatchers[plan].Poll() && _creatures!.Reload(plan, _creatureWatchers[plan].Current, _world))
                Reloaded();
        }
        for (var i = 0; i < _gameWatchers.Length; i++)
        {
            var file = _creatures!.GameFiles[i];
            if (_gameWatchers[i].Poll() && _creatures.ReloadGameFile(file.Path, file.FullPath, _gameWatchers[i].Current, _world))
                Reloaded();
        }
        var ticks = _stepper.Advance(deltaSeconds);
        for (var i = 0; i < ticks; i++)
            RunTick(frame);
        if (ticks > 0)
            _input.Actions.ClearTaps();
    }

    // Hot reload changed the world: clips start again so each runs with one set of params, and the picture is told anew.
    private void Reloaded()
    {
        _recorder = new ReplayRecorder(_tickRate);
        Presentation.Invalidate();
    }

    /// <summary>One tick by hand while <see cref="Paused"/>, without player input.</summary>
    public void StepOnce() => RunTick(SampleFrame());

    // The input of a tick: the game's sample of the mapped actions plus the 天气 panel's clock and, while the developer overrides
    // the rain, the held weather.rain axis, so it is recorded in the replay (docs/雨淋潮湿.md) and a tick stepped by hand rains
    // like the ones before it. Without an override the frame is the game's.
    private InputFrame SampleFrame()
    {
        var frame = DayActions.Set(_game.SampleInput(_input), DayHour, IsDayHeld);
        if (RainOverride is not { } rain || frame.Layout.IndexOf(WeatherActions.Rain) < 0)
            return frame;
        return frame.WithAxis(WeatherActions.Rain, WeatherField.OverrideAxis(rain));
    }

    private void RunTick(InputFrame frame)
    {
        _previous = _current;
#if DEBUG
        _sessionInputs.Add(frame);
#endif
        _recorder.Step(_world, frame);
        DayHour = null;
        _creatures?.AfterTick(_world);
        Presentation.AfterTick(_world);
        _current = PlayerPosition();
        TrackFollowed();
    }

#if DEBUG
    /// <summary>
    /// 重启并回放: writes every input since tick 0 as a seed replay to <paramref name="path"/> (no end hash: the
    /// restarted build may simulate differently, which is the point). Returns the tick it ends at.
    /// </summary>
    public long ExportResume(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, InScene(Replay.FromSeed(_game, _options.Seed, _tickRate, _sessionInputs)).ToText());
        return _world.Tick;
    }

    /// <summary>--resume: steps the fresh world through <paramref name="replay"/> (same seed and tick rate) without rendering.</summary>
    public void FastForward(Replay replay)
    {
        if (replay.StartState != null || replay.Seed != _options.Seed || replay.TickRate != _tickRate)
            throw new FormatException($"resume replay does not match this run (seed {replay.Seed} vs {_options.Seed}, {replay.TickRate} Hz vs {_tickRate} Hz, start state {(replay.StartState == null ? "none" : "inline")})");
        foreach (var input in replay.Inputs)
        {
            _sessionInputs.Add(input);
            _recorder.Step(_world, input);
            _creatures?.AfterTick(_world);
        }
        // Nothing of the skipped ticks is heard; the picture is told how things are now.
        Presentation.Invalidate();
        // The replay set the clock already.
        DayHour = null;
        _current = PlayerPosition();
        _previous = _current;
        TrackFollowed();
        _followedPrevious = _followedCurrent;
    }
#endif

    /// <summary>Writes a feedback entry folder under <paramref name="outDir"/>/feedback; null when no tick has run yet.</summary>
    public SavedFeedback? SaveFeedback(string outDir, CameraPose camera, Readback? readback)
    {
        if (_recorder.RecordedTicks == 0)
        {
            Console.WriteLine("feedback: no tick recorded yet; nothing saved");
            return null;
        }
        var started = Stopwatch.GetTimestamp();
        var replay = InScene(_recorder.Export(_world, _game));
        var now = DateTime.Now;
        var baseName = $"{now:yyyyMMdd-HHmmss}-t{_world.Tick}";
        var directory = Path.Combine(outDir, "feedback", baseName);
        for (var suffix = 2; Directory.Exists(directory); suffix++)
            directory = Path.Combine(outDir, "feedback", $"{baseName}-{suffix}");
        Directory.CreateDirectory(directory);

        File.WriteAllText(Path.Combine(directory, "clip.replay"), replay.ToText());
        var entry = new FeedbackEntry
        {
            Created = now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            Commit = _commit,
            CommitDirty = _commitDirty,
            Note = FeedbackEntry.NoteUnfilled,
            Replay = "clip.replay",
            Screenshot = WriteScreenshot(directory, readback),
            Scene = SceneReference(),
            Params = _paramsPath == null ? FeedbackEntry.None : RepoRelative(_paramsPath),
            Camera = FormatCamera(camera),
            Tick = _world.Tick,
            ClipStartTick = _world.Tick - replay.Inputs.Length,
            ClipTicks = replay.Inputs.Length,
            PlayerPosition = PlayerPosition(),
        };
        File.WriteAllText(Path.Combine(directory, EntryFileName), entry.ToText());
        Console.WriteLine($"feedback: {directory} ({entry.ClipTicks} ticks from tick {entry.ClipStartTick}, saved in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)");
        return new SavedFeedback(directory, entry);
    }

    /// <summary>
    /// Writes the note typed in the feedback panel into the <c>feedback.note</c> line of the entry in
    /// <paramref name="directory"/>; the other lines stay as they are. Returns null, or the error to show.
    /// </summary>
    public static string? WriteNote(string directory, string typed)
    {
        var note = FeedbackEntry.CleanNote(typed);
        if (note == null)
            return null;
        var path = Path.Combine(directory, EntryFileName);
        try
        {
            File.WriteAllText(path, FeedbackEntry.WithNote(File.ReadAllText(path), note));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine($"error: feedback note not written: {path}: {e.Message}");
            return e.Message;
        }
        Console.WriteLine($"feedback: note written to {path}");
        return null;
    }

    /// <summary>The game's player position; the origin for a game without one.</summary>
    private Vector3 PlayerPosition() => _game.Player(_world) ?? Vector3.Zero;

    public void PrintSummary()
    {
        Console.WriteLine($"play: {_world.Tick} tick(s), {_stepper.DroppedTicks} dropped by the per-frame cap; {_game.Describe(_world)}");
        if (_stream != null)
            Console.WriteLine(_stream.Summary());
    }

    // Without creatures: the world of the scene when the game makes something of it, else the game's plain world.
    private static World CreateWorld(IGame game, ComposedScene? text, WorldFile? worldFile, ulong seed, int tickRate, string? root)
    {
        if (text == null || !game.BuildsWorldFrom(text))
            return game.CreateWorld(seed, tickRate);
        return game.CreateSceneWorld(text, worldFile, seed, tickRate, path => ParamFile.Load(ContentPaths.Resolve(path, root) ?? throw new FileNotFoundException($"scene file not found: {path}")));
    }

    private Replay InScene(Replay replay) => _scene is { } scene ? replay.InScene(scene, _stream != null) : replay;

    private static string WriteScreenshot(string directory, Readback? readback)
    {
        const string name = "screenshot.png";
        if (readback == null)
        {
            Console.Error.WriteLine("warning: no frame was read back (surface cannot read back, or nothing was rendered); feedback saved without screenshot");
            return FeedbackEntry.None;
        }
        PngWriter.Write(Path.Combine(directory, name), readback.Width, readback.Height, readback.Pixels);
        return name;
    }

    private static string FormatCamera(CameraPose camera)
    {
        float[] numbers = [camera.Position.X, camera.Position.Y, camera.Position.Z, camera.Yaw * MathUtil.RadToDeg, camera.Pitch * MathUtil.RadToDeg];
        return string.Join(',', numbers.Select(number => number.ToString("0.###", CultureInfo.InvariantCulture)));
    }

    /// <summary>Built-in scene names as-is; files relative to the repository root when they are under it.</summary>
    private string SceneReference()
    {
        if (BuiltinScenes.Names.Contains(_options.Scene))
            return _options.Scene;
        var path = ContentPaths.Resolve(_options.Scene, _root);
        if (path == null)
            return _options.Scene;
        return RepoRelative(path);
    }

    private string RepoRelative(string path) => ContentPaths.Reference(path, _root);

    private void ResolveGit()
    {
        if (_root == null)
        {
            Console.WriteLine("play: content root not located; feedback commit will be 'unknown'");
            return;
        }
        if (!TryGit("rev-parse HEAD", out var head, out var error))
        {
            Console.WriteLine($"play: git unavailable ({error}); feedback commit will be 'unknown'");
            return;
        }
        _commit = head.Trim();
        if (!TryGit(DirtyCheckArguments, out var status, out error))
        {
            Console.WriteLine($"play: git status failed ({error}); feedback marks the commit as dirty");
            return;
        }
        _commitDirty = status.Trim().Length > 0;
    }

    /// <summary>Runs git in the repository root; <paramref name="error"/> is the first stderr line (or the failure) when it returns false.</summary>
    private bool TryGit(string arguments, out string output, out string error)
    {
        output = "";
        error = "";
        var info = new ProcessStartInfo("git", arguments) { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        try
        {
            using var process = Process.Start(info);
            if (process == null)
            {
                error = "could not start git";
                return false;
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(GitTimeoutMs))
            {
                process.Kill(true);
                error = $"git {arguments} timed out";
                return false;
            }
            output = stdout.Result;
            error = stderr.Result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? $"exit code {process.ExitCode}";
            return process.ExitCode == 0;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            error = e.Message;
            return false;
        }
    }
}
