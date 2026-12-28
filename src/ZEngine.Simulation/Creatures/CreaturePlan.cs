using System.Collections.Immutable;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>One body chunk of a plan: collision radius, ride height above the surface, propulsion share, and (for every chunk but the first) the rest distance to the chunk before it.</summary>
public readonly record struct ChunkDef(float Radius, float RideHeight, float Pull, float Link);

/// <summary>How a distance constraint acts: both ways, only pushing apart (a minimum distance), or only pulling together (a maximum distance).</summary>
public enum ConstraintKind
{
    Normal,
    Push,
    Pull,
}

/// <summary>Extra distance constraint between two chunks (the links between consecutive chunks are implied by <see cref="ChunkDef.Link"/>).</summary>
public readonly record struct ConstraintDef(int A, int B, ConstraintKind Kind, float Length);

/// <summary>
/// A left/right pair of limbs mounted on one chunk: shoulder offset along the body and out to the side, stance width
/// (how far out the feet aim), segment lengths (coxa 0 = two-bone leg) and gait phase offset (0..1, a limb with a larger
/// phase lifts earlier, as if it were that fraction of a step trigger further behind).
/// </summary>
public readonly record struct LimbPairDef(int Chunk, float Offset, float Width, float Stance, float Coxa, float Upper, float Lower, float Phase)
{
    public float Length => Coxa + Upper + Lower;
}

/// <summary>Which limbs must be planted before a limb may lift: lateral partner and same-side neighbors, only the lateral partner, or none.</summary>
public enum GaitRule
{
    Neighbors,
    Lateral,
    Free,
}

/// <summary>
/// Body plan of a creature: everything that changes the simulation, read from a creature file under <c>creature.</c>
/// (presentation keys under <c>creature.anim.</c> are read by ZEngine.Animation) and copied into the state export under
/// <c>plan.&lt;i&gt;.</c>, so a replay keeps the values it was recorded with. Four legs, six legs or none are the same code
/// with different plans: N chunks with a constraint table, M limb pairs, one gait rule. Units: meters, seconds, radians.
/// What a creature decides (goals, sight) is not here: that belongs to the game driving it.
/// </summary>
public sealed record CreaturePlan
{
    public const string FilePrefix = "creature.";
    public const int MaxChunks = 32;
    public const int MaxLimbPairs = 8;
    public const int MaxConstraints = 64;

    public string Name { get; init; } = "";

    public ImmutableArray<ChunkDef> Chunks { get; init; } = [];

    public ImmutableArray<ConstraintDef> Constraints { get; init; } = [];

    public ImmutableArray<LimbPairDef> LimbPairs { get; init; } = [];

    /// <summary>Chunk whose direction from chunk 0 (reversed) defines the body's forward axis.</summary>
    public int FrameBack { get; init; }

    // body
    public float Elasticity { get; init; }

    /// <summary>Fraction of each constraint correction also written into velocity (Rain World writes all of it).</summary>
    public float ConstraintVelocity { get; init; }
    public float RideStiffness { get; init; }
    public float RideDamping { get; init; }
    public float Drag { get; init; }
    public float Gravity { get; init; }

    /// <summary>Rate (1/s) at which the body's up vector follows the surface under it.</summary>
    public float SurfaceFollow { get; init; }

    // move
    public float Speed { get; init; }
    public float Acceleration { get; init; }

    /// <summary>Fraction of propulsion left with no foot planted (scales up to 1 with every foot down; limbless plans always get 1).</summary>
    public float MinGrip { get; init; }

    /// <summary>Ticks of continuous support before gravity is switched off (Rain World's regain-footing counter).</summary>
    public int RegainTicks { get; init; }

    /// <summary>Peak yaw (radians) of the leader's side-to-side weave; 0 walks straight (a legless body's slither).</summary>
    public float UndulationAmplitude { get; init; }

    /// <summary>Distance traveled per weave cycle, meters.</summary>
    public float UndulationWavelength { get; init; }

    // gait
    public GaitRule Gait { get; init; }
    public float StepAhead { get; init; }
    public float StepTrigger { get; init; }
    public float FootSpeed { get; init; }

    /// <summary>A planted foot farther than this fraction of the leg length from its shoulder is released at once.</summary>
    public float ReachLimit { get; init; }
    public float ProbeHeight { get; init; }
    public float ProbeDepth { get; init; }

    // nav (S8): what the creature may walk on and what it costs, per surface class and per link kind
    /// <summary>Radius of the ball the body needs to pass, meters: it takes no way through a gap narrower or lower than twice this.</summary>
    public float NavRadius { get; init; }

