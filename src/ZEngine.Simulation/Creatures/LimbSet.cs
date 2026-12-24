using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// One limb's gameplay state. The foot hunts toward <see cref="Grip"/>; once there it is <see cref="Planted"/> and stays
/// fixed until the body has moved past it (or it is overstretched), then it is released and searches a new grip.
/// </summary>
[State]
public partial struct Limb
{
    [StateField("foot")] public Vector3 Foot;
    [StateField("grip")] public Vector3 Grip;
    [StateField("grip_normal")] public Vector3 GripNormal;

    /// <summary>Where the foot left its last grip; the swing arc is drawn from here to <see cref="Grip"/>.</summary>
    [StateField("swing_from")] public Vector3 SwingFrom;

    [StateField("planted")] public bool Planted;

    /// <summary>True while the foot has a grip target it is moving to (or is planted on).</summary>
    [StateField("reaching")] public bool Reaching;

    /// <summary>Ticks since the limb was last planted or released; 0 means it changed during the last tick (see <see cref="CreatureEvents"/>).</summary>
    [StateField("phase_ticks")] public int PhaseTicks;
}

/// <summary>
/// The limbs of a creature, in left/right pairs (limb = pair * 2 + side, even = left). Each limb grips terrain points
/// found by ray probes around its aim point, steps when its foot falls behind the shoulder, and waits while the limbs
/// named by the plan's <see cref="GaitRule"/> are in the air, which is what makes the gait (a four-legged trot, an
/// insect's alternating tripod) emerge without a clock. Gameplay state.
/// </summary>
[State]
public sealed partial class LimbSet
{
    private const int MaxCounter = 1_000_000;

    // One limb per limb of the body plan, so the state needs no count.
    [StateField("limb", Length = nameof(Count))] private Limb[] _limbs;

    internal LimbSet(int count)
    {
        _limbs = new Limb[count];
    }

    public ReadOnlySpan<Limb> Limbs => _limbs;

    public int Count => _limbs.Length;

    public int PlantedCount
    {
        get
        {
            var count = 0;
            foreach (var limb in _limbs)
            {
                if (limb.Planted)
                    count++;
            }
            return count;
        }
    }

    /// <summary>World position of a limb's shoulder (hip) joint: on its pair's chunk, offset along the body and out to its side.</summary>
    public static Vector3 Shoulder(CreaturePlan plan, ChunkBody body, int limb, BodyFrame frame)
    {
        var pair = plan.LimbPairs[CreaturePlan.PairOf(limb)];
        var girdle = body.Chunks[pair.Chunk].Position + frame.Forward * pair.Offset;
        return girdle + frame.Left * (CreaturePlan.Side(limb) * pair.Width);
    }

    /// <summary>True when the limbs this limb waits for (by the gait rule) are all planted.</summary>
    public bool NeighborsPlanted(CreaturePlan plan, int limb)
    {
        if (plan.Gait == GaitRule.Free)
            return true;
        if (!_limbs[limb ^ 1].Planted)
            return false;
        if (plan.Gait == GaitRule.Lateral)
            return true;
        var pair = CreaturePlan.PairOf(limb);
        if (pair > 0 && !_limbs[limb - 2].Planted)
            return false;
        return pair + 1 >= plan.LimbPairs.Length || _limbs[limb + 2].Planted;
    }

    /// <summary>Feet planted under the shoulders where a grip is found (spawn).</summary>
    internal void Plant(CreaturePlan plan, ChunkBody body, BodyFrame frame, ISurfaceQuery surface)
    {
        for (var limb = 0; limb < _limbs.Length; limb++)
        {
            ref var state = ref _limbs[limb];
            var shoulder = Shoulder(plan, body, limb, frame);
            state.Foot = RestFoot(plan, limb, frame, shoulder);
            state.SwingFrom = state.Foot;
            if (!FindGrip(plan, limb, frame, shoulder, 0f, surface, out var grip, out var normal))
                continue;
            state.Foot = grip;
            state.Grip = grip;
            state.GripNormal = normal;
            state.SwingFrom = grip;
            state.Planted = true;
            state.Reaching = true;
        }
    }

    /// <summary>Feet at rest in the air (placed without a surface).</summary>
    internal void Hang(CreaturePlan plan, ChunkBody body, BodyFrame frame)
    {
        for (var limb = 0; limb < _limbs.Length; limb++)
        {
            ref var state = ref _limbs[limb];
            state.Foot = RestFoot(plan, limb, frame, Shoulder(plan, body, limb, frame));
            state.SwingFrom = state.Foot;
        }
    }

    internal void Step(CreaturePlan plan, ChunkBody body, BodyFrame frame, ISurfaceQuery surface, float dt)
    {
        for (var limb = 0; limb < _limbs.Length; limb++)
            StepLimb(plan, body, limb, frame, surface, dt);
    }

