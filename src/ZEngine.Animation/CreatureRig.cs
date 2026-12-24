using System.Numerics;
using ZEngine.Simulation;

namespace ZEngine.Animation;

/// <summary>What part of a creature a bone draws (metrics group jitter by it; views color by it).</summary>
public enum BoneGroup
{
    Body,
    Limb,
    Chain,
}

/// <summary>Detail tier of a rig: everything; no chain simulation, no noise (chains laid straight); not evaluated or drawn (the simulation still runs).</summary>
public enum RigTier
{
    Full,
    Reduced,
    Hidden,
}

/// <summary>Level of detail for one rig: its tier and how many ticks apart it is evaluated (1, 2, 4 or 8).</summary>
public readonly record struct RigLod(RigTier Tier, int Interval)
{
    public static RigLod Full { get; } = new(RigTier.Full, 1);
}

/// <summary>
/// A creature's presentation, built for any body plan: a skeleton (head, spine bones through the chunks on a
/// Catmull-Rom curve, pelvis, two- or three-bone limbs with feet, chains such as tails and antennae) and the node graph
/// that poses it from the simulation state: source (spine, shoulders, knee and coxa hints, chain anchors) → look-at →
/// noise → spring (head) → foot placement (grips plus swing arcs) → IK per limb (terrain-aware knees) → chains.
/// Evaluated on simulation ticks at the interval its <see cref="RigLod"/> gives, keeping the last two evaluated poses
/// so the host draws in between (<see cref="Interpolate"/>); at interval k the drawing lags the simulation by k ticks.
/// </summary>
public sealed class CreatureRig
{
    private readonly SourceNode _source;
    private readonly LookAtNode _lookAt;
    private readonly NoiseNode _noise;
    private readonly SpringNode _spring;
    private readonly ChainNode[] _chains;
    private readonly int[] _upperBones;
    private readonly int[] _footBones;
    private readonly BoneGroup[] _groups;
    private bool _hasPose;