    /// <summary>Navigation grid it finds its way on: <see cref="Simulation.NavGrid.MainName"/>, or the name of one of the scene's <c>navigation_grid</c> components.</summary>
    public string NavGrid { get; init; } = Simulation.NavGrid.MainName;

    /// <summary>Highest fall it takes as a drop link, meters.</summary>
    public float NavMaxDrop { get; init; }

    /// <summary>How far along its path the creature steers, meters.</summary>
    public float NavLookahead { get; init; }

    /// <summary>It only accepts goals it can also come back from (to where it started).</summary>
    public bool NavRequireReturn { get; init; }

    /// <summary>Per <see cref="SurfaceClass"/> (ground, wall, ceiling): cost per meter traveled on it.</summary>
    public ImmutableArray<float> NavSurfaceCost { get; init; } = [1f, 1f, 1f];

    public ImmutableArray<NavUse> NavSurfaceUse { get; init; } = [NavUse.Allowed, NavUse.Allowed, NavUse.Allowed];

    /// <summary>Per <see cref="LinkKind"/> after <see cref="LinkKind.Surface"/> (concave, convex, drop): meters of travel one such link is worth.</summary>
    public ImmutableArray<float> NavLinkCost { get; init; } = [0f, 0f, 0f];

    public ImmutableArray<NavUse> NavLinkUse { get; init; } = [NavUse.Allowed, NavUse.Allowed, NavUse.Allowed];

    public int LimbCount => LimbPairs.Length * 2;

    public static int PairOf(int limb) => limb >> 1;

    /// <summary>+1 for left limbs (even indices), -1 for right limbs.</summary>
    public static float Side(int limb) => (limb & 1) == 0 ? 1f : -1f;

    private sealed record Field(string Key, Func<CreaturePlan, float> Get, Func<CreaturePlan, float, CreaturePlan> Set, bool Integer = false);

    // One table drives file reading, state writing and state reading of the scalar keys, so the three cannot drift apart.
    private static readonly Field[] _fields =
    [
        new("body.frame_back", p => p.FrameBack, (p, v) => p with { FrameBack = (int)v }, true),
        new("body.elasticity", p => p.Elasticity, (p, v) => p with { Elasticity = v }),
        new("body.constraint_velocity", p => p.ConstraintVelocity, (p, v) => p with { ConstraintVelocity = v }),
        new("body.ride_stiffness", p => p.RideStiffness, (p, v) => p with { RideStiffness = v }),
        new("body.ride_damping", p => p.RideDamping, (p, v) => p with { RideDamping = v }),
        new("body.drag", p => p.Drag, (p, v) => p with { Drag = v }),
        new("body.gravity", p => p.Gravity, (p, v) => p with { Gravity = v }),
        new("body.surface_follow", p => p.SurfaceFollow, (p, v) => p with { SurfaceFollow = v }),
        new("move.speed", p => p.Speed, (p, v) => p with { Speed = v }),
        new("move.acceleration", p => p.Acceleration, (p, v) => p with { Acceleration = v }),
        new("move.min_grip", p => p.MinGrip, (p, v) => p with { MinGrip = v }),
        new("move.regain_ticks", p => p.RegainTicks, (p, v) => p with { RegainTicks = (int)v }, true),
        new("move.undulation_amplitude", p => p.UndulationAmplitude, (p, v) => p with { UndulationAmplitude = v }),
        new("move.undulation_wavelength", p => p.UndulationWavelength, (p, v) => p with { UndulationWavelength = v }),
        new("gait.step_ahead", p => p.StepAhead, (p, v) => p with { StepAhead = v }),
        new("gait.step_trigger", p => p.StepTrigger, (p, v) => p with { StepTrigger = v }),
        new("gait.foot_speed", p => p.FootSpeed, (p, v) => p with { FootSpeed = v }),
        new("gait.reach_limit", p => p.ReachLimit, (p, v) => p with { ReachLimit = v }),
        new("gait.probe_height", p => p.ProbeHeight, (p, v) => p with { ProbeHeight = v }),
        new("gait.probe_depth", p => p.ProbeDepth, (p, v) => p with { ProbeDepth = v }),
        new("nav.radius", p => p.NavRadius, (p, v) => p with { NavRadius = v }),
        new("nav.max_drop", p => p.NavMaxDrop, (p, v) => p with { NavMaxDrop = v }),
        new("nav.lookahead", p => p.NavLookahead, (p, v) => p with { NavLookahead = v }),
        new("nav.require_return", p => p.NavRequireReturn ? 1 : 0, (p, v) => p with { NavRequireReturn = v != 0f }, true),
        new("nav.surface.ground.cost", p => p.NavSurfaceCost[0], (p, v) => p with { NavSurfaceCost = p.NavSurfaceCost.SetItem(0, v) }),
        new("nav.surface.wall.cost", p => p.NavSurfaceCost[1], (p, v) => p with { NavSurfaceCost = p.NavSurfaceCost.SetItem(1, v) }),
        new("nav.surface.ceiling.cost", p => p.NavSurfaceCost[2], (p, v) => p with { NavSurfaceCost = p.NavSurfaceCost.SetItem(2, v) }),
        new("nav.link.concave.cost", p => p.NavLinkCost[0], (p, v) => p with { NavLinkCost = p.NavLinkCost.SetItem(0, v) }),
        new("nav.link.convex.cost", p => p.NavLinkCost[1], (p, v) => p with { NavLinkCost = p.NavLinkCost.SetItem(1, v) }),
        new("nav.link.drop.cost", p => p.NavLinkCost[2], (p, v) => p with { NavLinkCost = p.NavLinkCost.SetItem(2, v) }),
    ];