    private void StepLimb(CreaturePlan plan, ChunkBody body, int limb, BodyFrame frame, ISurfaceQuery surface, float dt)
    {
        ref var state = ref _limbs[limb];
        var pair = plan.LimbPairs[CreaturePlan.PairOf(limb)];
        var shoulder = Shoulder(plan, body, limb, frame);
        var length = pair.Length;
        var reach = length * plan.ReachLimit;
        state.PhaseTicks = Math.Min(state.PhaseTicks + 1, MaxCounter);

        if (state.Planted)
        {
            var offset = state.Foot - shoulder;
            var behind = -Vector3.Dot(offset, frame.Forward) + pair.Phase * plan.StepTrigger;
            var overstretched = offset.Length() > reach;
            var wantsStep = behind > plan.StepTrigger || -behind > plan.StepTrigger * 1.5f;
            if (!overstretched && !(wantsStep && NeighborsPlanted(plan, limb)))
                return;
            state.Planted = false;
            state.Reaching = false;
            state.SwingFrom = state.Foot;
            state.PhaseTicks = 0;
        }

        if (!state.Reaching || Vector3.Distance(state.Grip, shoulder) > reach)
        {
            state.Reaching = FindGrip(plan, limb, frame, shoulder, plan.StepAhead, surface, out var grip, out var normal);
            if (state.Reaching)
            {
                state.Grip = grip;
                state.GripNormal = normal;
            }
        }

        var target = state.Reaching ? state.Grip : RestFoot(plan, limb, frame, shoulder);
        var toTarget = target - state.Foot;
        var remaining = toTarget.Length();
        var stride = plan.FootSpeed * dt;
        if (state.Reaching && remaining <= stride)
        {
            state.Foot = state.Grip;
            state.Planted = true;
            state.PhaseTicks = 0;
            return;
        }
        if (remaining > 1e-7f)
            state.Foot += toTarget * (MathF.Min(stride, remaining) / remaining);
        var fromShoulder = state.Foot - shoulder;
        if (fromShoulder.Length() > length)
            state.Foot = shoulder + Vector3.Normalize(fromShoulder) * length;
    }

    private static Vector3 RestFoot(CreaturePlan plan, int limb, BodyFrame frame, Vector3 shoulder)
    {
        var pair = plan.LimbPairs[CreaturePlan.PairOf(limb)];
        return shoulder - frame.Up * plan.Chunks[pair.Chunk].RideHeight + frame.Left * (CreaturePlan.Side(limb) * pair.Stance);
    }

    /// <summary>
    /// Grip search around the aim point (ahead of the shoulder by <paramref name="ahead"/>, out to the side by the stance
    /// width): (1) a surface between shoulder and aim point (a wall ahead), (2) straight down from above the aim point,
    /// (3) back toward the body from below the aim point (wrapping over a convex edge). The first hit within reach wins.
    /// </summary>
    private static bool FindGrip(CreaturePlan plan, int limb, BodyFrame frame, Vector3 shoulder, float ahead, ISurfaceQuery surface, out Vector3 grip, out Vector3 normal)
    {
        var pair = plan.LimbPairs[CreaturePlan.PairOf(limb)];
        var aim = shoulder + frame.Forward * ahead + frame.Left * (CreaturePlan.Side(limb) * pair.Stance);
        if (surface.Raycast(shoulder, aim - shoulder, out var hit))
            return Accept(plan, pair, hit, shoulder, frame, out grip, out normal);
        var top = aim + frame.Up * plan.ProbeHeight;
        if (surface.Raycast(aim, frame.Up * plan.ProbeHeight, out var ceiling))
            top = aim + frame.Up * (plan.ProbeHeight * ceiling.Fraction * 0.9f);
        var down = Vector3.Dot(top - aim, frame.Up) + plan.ProbeDepth;
        if (surface.Raycast(top, -frame.Up * down, out hit))
            return Accept(plan, pair, hit, shoulder, frame, out grip, out normal);
        if (surface.Raycast(aim - frame.Up * plan.ProbeDepth, -frame.Forward * (ahead + pair.Length), out hit))
            return Accept(plan, pair, hit, shoulder, frame, out grip, out normal);
        grip = default;
        normal = default;
        return false;
    }

    private static bool Accept(CreaturePlan plan, LimbPairDef pair, SurfaceHit hit, Vector3 shoulder, BodyFrame frame, out Vector3 grip, out Vector3 normal)
    {
        grip = hit.Point;
        normal = hit.Normal;
        return Vector3.Distance(hit.Point, shoulder) <= pair.Length * plan.ReachLimit && Vector3.Dot(hit.Normal, frame.Up) > -0.5f;
    }

    internal static LimbSet Read(ParamReader reader, string prefix, int count)
    {
        var set = new LimbSet(count);
        set.LoadState(reader, prefix);
        return set;
    }

    partial void OnStateRead(ParamReader reader, string prefix)
    {
        for (var i = 0; i < _limbs.Length; i++)
        {
            if (_limbs[i].PhaseTicks is < 0 or > MaxCounter)
                throw new FormatException($"state: {reader.Prefix}{prefix}limb.{i}.phase_ticks must be 0..{MaxCounter}");
        }
    }
}