    public CreatureRig(CreatureRigParams rig, CreaturePlan plan, ulong seed)
    {
        Params = rig;
        Plan = plan;
        var chunks = plan.Chunks;
        var bones = new List<BoneDef>();
        var groups = new List<BoneGroup>();
        bones.Add(new BoneDef("head", 1, rig.HeadWidth * 0.5f));
        groups.Add(BoneGroup.Body);
        for (var link = 0; link + 1 < chunks.Length; link++)
        {
            for (var segment = 0; segment < rig.SpineSegments; segment++)
            {
                var t = (segment + 0.5f) / rig.SpineSegments;
                var radius = chunks[link].Radius + (chunks[link + 1].Radius - chunks[link].Radius) * t;
                if (link == 0)
                    radius = chunks[0].Radius * 0.85f + (chunks[1].Radius - chunks[0].Radius * 0.85f) * t;
                bones.Add(new BoneDef($"spine.{link}.{segment}", bones.Count + 1, radius));
                groups.Add(BoneGroup.Body);
            }
        }
        PelvisBone = bones.Count;
        bones.Add(new BoneDef("pelvis", -1, chunks[^1].Radius));
        groups.Add(BoneGroup.Body);
        SpineEnd = bones.Count;

        _upperBones = new int[plan.LimbCount];
        _footBones = new int[plan.LimbCount];
        var ikNodes = new List<IPoseNode>();
        for (var limb = 0; limb < plan.LimbCount; limb++)
        {
            var pair = plan.LimbPairs[CreaturePlan.PairOf(limb)];
            var name = $"limb.{CreaturePlan.PairOf(limb)}.{(CreaturePlan.Side(limb) > 0f ? "l" : "r")}";
            var mount = SpineBoneAt(pair.Chunk, rig, chunks.Length);
            var coxa = -1;
            if (pair.Coxa > 0f)
            {
                coxa = bones.Count;
                bones.Add(new BoneDef(name + ".coxa", mount, rig.LegRadius * 1.25f));
                groups.Add(BoneGroup.Limb);
            }
            var upper = bones.Count;
            _upperBones[limb] = coxa >= 0 ? coxa : upper;
            bones.Add(new BoneDef(name + ".upper", coxa >= 0 ? coxa : mount, rig.LegRadius * 1.15f));
            bones.Add(new BoneDef(name + ".lower", upper, rig.LegRadius));
            bones.Add(new BoneDef(name + ".foot", upper + 1, rig.AnkleHeight));
            groups.AddRange([BoneGroup.Limb, BoneGroup.Limb, BoneGroup.Limb]);
            _footBones[limb] = upper + 2;
            var clearance = rig.KneeClearance ? rig.LegRadius * 1.15f : 0f;
            if (coxa >= 0)
                ikNodes.Add(new ThreeBoneIkNode(coxa, upper, upper + 1, upper + 2, pair.Coxa, pair.Upper, pair.Lower) { Clearance = clearance, UpBone = mount });
            else
                ikNodes.Add(new TwoBoneIkNode(upper, upper + 1, upper + 2, pair.Upper, pair.Lower) { Clearance = clearance, UpBone = mount });
        }
        LimbEnd = bones.Count;

        _chains = new ChainNode[rig.Chains.Length];
        var chainFirst = new int[rig.Chains.Length];
        for (var c = 0; c < rig.Chains.Length; c++)
        {
            var def = rig.Chains[c];
            var parent = def.Parent == ChainParent.Head ? 0 : PelvisBone;
            var chainBones = new int[def.Segments];
            chainFirst[c] = bones.Count;
            for (var i = 0; i < def.Segments; i++)
            {
                chainBones[i] = bones.Count;
                var t = i / (float)Math.Max(1, def.Segments - 1);
                bones.Add(new BoneDef($"chain.{c}.{i}", i == 0 ? parent : bones.Count - 1, def.Radius + (def.TipRadius - def.Radius) * t));
                groups.Add(BoneGroup.Chain);
            }
            var chain = new ChainNode(chainBones, parent)
            {
                SegmentLength = def.Length / def.Segments,
                Stiffness = def.Stiffness,
                Damping = def.Damping,
                Gravity = def.Gravity,
                Collide = def.Collide,
                RestLocal = Vector3.Normalize(new Vector3(def.RestLeft, def.RestUp, def.RestForward)),
            };
            chain.Radii[0] = def.Radius;
            for (var i = 0; i < def.Segments; i++)
                chain.Radii[i + 1] = bones[chainBones[i]].Radius;
            _chains[c] = chain;
        }

        Skeleton = new Skeleton(bones);
        _groups = [.. groups];
        Current = new Pose(Skeleton.Count);
        Previous = new Pose(Skeleton.Count);

        _source = new SourceNode(this, chainFirst);
        _lookAt = new LookAtNode(0) { Weight = rig.LookAt, MaxAngle = rig.LookMaxAngle, TurnRate = rig.LookTurnRate };
        _noise = new NoiseNode(0, seed) { Amount = rig.LookAmount, Rate = rig.LookRate };
        _spring = new SpringNode(0, rig.HeadFrequency, rig.HeadDamping);
        var nodes = new List<IPoseNode> { _source, _lookAt, _noise, _spring, new FootPlacementNode(this) };
        nodes.AddRange(ikNodes);
        nodes.AddRange(_chains);
        Graph = new PoseGraph(nodes);
    }

    public CreatureRigParams Params { get; }

    public CreaturePlan Plan { get; }

    public Skeleton Skeleton { get; }

    public PoseGraph Graph { get; }

    public IReadOnlyList<ChainNode> Chains => _chains;

    /// <summary>Bone from the last chunk back to the tail root.</summary>
    public int PelvisBone { get; }

    /// <summary>Bones [0, SpineEnd) are head, spine and pelvis; [SpineEnd, LimbEnd) limbs; the rest chains.</summary>
    public int SpineEnd { get; }

    public int LimbEnd { get; }

    /// <summary>Pose of the latest evaluation.</summary>
    public Pose Current { get; }

    /// <summary>Pose of the evaluation before.</summary>
    public Pose Previous { get; }

    public long CurrentTick { get; private set; }

    public long PreviousTick { get; private set; }

    /// <summary>False while the rig is hidden (or before its first evaluation): nothing to draw.</summary>
    public bool Visible { get; private set; }

    public RigLod Lod { get; private set; } = RigLod.Full;

    public BoneGroup Group(int bone) => _groups[bone];

    /// <summary>First bone of a limb (its coxa, or its upper bone for a two-bone leg).</summary>
    public int UpperBone(int limb) => _upperBones[limb];

    public int FootBone(int limb) => _footBones[limb];

    /// <summary>Ankle target the foot placement node aims the limb at (grip, or swing arc point).</summary>
    public Vector3 FootTarget(int limb) => _source.FootTargets[limb];