    // The "use" keys of the nav terms, in the order of NavSurfaceUse followed by NavLinkUse.
    private static readonly string[] _useKeys = ["nav.surface.ground.use", "nav.surface.wall.use", "nav.surface.ceiling.use", "nav.link.concave.use", "nav.link.convex.use", "nav.link.drop.use"];

    /// <summary>Reads every gameplay key under <c>creature.</c>; missing, malformed or out-of-range keys throw. <c>creature.anim.*</c> is left to the rig.</summary>
    public static CreaturePlan FromFile(ParamFile file)
    {
        // Unknown gameplay keys throw (a leftover limb.pair.2.* after lowering limb.pair_count, say); creature.anim.*
        // is checked by the rig, so it is marked read here.
        var reader = new ParamReader(file, FilePrefix);
        var plan = Read(reader, "");
        foreach (var key in reader.Keys.Where(key => key.StartsWith("anim.", StringComparison.Ordinal)).ToArray())
            reader.GetString(key);
        reader.EnsureAllRead();
        return plan;
    }

    /// <summary>Smallest <c>move.undulation_wavelength</c>, metres: keeps the weave phase advance under 2π per tick at any sane speed.</summary>
    public const float MinUndulationWavelength = 0.05f;

    /// <summary>Reads the plan under <paramref name="prefix"/> (relative to the reader's prefix).</summary>
    public static CreaturePlan Read(ParamReader reader, string prefix)
    {
        var name = reader.GetString(prefix + "name");
        if (!IsValidName(name))
            throw new FormatException($"key '{reader.Prefix}{prefix}name' must be 1..32 letters, digits, '_' or '-'");
        var plan = new CreaturePlan { Name = name };
        foreach (var field in _fields)
        {
            var key = prefix + field.Key;
            var value = field.Integer ? reader.GetInt32(key) : TerrainDesc.ReadFinite(reader, key);
            plan = field.Set(plan, value);
        }
        var chunkCount = ReadCount(reader, prefix + "body.chunk_count", 1, MaxChunks);
        var chunks = ImmutableArray.CreateBuilder<ChunkDef>(chunkCount);
        for (var i = 0; i < chunkCount; i++)
        {
            var key = $"{prefix}body.chunk.{i}.";
            var link = i == 0 ? 0f : TerrainDesc.ReadFinite(reader, key + "link");
            chunks.Add(new ChunkDef(TerrainDesc.ReadFinite(reader, key + "radius"), TerrainDesc.ReadFinite(reader, key + "ride_height"), TerrainDesc.ReadFinite(reader, key + "pull"), link));
        }
        var constraintCount = ReadCount(reader, prefix + "body.constraint_count", 0, MaxConstraints);
        var constraints = ImmutableArray.CreateBuilder<ConstraintDef>(constraintCount);
        for (var i = 0; i < constraintCount; i++)
        {
            var key = $"{prefix}body.constraint.{i}.";
            var kind = reader.GetString(key + "kind") switch
            {
                "normal" => ConstraintKind.Normal,
                "push" => ConstraintKind.Push,
                "pull" => ConstraintKind.Pull,
                _ => throw new FormatException($"key '{reader.Prefix}{key}kind' must be normal, push or pull"),
            };
            constraints.Add(new ConstraintDef(reader.GetInt32(key + "a"), reader.GetInt32(key + "b"), kind, TerrainDesc.ReadFinite(reader, key + "length")));
        }
        var pairCount = ReadCount(reader, prefix + "limb.pair_count", 0, MaxLimbPairs);
        var pairs = ImmutableArray.CreateBuilder<LimbPairDef>(pairCount);
        for (var i = 0; i < pairCount; i++)
        {
            var key = $"{prefix}limb.pair.{i}.";
            pairs.Add(new LimbPairDef(reader.GetInt32(key + "chunk"), Finite(key + "offset"), Finite(key + "width"), Finite(key + "stance"), Finite(key + "coxa"), Finite(key + "upper"), Finite(key + "lower"), Finite(key + "phase")));
        }
        var gait = reader.GetString(prefix + "gait.rule") switch
        {
            "neighbors" => GaitRule.Neighbors,
            "lateral" => GaitRule.Lateral,
            "free" => GaitRule.Free,
            _ => throw new FormatException($"key '{reader.Prefix}{prefix}gait.rule' must be neighbors, lateral or free"),
        };
        var uses = new NavUse[_useKeys.Length];
        for (var i = 0; i < uses.Length; i++)
        {
            uses[i] = reader.GetString(prefix + _useKeys[i]) switch
            {
                "allowed" => NavUse.Allowed,
                "unwanted" => NavUse.Unwanted,
                "forbidden" => NavUse.Forbidden,
                _ => throw new FormatException($"key '{reader.Prefix}{prefix}{_useKeys[i]}' must be allowed, unwanted or forbidden"),
            };
        }
        plan = plan with { Chunks = chunks.MoveToImmutable(), Constraints = constraints.MoveToImmutable(), LimbPairs = pairs.MoveToImmutable(), Gait = gait, NavSurfaceUse = [.. uses[..3]], NavLinkUse = [.. uses[3..]], NavGrid = reader.GetString(prefix + "nav.grid") };
        plan.Validate(reader.Prefix + prefix);
        return plan;

        float Finite(string key) => TerrainDesc.ReadFinite(reader, key);
    }

