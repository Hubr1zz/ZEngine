using System.Collections.Immutable;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Animation;

/// <summary>Where a chain hangs from: the head bone or the pelvis (tail root) bone.</summary>
public enum ChainParent
{
    Head,
    Pelvis,
}

/// <summary>
/// A chain attachment (tail, antenna): parent bone, anchor at <see cref="At"/> (0 = bone start, 1 = end) plus a side and
/// up offset in the parent's frame, first-link rest direction in the parent's frame, segment count and length, radii
/// from root to tip, stiffness, damping, gravity, and whether it collides with the terrain.
/// </summary>
public readonly record struct ChainDef(ChainParent Parent, float At, float OffsetLeft, float OffsetUp, float RestForward, float RestLeft, float RestUp, int Segments, float Length, float Radius, float TipRadius, float Stiffness, float Damping, float Gravity, bool Collide);

/// <summary>
/// Presentation parameters of a creature, read from <c>creature.anim.*</c> in its creature file. Not part of the
/// simulation state. Includes the budget scheduler's cost estimates for one rig evaluation at full and reduced detail
/// (microseconds, measured offline with ZTestbed's burst metrics), so scheduling never depends on measured frame time.
/// </summary>
public sealed record CreatureRigParams
{
    public const string Prefix = "creature.anim.";
    public const int MaxChains = 8;

    public float HeadLength { get; init; }
    public float HeadWidth { get; init; }

    /// <summary>Spine bones between consecutive chunks (Catmull-Rom points through the chunks).</summary>
    public int SpineSegments { get; init; }
    public float LegRadius { get; init; }
    public float FootLength { get; init; }
    public float AnkleHeight { get; init; }
    public float StepLift { get; init; }
    public float StepOut { get; init; }
    public float KneeOut { get; init; }
    public float KneeUp { get; init; }

    /// <summary>Knees and elbows avoid the terrain (one sphere test per leg per evaluation).</summary>
    public bool KneeClearance { get; init; }

    /// <summary>Upward tilt of a coxa (first segment of a three-bone leg) relative to straight out; read only when the plan has coxa segments.</summary>
    public float CoxaUp { get; init; }

    /// <summary>Per limb pair: knee pole along the body (negative = elbows point back).</summary>
    public ImmutableArray<float> KneeAlong { get; init; } = [];
    public float HeadFrequency { get; init; }
    public float HeadDamping { get; init; }
    public float LookAmount { get; init; }
    public float LookRate { get; init; }

    /// <summary>0..1 how far the head turns toward where the creature is heading.</summary>
    public float LookAt { get; init; }
    public float LookMaxAngle { get; init; }

    /// <summary>Radians per second the look direction may turn.</summary>
    public float LookTurnRate { get; init; }
    public ImmutableArray<ChainDef> Chains { get; init; } = [];
    public float CostFullMicroseconds { get; init; }
    public float CostReducedMicroseconds { get; init; }