    /// <summary>
    /// Poses the creature for tick <paramref name="tick"/> if its level of detail says so: hidden rigs are not evaluated
    /// (and restart from scratch when shown again), others when <c>(tick + phase) % interval == 0</c>, so rigs sharing an
    /// interval spread over ticks. Returns true when it evaluated. <paramref name="surface"/> must belong to the calling
    /// thread. Call after every simulation step.
    /// </summary>
    public bool Tick(Creature creature, ISurfaceQuery surface, long tick, float tickSeconds, RigLod lod, int phase = 0)
    {
        Lod = lod;
        if (lod.Tier == RigTier.Hidden)
        {
            Hide();
            return false;
        }
        var interval = Math.Max(1, lod.Interval);
        if (_hasPose && (tick + phase) % interval != 0 && tick - CurrentTick < interval)
            return false;
        var steps = _hasPose ? (int)Math.Clamp(tick - CurrentTick, 1, 64) : 1;
        _noise.Enabled = lod.Tier == RigTier.Full;
        foreach (var chain in _chains)
            chain.Rigid = lod.Tier != RigTier.Full;
        _lookAt.Target = creature.Wish.LengthSquared() > 1e-6f ? creature.Chunks[0].Position + creature.Wish : null;
        Current.CopyTo(Previous);
        PreviousTick = CurrentTick;
        _source.Creature = creature;
        Graph.Evaluate(Current, new PoseContext(tickSeconds * steps, tick, surface, steps));
        CurrentTick = tick;
        Visible = true;
        if (_hasPose)
            return true;
        Current.CopyTo(Previous);
        PreviousTick = tick - 1;
        _hasPose = true;
        return true;
    }

    /// <summary>Nothing to draw from now on; when it is posed again it starts from scratch.</summary>
    public void Hide()
    {
        Visible = false;
        _hasPose = false;
        _spring.Reset();
        _lookAt.Reset();
        foreach (var chain in _chains)
            chain.Reset();
    }

    /// <summary>
    /// Pose to draw at <paramref name="alpha"/> (0..1) of the way from simulation tick <paramref name="tick"/> - 1 to
    /// <paramref name="tick"/>, delayed by the evaluation interval so it always lies between two evaluated poses.
    /// </summary>
    public void Interpolate(long tick, float alpha, Pose result)
    {
        var span = Math.Max(1, CurrentTick - PreviousTick);
        var t = Math.Clamp(((tick - CurrentTick) + alpha) / span, 0f, 1f);
        Pose.Lerp(Previous, Current, t, result);
    }

    // The spine bone that ends at a chunk (the head bone's chunk is 0; others end at chunk i from the link behind it).
    private static int SpineBoneAt(int chunk, CreatureRigParams rig, int chunkCount)
    {
        if (chunk == 0)
            return 1;
        if (chunk == chunkCount - 1)
            return 1 + (chunkCount - 1) * rig.SpineSegments;
        return 1 + chunk * rig.SpineSegments;
    }

