using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>
/// The scene a replay was recorded in: repository-relative file and a hash of what the simulation reads from it. A replay
/// whose scene changed since may not reproduce; the host compares and says so.
/// </summary>
public readonly record struct ReplayScene(string Path, ulong Hash);

/// <summary>
/// A recorded run of one game: where it starts (the game's fresh world from a seed, alone or in a streamed world, or an
/// inline state snapshot) and the input of every tick, in the game's <see cref="IGame.Input"/> layout. Text form is documented in <c>docs/模拟状态与回放格式.md</c>; <see cref="ToText"/> and <see cref="Parse"/> round-trip byte-exactly.
/// </summary>
public sealed class Replay
{
    public const int Format = 1;

    /// <summary>
    /// Most ticks a replay may hold (18.5 hours at 60 ticks per second). The count sizes what <see cref="Parse"/> allocates,
    /// so a damaged file is refused instead of running out of memory.
    /// </summary>
    public const int MaxTicks = 4_000_000;
    public const string StartSeed = "seed";
    public const string StartInline = "inline";

    /// <summary>The game's fresh world from the seed with the <see cref="WorldStream"/> of <see cref="Scene"/>.</summary>
    public const string StartScene = "scene";

    private const string HeaderPrefix = "replay.";
    private const string StartPrefix = "start.";
    private const string InputPrefix = "input.";
    private const int MinTickDigits = 6;
    private const string Comment = "# ZEngine replay. Format: docs/模拟状态与回放格式.md\n";

    private readonly bool _isStreamed;

    private Replay(InputLayout layout, int tickRate, ulong seed, string? startState, ImmutableArray<InputFrame> inputs, ulong? endHash, ReplayScene? scene = null, bool isStreamed = false)
    {
        Layout = layout;
        Scene = scene;
        _isStreamed = scene != null && isStreamed;
        TickRate = tickRate;
        Seed = seed;
        StartState = startState;
        Inputs = inputs;
        EndHash = endHash;
    }

    /// <summary>Layout of every input frame.</summary>
    public InputLayout Layout { get; }

    public int TickRate { get; }

    public ulong Seed { get; }

    /// <summary>Canonical state text the replay starts from, or null to start from the game's fresh world built from <see cref="Seed"/>.</summary>
    public string? StartState { get; }

    /// <summary>The scene it was recorded in, or null (recorded without one, or by an older version).</summary>
    public ReplayScene? Scene { get; }

    /// <summary>True when it starts from a seed inside the streamed world of its scene (<see cref="StartScene"/>).</summary>
    public bool StartsInScene => StartState == null && _isStreamed;

    /// <summary>Input of each tick, in order; <c>Inputs[i]</c> drives the i-th step after the start.</summary>
    public ImmutableArray<InputFrame> Inputs { get; }

    /// <summary>
    /// Optional <see cref="World.ComputeHash"/> of the state after the last input, as recorded. Only valid on the build
    /// that recorded it; drop it from replays committed as tests (they assert semantics, not hashes).
    /// </summary>
    public ulong? EndHash { get; }

    /// <summary>Replay starting from <c>game.CreateWorld(seed, tickRate)</c>.</summary>
    public static Replay FromSeed(IGame game, ulong seed, int tickRate, IEnumerable<InputFrame> inputs, ulong? endHash = null)
    {
        FixedTimestep.ValidateTickRate(tickRate);
        return new Replay(game.Input, tickRate, seed, null, ValidateInputs(game.Input, inputs), endHash);
    }

    /// <summary>Replay starting from a state snapshot (<see cref="World.ExportState"/> text of one of <paramref name="game"/>'s worlds); seed and tick rate come from it.</summary>
    public static Replay FromState(IGame game, string state, IEnumerable<InputFrame> inputs, ulong? endHash = null)
    {
        using var world = game.ImportState(state);
        return new Replay(game.Input, world.TickRate, world.Seed, world.ExportState(), ValidateInputs(game.Input, inputs), endHash);
    }

    /// <summary>The same replay with the scene it was recorded in; a <c>.world</c> makes a replay from a seed start in it.</summary>
    public Replay InScene(ReplayScene scene) => InScene(scene, WorldFile.IsWorld(scene.Path));

    /// <summary>The same replay with the scene it was recorded in.</summary>
    /// <param name="isStreamed">The scene ran as a streamed world (a <c>.world</c>, or a <c>.scene</c> as a world of one region): a replay from a seed starts in it.</param>
    public Replay InScene(ReplayScene scene, bool isStreamed)
    {
        if (!isStreamed && WorldFile.IsWorld(scene.Path))
            throw new ArgumentException($"{scene.Path} is a world and always streams", nameof(isStreamed));
        return new Replay(Layout, TickRate, Seed, StartState, Inputs, EndHash, scene, isStreamed);
    }