    /// <summary>Reads <c>creature.anim.*</c> for a creature with <paramref name="plan"/>; every key under the prefix must be known.</summary>
    public static CreatureRigParams FromFile(ParamFile file, CreaturePlan plan)
    {
        var r = new ParamReader(file, Prefix);
        var hasCoxa = plan.LimbPairs.Any(pair => pair.Coxa > 0f);
        var kneeAlong = ImmutableArray.CreateBuilder<float>(plan.LimbPairs.Length);
        for (var i = 0; i < plan.LimbPairs.Length; i++)
            kneeAlong.Add(Finite(r, $"pair.{i}.knee_along"));
        var chainCount = r.GetInt32("chain_count");
        if (chainCount is < 0 or > MaxChains)
            throw new FormatException($"{Prefix}chain_count must be 0..{MaxChains}");
        var chains = ImmutableArray.CreateBuilder<ChainDef>(chainCount);
        for (var i = 0; i < chainCount; i++)
            chains.Add(ReadChain(r, $"chain.{i}."));
        var result = new CreatureRigParams
        {
            HeadLength = Finite(r, "head_length"),
            HeadWidth = Finite(r, "head_width"),
            SpineSegments = r.GetInt32("spine_segments"),
            HeadFrequency = Finite(r, "head_frequency"),
            HeadDamping = Finite(r, "head_damping"),
            LookAmount = Finite(r, "look_amount"),
            LookRate = Finite(r, "look_rate"),
            LookAt = Finite(r, "look_at"),
            LookMaxAngle = Finite(r, "look_max_deg") * MathUtil.DegToRad,
            LookTurnRate = Finite(r, "look_turn_deg_s") * MathUtil.DegToRad,
            Chains = chains.MoveToImmutable(),
            CostFullMicroseconds = Finite(r, "cost_full_us"),
            CostReducedMicroseconds = Finite(r, "cost_reduced_us"),
            KneeAlong = kneeAlong.MoveToImmutable(),
            CoxaUp = hasCoxa ? Finite(r, "coxa_up") : 0f,
        };
        // Limb drawing keys only exist for plans with limbs (a legless plan's file has none).
        if (plan.LimbCount > 0)
        {
            result = result with
            {
                LegRadius = Finite(r, "leg_radius"),
                FootLength = Finite(r, "foot_length"),
                AnkleHeight = Finite(r, "ankle_height"),
                StepLift = Finite(r, "step_lift"),
                StepOut = Finite(r, "step_out"),
                KneeOut = Finite(r, "knee_out"),
                KneeUp = Finite(r, "knee_up"),
                KneeClearance = Flag(r, "knee_clearance"),
            };
            if (!(result.LegRadius > 0f && result.FootLength > 0f && result.AnkleHeight >= 0f))
                throw new FormatException($"{Prefix}leg_radius, foot_length must be positive, ankle_height not negative");
        }
        r.EnsureAllRead();
        if (result.SpineSegments is < 1 or > 4)
            throw new FormatException($"{Prefix}spine_segments must be 1..4");
        if (!(result.HeadLength > 0f && result.HeadWidth > 0f))
            throw new FormatException($"{Prefix}head_length and head_width must be positive");
        if (!(result.CostFullMicroseconds > 0f && result.CostReducedMicroseconds > 0f) || result.LookAt is < 0f or > 1f || result.LookMaxAngle < 0f || !(result.LookTurnRate > 0f))
            throw new FormatException($"{Prefix}cost_full_us and cost_reduced_us must be positive, look_at 0..1, look_max_deg not negative, look_turn_deg_s positive");
        return result;
    }

    private static ChainDef ReadChain(ParamReader r, string key)
    {
        var parent = r.GetString(key + "parent") switch
        {
            "head" => ChainParent.Head,
            "pelvis" => ChainParent.Pelvis,
            _ => throw new FormatException($"{r.Prefix}{key}parent must be head or pelvis"),
        };
        var chain = new ChainDef(parent, Finite(r, key + "at"), Finite(r, key + "offset_left"), Finite(r, key + "offset_up"), Finite(r, key + "rest_forward"), Finite(r, key + "rest_left"), Finite(r, key + "rest_up"), r.GetInt32(key + "segments"), Finite(r, key + "length"), Finite(r, key + "radius"), Finite(r, key + "tip_radius"), Finite(r, key + "stiffness"), Finite(r, key + "damping"), Finite(r, key + "gravity"), Flag(r, key + "collide"));
        if (chain.Segments is < 1 or > 64 || !(chain.Length > 0f && chain.Radius > 0f && chain.TipRadius > 0f) || chain.Stiffness is < 0f or > 1f || chain.Damping is < 0f or > 1f)
            throw new FormatException($"{r.Prefix}{key}: segments 1..64, length and radii positive, stiffness and damping 0..1");
        if (chain.RestForward * chain.RestForward + chain.RestLeft * chain.RestLeft + chain.RestUp * chain.RestUp < 1e-6f)
            throw new FormatException($"{r.Prefix}{key}rest_* must not all be zero");
        return chain;
    }

    private static float Finite(ParamReader r, string key)
    {
        var value = r.GetFloat(key);
        if (!float.IsFinite(value))
            throw new FormatException($"key '{r.Prefix}{key}' must be finite");
        return value;
    }

    private static bool Flag(ParamReader r, string key) => r.GetInt32(key) switch
    {
        0 => false,
        1 => true,
        _ => throw new FormatException($"key '{r.Prefix}{key}' must be 0 or 1"),
    };
}