    // Catmull-Rom point at t between p1 and p2 (uniform), through p0..p3.
    private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        return 0.5f * (2f * p1 + (p2 - p0) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (3f * p1 - p0 - 3f * p2 + p3) * t3);
    }

    /// <summary>Spine from the chunks, the head along the first link, the pelvis behind the last chunk, limb roots and hints, chain anchors.</summary>
    private sealed class SourceNode(CreatureRig rig, int[] chainFirst) : IPoseNode
    {
        public Creature? Creature { get; set; }

        public Vector3[] FootTargets { get; } = new Vector3[rig.Plan.LimbCount];

        public void Apply(Pose pose, in PoseContext context)
        {
            var creature = Creature!;
            var plan = creature.Plan;
            var p = rig.Params;
            var frame = creature.Frame;
            var chunks = creature.Chunks;
            var count = chunks.Length;

            var bone = 1;
            for (var link = 0; link + 1 < count; link++)
            {
                for (var segment = 0; segment < p.SpineSegments; segment++)
                {
                    var front = CatmullRom(Point(chunks, link - 1), Point(chunks, link), Point(chunks, link + 1), Point(chunks, link + 2), segment / (float)p.SpineSegments);
                    var back = CatmullRom(Point(chunks, link - 1), Point(chunks, link), Point(chunks, link + 1), Point(chunks, link + 2), (segment + 1) / (float)p.SpineSegments);
                    pose.SetSegment(bone++, back, front, frame.Up);
                }
            }
            var last = chunks[count - 1].Position;
            var beforeLast = CatmullRom(Point(chunks, count - 3), Point(chunks, count - 2), Point(chunks, count - 1), Point(chunks, count), 0.5f);
            var tailRoot = last + PoseMath.SafeNormalize(last - beforeLast, -frame.Forward) * (plan.Chunks[^1].Radius * 0.8f);
            pose.SetSegment(rig.PelvisBone, tailRoot, last, frame.Up);
            var head = chunks[0].Position;
            var headDirection = PoseMath.SafeNormalize(head - chunks[1].Position, frame.Forward);
            pose.SetSegment(0, head - headDirection * (p.HeadLength * 0.25f), head + headDirection * (p.HeadLength * 0.75f), frame.Up);

            for (var limb = 0; limb < plan.LimbCount; limb++)
            {
                var pairIndex = CreaturePlan.PairOf(limb);
                var pair = plan.LimbPairs[pairIndex];
                var shoulder = creature.Shoulder(limb, frame);
                var side = CreaturePlan.Side(limb);
                // Sprawl: elbows and knees out and up; the along component points elbows back and knees forward.
                var pole = frame.Left * (side * p.KneeOut) + frame.Up * p.KneeUp + frame.Forward * p.KneeAlong[pairIndex];
                var first = rig.UpperBone(limb);
                pose.Positions[first] = shoulder;
                if (pair.Coxa > 0f)
                {
                    pose.Positions[first + 1] = shoulder + frame.Left * side + frame.Up * p.CoxaUp;
                    pose.Positions[first + 2] = shoulder + pole;
                }
                else
                {
                    pose.Positions[first + 1] = shoulder + pole;
                }
            }

            for (var c = 0; c < chainFirst.Length; c++)
            {
                var def = p.Chains[c];
                var parent = def.Parent == ChainParent.Head ? 0 : rig.PelvisBone;
                var rotation = pose.Rotations[parent];
                var local = new Vector3(def.OffsetLeft, def.OffsetUp, def.At * pose.Lengths[parent]);
                pose.Positions[chainFirst[c]] = pose.Positions[parent] + Vector3.Transform(local, rotation);
            }
        }
    }

    // Chunk i, extended by mirroring past either end so the curve has neighbors at the head and the tail.
    private static Vector3 Point(ReadOnlySpan<BodyChunk> chunks, int i)
    {
        var count = chunks.Length;
        if (i < 0)
            return chunks[0].Position * 2f - chunks[1].Position;
        if (i >= count)
            return chunks[count - 1].Position * 2f - chunks[count - 2].Position;
        return chunks[i].Position;
    }

    /// <summary>Foot targets from the limbs' gameplay state: grip points when planted, an arc (up and outward) while swinging, toes along the body.</summary>
    private sealed class FootPlacementNode(CreatureRig rig) : IPoseNode
    {
        public void Apply(Pose pose, in PoseContext context)
        {
            var creature = rig._source.Creature!;
            var p = rig.Params;
            var frame = creature.Frame;
            var limbs = creature.Limbs.Limbs;
            for (var limb = 0; limb < limbs.Length; limb++)
            {
                var state = limbs[limb];
                var side = CreaturePlan.Side(limb);
                var normal = state.Reaching ? state.GripNormal : frame.Up;
                var target = state.Foot + normal * p.AnkleHeight;
                if (state.Reaching && !state.Planted)
                {
                    // The gameplay foot moves at constant speed; the drawn one eases in and out along the same path
                    // and lifts on a sine arc, so steps start and land softly.
                    var span = Vector3.Distance(state.SwingFrom, state.Grip);
                    var progress = span > 1e-4f ? Math.Clamp(1f - Vector3.Distance(state.Foot, state.Grip) / span, 0f, 1f) : 1f;
                    var eased = progress * progress * (3f - 2f * progress);
                    var arc = MathF.Sin(MathF.PI * progress);
                    target = Vector3.Lerp(state.SwingFrom, state.Grip, eased) + normal * p.AnkleHeight + frame.Up * (arc * p.StepLift) + frame.Left * (side * arc * p.StepOut);
                }
                rig._source.FootTargets[limb] = target;
                var toes = frame.Forward + frame.Left * (side * 0.35f);
                toes = PoseMath.SafeNormalize(toes - normal * Vector3.Dot(toes, normal), frame.Forward);
                var bone = rig.FootBone(limb);
                pose.Positions[bone] = target;
                pose.Rotations[bone] = PoseMath.LookRotation(toes, normal);
                pose.Lengths[bone] = p.FootLength;
            }
        }
    }
}