    public void Write(ParamWriter writer, string prefix)
    {
        writer.Set(prefix + "name", Name);
        foreach (var field in _fields)
        {
            if (field.Integer)
                writer.Set(prefix + field.Key, (int)field.Get(this));
            else
                writer.Set(prefix + field.Key, field.Get(this));
        }
        writer.Set(prefix + "body.chunk_count", Chunks.Length);
        for (var i = 0; i < Chunks.Length; i++)
        {
            var key = $"{prefix}body.chunk.{i}.";
            writer.Set(key + "radius", Chunks[i].Radius);
            writer.Set(key + "ride_height", Chunks[i].RideHeight);
            writer.Set(key + "pull", Chunks[i].Pull);
            if (i > 0)
                writer.Set(key + "link", Chunks[i].Link);
        }
        writer.Set(prefix + "body.constraint_count", Constraints.Length);
        for (var i = 0; i < Constraints.Length; i++)
        {
            var key = $"{prefix}body.constraint.{i}.";
            writer.Set(key + "a", Constraints[i].A);
            writer.Set(key + "b", Constraints[i].B);
            writer.Set(key + "kind", Constraints[i].Kind.ToString().ToLowerInvariant());
            writer.Set(key + "length", Constraints[i].Length);
        }
        writer.Set(prefix + "limb.pair_count", LimbPairs.Length);
        for (var i = 0; i < LimbPairs.Length; i++)
        {
            var key = $"{prefix}limb.pair.{i}.";
            var pair = LimbPairs[i];
            writer.Set(key + "chunk", pair.Chunk);
            writer.Set(key + "offset", pair.Offset);
            writer.Set(key + "width", pair.Width);
            writer.Set(key + "stance", pair.Stance);
            writer.Set(key + "coxa", pair.Coxa);
            writer.Set(key + "upper", pair.Upper);
            writer.Set(key + "lower", pair.Lower);
            writer.Set(key + "phase", pair.Phase);
        }
        writer.Set(prefix + "nav.grid", NavGrid);
        writer.Set(prefix + "gait.rule", Gait.ToString().ToLowerInvariant());
        for (var i = 0; i < _useKeys.Length; i++)
            writer.Set(prefix + _useKeys[i], (i < 3 ? NavSurfaceUse[i] : NavLinkUse[i - 3]).ToString().ToLowerInvariant());
    }

    /// <summary>Canonical text of the plan (for equality and change detection).</summary>
    public string ToText()
    {
        var writer = new ParamWriter();
        Write(writer, "");
        return writer.ToString();
    }