    /// <summary>
    /// The world before the first input; <paramref name="game"/> must be the game the replay was recorded with. If it has a
    /// <see cref="WorldStream"/>, the host binds it before the first step.
    /// </summary>
    public World CreateStartWorld(IGame game)
    {
        if (!ReferenceEquals(game.Input, Layout))
            throw new ArgumentException($"the replay was recorded with another input layout than game '{game.Name}' has", nameof(game));
        if (StartState is not null)
            return game.ImportState(StartState);
        var world = game.CreateWorld(Seed, TickRate);
        if (StartsInScene)
            world.AddModule(new WorldStream(Scene!.Value.Path));
        return world;
    }

    /// <summary>Runs the whole replay headless and returns the final world; not for replays in a streamed world, which need a host.</summary>
    public World Run(IGame game)
    {
        var world = CreateStartWorld(game);
        foreach (var input in Inputs)
            world.Step(input);
        return world;
    }

    public string ToText()
    {
        var header = new ParamWriter();
        header.Set("format", Format);
        header.Set("seed", Seed);
        header.Set("tick_rate", TickRate);
        header.Set("ticks", Inputs.Length);
        if (StartState is not null)
            header.Set("start", StartInline);
        else
            header.Set("start", StartsInScene ? StartScene : StartSeed);
        if (Scene is { } scene)
        {
            header.Set("scene", scene.Path);
            header.SetHex("scene_hash", scene.Hash);
        }
        if (EndHash is { } endHash)
            header.SetHex("end_hash", endHash);

        var builder = new StringBuilder(Comment);
        header.AppendTo(builder, HeaderPrefix);
        if (StartState is not null)
        {
            // StartState is canonical state text already: copy its keys instead of rebuilding a world (and its collision).
            var start = new ParamWriter();
            ParamFile.TryParse(StartState, out var state, out _);
            foreach (var key in state.Keys)
            {
                state.TryGetString(key, out var value);
                start.Set(key, value);
            }
            builder.Append('\n');
            start.AppendTo(builder, StartPrefix);
        }
        var inputs = WriteInputs();
        if (inputs.Count > 0)
        {
            builder.Append('\n');
            inputs.AppendTo(builder, InputPrefix);
        }
        return builder.ToString();
    }

    /// <summary>Parses replay text of <paramref name="game"/>; throws <see cref="FormatException"/> naming the offending key or line.</summary>
    public static Replay Parse(IGame game, string text)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException("replay: " + error);
        foreach (var key in file.Keys)
        {
            if (!key.StartsWith(HeaderPrefix, StringComparison.Ordinal) && !key.StartsWith(StartPrefix, StringComparison.Ordinal) && !key.StartsWith(InputPrefix, StringComparison.Ordinal))
                throw new FormatException($"replay: unknown key '{key}'");
        }

        var header = new ParamReader(file, HeaderPrefix);
        var format = header.GetInt32("format");
        if (format != Format)
            throw new FormatException($"replay: format {format} is not supported (expected {Format})");
        var tickRate = header.GetInt32("tick_rate");
        if (tickRate < 1 || tickRate > FixedTimestep.MaxTickRate)
            throw new FormatException($"replay: tick_rate {tickRate} is out of range");
        var seed = header.GetUInt64("seed");
        var ticks = header.GetInt32("ticks");
        if (ticks < 0)
            throw new FormatException($"replay: ticks {ticks} is negative");
        if (ticks > MaxTicks)
            throw new FormatException($"replay: replay.ticks = {ticks} is above the limit of {MaxTicks}");
        var startMode = header.GetString("start");
        ulong? endHash = null;
        if (header.Has("end_hash"))
            endHash = header.GetUInt64("end_hash");
        ReplayScene? scene = null;
        if (header.Has("scene") || header.Has("scene_hash"))
            scene = new ReplayScene(header.GetString("scene"), header.GetUInt64("scene_hash"));
        header.EnsureAllRead();

        var startReader = new ParamReader(file, StartPrefix);
        string? startState = null;
        if (startMode == StartInline)
        {
            using var world = World.ReadState(startReader, game.Input, game.Modules);
            if (world.Seed != seed || world.TickRate != tickRate)
                throw new FormatException("replay: replay.seed / replay.tick_rate disagree with the inline start state");
            startState = world.ExportState();
        }
        else if (startMode != StartSeed && startMode != StartScene)
            throw new FormatException($"replay: replay.start must be '{StartSeed}', '{StartScene}' or '{StartInline}', got '{startMode}'");
        else if (startReader.Keys.Any())
            throw new FormatException("replay: start.* keys require replay.start = inline");
        else if (startMode == StartScene && scene == null)
            throw new FormatException($"replay: replay.start = {StartScene} needs a replay.scene to start in");
        else if (startMode == StartSeed && scene is { } named && WorldFile.IsWorld(named.Path))
            throw new FormatException($"replay: a replay.scene that is a {WorldFile.Extension} file goes with replay.start = {StartScene}");

