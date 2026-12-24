using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// How creatures of one body plan behave in the prototype game: the autopilot's goal radius and margin, and what a
/// chaser sees and guesses (S8). Read strictly from a behavior file (<c>games/Proto/assets/behaviors/*.params</c>):
/// <c>behavior.body</c> names the body plan it belongs to by the plan's <c>creature.name</c>, then <c>behavior.ai.*</c> and
/// <c>behavior.track.*</c>. Copied into the state under <c>proto.behavior.&lt;i&gt;.</c> (plan i), so a replay keeps the values
/// it was recorded with.
/// </summary>
[State]
public sealed partial record Behavior
{
    public const string FilePrefix = "behavior.";
    public const int MaxGhosts = 64;

    /// <summary>The autopilot's goal counts as reached within this distance of the leading chunk, meters; also the arrival radius of a navigating chaser.</summary>
    [StateField("ai.goal_radius")]
    public float GoalRadius { get; init; }

    /// <summary>Random goals stay this far inside the terrain edge, meters.</summary>
    [StateField("ai.goal_margin")]
    public float GoalMargin { get; init; }

    /// <summary>How far it sees, meters; its eye is <see cref="EyeHeight"/> above its head chunk along the body's up.</summary>
    [StateField("track.sight_range")]
    public float SightRange { get; init; }

    [StateField("track.eye_height")]
    public float EyeHeight { get; init; }

    /// <summary>Most hypotheses ("ghosts") kept about an unseen target.</summary>
    [StateField("track.ghost_count")]
    public int GhostCount { get; init; }

    /// <summary>Ticks between spreading steps of the ghosts (how fast it believes the target moves along the graph).</summary>
    [StateField("track.spread_ticks")]
    public int GhostSpreadTicks { get; init; }

    /// <summary>Ticks a node stays cleared after the creature saw it empty.</summary>
    [StateField("track.clear_ticks")]
    public int GhostClearTicks { get; init; }

    /// <summary>Reads a behavior file; <c>behavior.body</c> must equal <paramref name="body"/> (the plan's name). Missing, malformed, out-of-range or unknown keys throw.</summary>
    public static Behavior FromFile(ParamFile file, string body)
    {
        var reader = new ParamReader(file, FilePrefix);
        var named = reader.GetString("body");
        if (named != body)
            throw new FormatException($"key '{FilePrefix}body' is '{named}' but the plan it is listed for is '{body}'");
        var behavior = ReadState(reader, "");
        reader.EnsureAllRead();
        return behavior;
    }

    /// <summary>The body a behavior file belongs to (<c>behavior.body</c>), or null when the file is not a behavior file.</summary>
    public static string? BodyOf(ParamFile file) => file.TryGetString(FilePrefix + "body", out var body) ? body : null;

    // A behavior file and the state hold the same keys: both are read by the generated ReadState and checked here.
    partial void OnStateRead(ParamReader reader, string prefix) => Validate(reader.Prefix + prefix);

    /// <summary>Throws if a value is out of range (the readers call it; so does code that builds behaviors).</summary>
    public void Validate(string prefix)
    {
        if (!(GoalRadius > 0f && GoalMargin >= 0f))
            throw new FormatException($"{prefix}ai: goal_margin must not be negative; goal_radius positive");
        if (SightRange is not (>= 0f and <= 10000f) || EyeHeight is not (>= 0f and <= 100f) || GhostCount is < 0 or > MaxGhosts || GhostSpreadTicks is < 1 or > 100000 || GhostClearTicks is < 0 or > 1000000)
            throw new FormatException($"{prefix}track: sight_range 0..10000, eye_height 0..100, ghost_count 0..{MaxGhosts}, spread_ticks 1..100000, clear_ticks 0..1000000");
    }
}