    public bool Equals(CreaturePlan? other) => other is not null && ToText() == other.ToText();

    public override int GetHashCode() => ToText().GetHashCode(StringComparison.Ordinal);

    private static int ReadCount(ParamReader reader, string key, int min, int max)
    {
        var count = reader.GetInt32(key);
        if (count < min || count > max)
            throw new FormatException($"key '{reader.Prefix}{key}' must be {min}..{max}");
        return count;
    }

    private static bool IsValidName(string name) => name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>Throws if the plan breaks a limit (the reader calls it; so do <see cref="CreatureField.Create"/> and <see cref="CreatureField.SetPlan"/> for plans built in code).</summary>
    internal void Validate(string prefix)
    {
        for (var i = 0; i < Chunks.Length; i++)
        {
            var chunk = Chunks[i];
            if (!(chunk.Radius > 0f && chunk.RideHeight > 0f && chunk.Pull >= 0f && (i == 0 || chunk.Link > 0f)))
                throw new FormatException($"{prefix}body.chunk.{i}: radius, ride_height and link must be positive, pull not negative");
        }
        foreach (var constraint in Constraints)
        {
            if (constraint.A < 0 || constraint.B < 0 || constraint.A >= Chunks.Length || constraint.B >= Chunks.Length || constraint.A == constraint.B || !(constraint.Length > 0f))
                throw new FormatException($"{prefix}body.constraint: chunks must be two different valid indices and length positive");
        }
        if (FrameBack < 1 || FrameBack >= Chunks.Length)
            throw new FormatException($"{prefix}body.frame_back must be a chunk index 1..chunk_count-1 (a plan needs two chunks)");
        for (var i = 0; i < LimbPairs.Length; i++)
        {
            var pair = LimbPairs[i];
            if (pair.Chunk < 0 || pair.Chunk >= Chunks.Length || !(pair.Upper > 0f && pair.Lower > 0f && pair.Coxa >= 0f && pair.Width >= 0f && pair.Stance >= 0f) || pair.Phase is < 0f or > 1f)
                throw new FormatException($"{prefix}limb.pair.{i}: chunk must be valid, upper and lower positive, coxa, width, stance not negative, phase 0..1");
        }
        if (Elasticity is < 0f or > 1f || ConstraintVelocity is < 0f or > 1f || ReachLimit is <= 0f or > 1.5f || MinGrip is < 0f or > 1f)
            throw new FormatException($"{prefix}: elasticity, constraint_velocity, min_grip must be in [0, 1], reach_limit in (0, 1.5]");
        if (RegainTicks is < 0 or > SurfaceSense.SupportCap || UndulationAmplitude < 0f || !(UndulationWavelength >= MinUndulationWavelength) || !(Speed >= 0f) || !(FootSpeed > 0f))
            throw new FormatException($"{prefix}: regain_ticks must be 0..{SurfaceSense.SupportCap}, undulation_amplitude and speed not negative, undulation_wavelength at least {MinUndulationWavelength}, foot_speed positive");
        if (!(Drag >= 0f && Acceleration >= 0f && RideStiffness >= 0f && RideDamping >= 0f && Gravity >= 0f && SurfaceFollow >= 0f && StepAhead >= 0f && StepTrigger >= 0f && ProbeHeight >= 0f && ProbeDepth >= 0f))
            throw new FormatException($"{prefix}: drag, acceleration, ride_stiffness, ride_damping, gravity, surface_follow, step_ahead, step_trigger, probe_height, probe_depth must not be negative");
        if (NavSurfaceCost.Length != 3 || NavSurfaceUse.Length != 3 || NavLinkCost.Length != 3 || NavLinkUse.Length != 3)
            throw new FormatException($"{prefix}nav: three surface terms and three link terms");
        if (NavSurfaceCost.Any(cost => cost is not (>= 0.01f and <= 1000f)) || NavLinkCost.Any(cost => cost is not (>= 0f and <= 1000f)))
            throw new FormatException($"{prefix}nav: surface costs must be 0.01..1000 per meter, link costs 0..1000 meters");
        if (!NavGridParams.IsValidName(NavGrid))
            throw new FormatException($"{prefix}nav.grid must be 1..32 lowercase letters, digits or '_'");
        if (NavRadius is not (>= 0f and <= 100f) || NavMaxDrop is not (>= 0f and <= 1000f) || NavLookahead is not (>= 0f and <= 100f))
            throw new FormatException($"{prefix}nav: radius and lookahead must be 0..100, max_drop 0..1000");
    }
}