        return new Replay(game.Input, tickRate, seed, startState, ReadInputs(game.Input, new ParamReader(file, InputPrefix), ticks), endHash, scene, startMode == StartScene || (scene is { } streamed && WorldFile.IsWorld(streamed.Path)));
    }

    // Only changes are written: an action appears at a tick when its value differs from the previous tick (tick 0
    // compares with neutral). Tick offsets are zero-padded to one width so ordinal key order is tick order.
    private ParamWriter WriteInputs()
    {
        var writer = new ParamWriter();
        var layout = Layout;
        var digits = Math.Max(MinTickDigits, (Inputs.Length - 1).ToString(CultureInfo.InvariantCulture).Length);
        var previous = InputFrame.Neutral(layout);
        for (var tick = 0; tick < Inputs.Length; tick++)
        {
            var frame = Inputs[tick];
            for (var i = 0; i < layout.Count; i++)
            {
                var slot = layout.SlotOf(i);
                var key = tick.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0') + "." + layout.Actions[i].Id;
                if (layout.Actions[i].Kind != InputKind.Axis2D)
                {
                    if (frame[slot] != previous[slot])
                        writer.Set(key, frame[slot]);
                }
                else if (frame[slot] != previous[slot] || frame[slot + 1] != previous[slot + 1])
                    writer.Set(key, string.Create(CultureInfo.InvariantCulture, $"{frame[slot]} {frame[slot + 1]}"));
            }
            previous = frame;
        }
        return writer;
    }

    private static ImmutableArray<InputFrame> ReadInputs(InputLayout layout, ParamReader reader, int ticks)
    {
        var changes = new List<(int Action, short X, short Y)>?[ticks];
        foreach (var key in reader.Keys)
        {
            var dot = key.IndexOf('.');
            if (dot <= 0 || !int.TryParse(key.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var tick))
                throw new FormatException($"replay: key '{InputPrefix}{key}' must be input.<tick>.<action>");
            if (tick >= ticks)
                throw new FormatException($"replay: key '{InputPrefix}{key}' is past replay.ticks = {ticks}");
            var id = key[(dot + 1)..];
            var action = layout.IndexOf(id);
            if (action < 0)
                throw new FormatException($"replay: key '{InputPrefix}{key}' names unknown input action '{id}'");
            var kind = layout.Actions[action].Kind;
            var (x, y) = ReadValue(reader, key, kind);
            if (!InputFrame.IsValidValue(kind, x) || !InputFrame.IsValidValue(kind, y))
                throw new FormatException($"replay: key '{InputPrefix}{key}' has invalid {kind} value {reader.GetString(key)}");
            var tickChanges = changes[tick] ??= [];
            if (tickChanges.Any(change => change.Action == action))
                throw new FormatException($"replay: tick {tick} sets '{id}' more than once");
            tickChanges.Add((action, x, y));
        }

        var frames = ImmutableArray.CreateBuilder<InputFrame>(ticks);
        var current = InputFrame.Neutral(layout);
        foreach (var tickChanges in changes)
        {
            foreach (var (action, x, y) in tickChanges ?? [])
            {
                var slot = layout.SlotOf(action);
                current = current.WithValue(slot, x);
                if (layout.Actions[action].Kind == InputKind.Axis2D)
                    current = current.WithValue(slot + 1, y);
            }
            frames.Add(current);
        }
        return frames.MoveToImmutable();
    }

    // A 2D axis is one line with both components ("24575 -300"), so the key still ends in the whole action id (D17 tools).
    private static (short X, short Y) ReadValue(ParamReader reader, string key, InputKind kind)
    {
        if (kind != InputKind.Axis2D)
            return (reader.GetInt16(key), 0);
        var parts = reader.GetString(key).Split(' ');
        if (parts.Length != 2 || !short.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) || !short.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y))
            throw new FormatException($"key '{InputPrefix}{key}' must be two 16-bit integers 'x y'");
        return (x, y);
    }

    private static ImmutableArray<InputFrame> ValidateInputs(InputLayout layout, IEnumerable<InputFrame> inputs)
    {
        var frames = inputs.ToImmutableArray();
        if (frames.Length > MaxTicks)
            throw new ArgumentException($"a replay holds at most {MaxTicks} ticks", nameof(inputs));
        if (frames.Any(frame => !ReferenceEquals(frame.Layout, layout)))
            throw new ArgumentException("every input frame must use the game's input layout", nameof(inputs));
        return frames;
    }
}
