using System.Numerics;
using ZEngine.Simulation;

namespace ZEngine.Animation;

/// <summary>
/// What a node may read besides the pose: the time this evaluation covers (<paramref name="Dt"/> =
/// <paramref name="Steps"/> simulation ticks; more than one when the rig is updated at a reduced rate), the tick number
/// and terrain queries.
/// </summary>
public readonly record struct PoseContext(float Dt, long Tick, ISurfaceQuery Surface, int Steps = 1);

/// <summary>
/// A pose-in, pose-out node (P2): reads the pose written by earlier nodes, writes its result into the same pose.
/// Nodes may keep state between evaluations (springs, chains); they are evaluated on simulation ticks, never per frame,
/// so they stay deterministic and testable.
/// </summary>
public interface IPoseNode
{
    void Apply(Pose pose, in PoseContext context);
}

/// <summary>Ordered list of nodes evaluated in sequence on one pose.</summary>
public sealed class PoseGraph
{
    private readonly IPoseNode[] _nodes;

    public PoseGraph(IEnumerable<IPoseNode> nodes)
    {
        _nodes = [.. nodes];
    }

    public IReadOnlyList<IPoseNode> Nodes => _nodes;

    public void Evaluate(Pose pose, in PoseContext context)
    {
        foreach (var node in _nodes)
            node.Apply(pose, context);
    }
}

/// <summary>
/// Spring: the bone's direction follows the incoming direction as a damped spring (frequency in Hz, damping ratio 1 =
/// critical), so the bone lags and settles instead of snapping; e.g. a head that steadies while the body turns. Steps
/// once per simulation tick the evaluation covers, so a reduced update rate stays stable.
/// </summary>
public sealed class SpringNode(int bone, float frequency, float damping) : IPoseNode
{
    private Vector3 _direction;
    private Vector3 _velocity;
    private bool _started;

    public float Frequency { get; set; } = frequency;

    public float Damping { get; set; } = damping;

    /// <summary>Forgets the spring's motion; the next evaluation starts at rest on its target.</summary>
    public void Reset()
    {
        _started = false;
        _velocity = Vector3.Zero;
    }

    public void Apply(Pose pose, in PoseContext context)
    {
        var target = pose.Forward(bone);
        if (!_started)
        {
            _direction = target;
            _started = true;
            return;
        }
        var omega = 2f * MathF.PI * Frequency;
        var steps = Math.Max(1, context.Steps);
        var dt = context.Dt / steps;
        for (var step = 0; step < steps; step++)
        {
            _velocity += (omega * omega * (target - _direction) - 2f * Damping * omega * _velocity) * dt;
            _direction = PoseMath.SafeNormalize(_direction + _velocity * dt, target);
        }
        pose.Rotations[bone] = PoseMath.LookRotation(_direction, pose.UpOf(bone));
    }
}

/// <summary>
/// Noise: a slow, smooth deterministic yaw/pitch wander on one bone (looking around). Function of the tick only, seeded,
/// so it needs no state and replays identically.
/// </summary>
public sealed class NoiseNode(int bone, ulong seed) : IPoseNode
{
    private readonly float _phaseA = Phase(seed, 1);
    private readonly float _phaseB = Phase(seed, 2);
    private readonly float _phaseC = Phase(seed, 3);

    /// <summary>Peak yaw in radians (pitch gets half).</summary>
    public float Amount { get; set; }

    /// <summary>Base frequency in Hz.</summary>
    public float Rate { get; set; }

    /// <summary>Off in reduced detail tiers.</summary>
    public bool Enabled { get; set; } = true;

    public void Apply(Pose pose, in PoseContext context)
    {
        if (!Enabled)
            return;
        // Time in double: a float tick count loses the fraction after 2^24 ticks (about 77 h at 60 Hz).
        var t = context.Tick * (double)(context.Dt / Math.Max(1, context.Steps)) * 2.0 * Math.PI * Rate;
        var yaw = Amount * (0.6f * (float)Math.Sin(t + _phaseA) + 0.4f * (float)Math.Sin(t * 2.31 + _phaseB));
        var pitch = 0.5f * Amount * (float)Math.Sin(t * 1.37 + _phaseC);
        var up = pose.UpOf(bone);
        var left = Vector3.Transform(Vector3.UnitX, pose.Rotations[bone]);
        var offset = Quaternion.CreateFromAxisAngle(up, yaw) * Quaternion.CreateFromAxisAngle(left, pitch);
        pose.Rotations[bone] = Quaternion.Normalize(offset * pose.Rotations[bone]);
    }

    private static float Phase(ulong seed, ulong salt)
    {
        var h = (seed ^ (salt * 0x9E3779B97F4A7C15UL)) * 0xBF58476D1CE4E5B9UL;
        h ^= h >> 29;
        return (h >> 40) * (2f * MathF.PI / (1UL << 24));
    }
}

/// <summary>
/// Look-at: turns a bone's direction toward <see cref="Target"/> by <see cref="Weight"/>, at most
/// <see cref="MaxAngle"/> radians away from where it pointed (a head glancing where the creature is heading). The look
/// direction itself turns toward the target at no more than <see cref="TurnRate"/> radians per second, so a target that
/// jumps (a new goal) is followed smoothly. The owner sets the target from simulation state before each evaluation.
/// </summary>
public sealed class LookAtNode(int bone) : IPoseNode
{
    private Vector3 _look;

    public Vector3? Target { get; set; }

    public float Weight { get; set; }

    public float MaxAngle { get; set; }

    public float TurnRate { get; set; } = 3f;

    public void Reset() => _look = Vector3.Zero;

    public void Apply(Pose pose, in PoseContext context)
    {
        if (Target is not { } target || Weight <= 0f)
            return;
        var forward = pose.Forward(bone);
        var wanted = PoseMath.SafeNormalize(target - pose.Positions[bone], forward);
        _look = _look == Vector3.Zero ? wanted : PoseMath.RotateToward(_look, wanted, TurnRate * context.Dt);
        var angle = MathF.Acos(Math.Clamp(Vector3.Dot(forward, _look), -1f, 1f)) * Weight;
        if (angle < 1e-5f)
            return;
        var axis = Vector3.Cross(forward, _look);
        if (axis.LengthSquared() < 1e-12f)
            return;
        var turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Min(angle, MaxAngle));
        pose.Rotations[bone] = Quaternion.Normalize(turn * pose.Rotations[bone]);
    }
}

/// <summary>
/// Two-bone IK. Pose in: <c>upper</c> position = root joint, <c>lower</c> position = pole hint (where the middle joint
/// should bend toward), <c>end</c> position = target. Pose out: upper and lower span root → middle → end; when the
/// target is out of reach the chain stretches straight toward it and <c>end</c> moves to where it actually reaches.
/// With <see cref="Clearance"/> above zero the knee is terrain-aware: a middle joint that ends up inside the terrain
/// (as a sphere of that radius) swings once around the root-target axis toward the surface normal.
/// </summary>
public sealed class TwoBoneIkNode(int upper, int lower, int end, float upperLength, float lowerLength) : IPoseNode
{
    public float UpperLength { get; set; } = upperLength;

    public float LowerLength { get; set; } = lowerLength;

    /// <summary>Knee collision radius; 0 turns the terrain check off.</summary>
    public float Clearance { get; set; }

    /// <summary>Bone whose up is the body up (the direction the knee test lifts its probe along); used with <see cref="Clearance"/>.</summary>
    public int UpBone { get; set; }

    public void Apply(Pose pose, in PoseContext context)
    {
        var root = pose.Positions[upper];
        var hint = pose.Positions[lower];
        var footRotation = pose.Rotations[end];
        var (middle, reached, bend) = Solve(root, hint, pose.Positions[end], UpperLength, LowerLength);
        if (Clearance > 0f && context.Surface.Pushout(middle, Clearance, pose.UpOf(UpBone), UpperLength, out var normal, out var depth))
            (middle, bend) = ClearKnee(root, reached, middle, bend, normal, depth);
        pose.SetSegment(upper, root, middle, bend);
        pose.SetSegment(lower, middle, reached, bend);
        pose.Positions[end] = reached;
        pose.Rotations[end] = footRotation;
    }

    /// <summary>
    /// Swings a knee that is <paramref name="depth"/> too deep along <paramref name="normal"/> around the root-end axis
    /// (the only freedom a two-bone chain has once root and end are fixed) by the smallest angle that lifts it out,
    /// treating the surface as the plane of the contact; when no angle is enough, as high as the circle allows.
    /// </summary>
    public static (Vector3 Middle, Vector3 Bend) ClearKnee(Vector3 root, Vector3 end, Vector3 middle, Vector3 bend, Vector3 normal, float depth)
    {
        var axis = PoseMath.SafeNormalize(end - root, Vector3.UnitZ);
        var center = root + axis * Vector3.Dot(middle - root, axis);
        var radius = Vector3.Distance(middle, center);
        if (radius < 1e-6f)
            return (middle, bend);
        var u = (middle - center) / radius;
        var w = Vector3.Cross(axis, u);
        var a = Vector3.Dot(normal, u);
        var b = Vector3.Dot(normal, w);
        var amplitude = MathF.Sqrt(a * a + b * b);
        if (amplitude < 1e-6f)
            return (middle, bend);
        // Height gained at angle θ: radius·(a·cosθ + b·sinθ − a) = radius·(amplitude·cos(θ − φ) − a).
        var phi = MathF.Atan2(b, a);
        var needed = (depth / radius + a) / amplitude;
        var theta = phi;
        if (needed < 1f)
        {
            var spread = MathF.Acos(MathF.Max(needed, -1f));
            theta = phi > 0f ? phi - spread : phi + spread;
        }
        var direction = u * MathF.Cos(theta) + w * MathF.Sin(theta);
        return (center + direction * radius, direction);
    }

    /// <summary>Middle joint, reached end point and bend direction of a two-bone chain from <paramref name="root"/> toward <paramref name="target"/>, bending toward <paramref name="hint"/>.</summary>
    public static (Vector3 Middle, Vector3 Reached, Vector3 Bend) Solve(Vector3 root, Vector3 hint, Vector3 target, float upperLength, float lowerLength)
    {
        var toTarget = target - root;
        var distance = toTarget.Length();
        var axis = PoseMath.SafeNormalize(toTarget, Vector3.UnitZ);
        var reach = upperLength + lowerLength;
        var clamped = Math.Clamp(distance, MathF.Abs(upperLength - lowerLength) + 1e-4f, reach - 1e-4f);
        var cosAngle = Math.Clamp((clamped * clamped + upperLength * upperLength - lowerLength * lowerLength) / (2f * clamped * upperLength), -1f, 1f);
        var sinAngle = MathF.Sqrt(1f - cosAngle * cosAngle);
        var pole = hint - root;
        var bend = PoseMath.SafeNormalize(pole - axis * Vector3.Dot(pole, axis), PoseMath.SafeNormalize(Vector3.Cross(axis, Vector3.UnitX), Vector3.UnitY));
        var middle = root + axis * (cosAngle * upperLength) + bend * (sinAngle * upperLength);
        return (middle, root + axis * clamped, bend);
    }
}

/// <summary>
/// Three-bone leg (an insect's coxa, femur, tibia): a fixed-length first segment from the root toward the direction
/// hint, then a two-bone chain from its end. Pose in: <c>coxa</c> position = root, <c>upper</c> position = coxa
/// direction hint, <c>lower</c> position = knee pole hint, <c>end</c> position = target. Pose out: the three bones span
/// root → coxa end → knee → reached end. <see cref="Clearance"/> works as on <see cref="TwoBoneIkNode"/>.
/// </summary>
public sealed class ThreeBoneIkNode(int coxa, int upper, int lower, int end, float coxaLength, float upperLength, float lowerLength) : IPoseNode
{
    public float CoxaLength { get; set; } = coxaLength;

    public float UpperLength { get; set; } = upperLength;

    public float LowerLength { get; set; } = lowerLength;

    public float Clearance { get; set; }

    public int UpBone { get; set; }

    public void Apply(Pose pose, in PoseContext context)
    {
        var root = pose.Positions[coxa];
        var up = pose.UpOf(UpBone);
        var hip = root + PoseMath.SafeNormalize(pose.Positions[upper] - root, up) * CoxaLength;
        var hint = pose.Positions[lower];
        var footRotation = pose.Rotations[end];
        var (middle, reached, bend) = TwoBoneIkNode.Solve(hip, hint, pose.Positions[end], UpperLength, LowerLength);
        if (Clearance > 0f && context.Surface.Pushout(middle, Clearance, up, UpperLength, out var normal, out var depth))
            (middle, bend) = TwoBoneIkNode.ClearKnee(hip, reached, middle, bend, normal, depth);
        pose.SetSegment(coxa, root, hip, up);
        pose.SetSegment(upper, hip, middle, bend);
        pose.SetSegment(lower, middle, reached, bend);
        pose.Positions[end] = reached;
        pose.Rotations[end] = footRotation;
    }
}

/// <summary>
/// Constraint chain (a tail, an antenna, a tongue): point masses hanging from the start of bone
/// <c>bones[0]</c> (the anchor written by earlier nodes), integrated with gravity and damping, each link held at its
/// rest length (follow the leader), bent back toward the straight continuation of the previous link by a stiffness that
/// fades toward the tip, and (with <see cref="Collide"/>) pushed out of the terrain. Pose out: the chain bones span
/// consecutive points. The first link rests along <see cref="RestLocal"/> in <c>parentBone</c>'s frame (x left, y up,
/// z forward). <see cref="Rigid"/> (reduced detail) lays the chain straight along the rest direction with no
/// simulation and no terrain queries.
/// </summary>
public sealed class ChainNode : IPoseNode
{
    private readonly int[] _bones;
    private readonly int _parentBone;
    private readonly Vector3[] _points;
    private readonly Vector3[] _previous;
    private bool _started;

    public ChainNode(int[] bones, int parentBone)
    {
        _bones = bones;
        _parentBone = parentBone;
        _points = new Vector3[bones.Length + 1];
        _previous = new Vector3[bones.Length + 1];
        Radii = new float[bones.Length + 1];
    }

    public float SegmentLength { get; set; }

    /// <summary>Collision radius per point (root first).</summary>
    public float[] Radii { get; }

    /// <summary>0..1 pull toward the straight continuation per iteration at the root.</summary>
    public float Stiffness { get; set; }

    /// <summary>Fraction of velocity kept per simulation tick.</summary>
    public float Damping { get; set; }

    public float Gravity { get; set; }

    /// <summary>Rest direction of the first link in the parent bone's frame; the default hangs straight back.</summary>
    public Vector3 RestLocal { get; set; } = -Vector3.UnitZ;

    public bool Collide { get; set; } = true;

    public bool Rigid { get; set; }

    public ReadOnlySpan<Vector3> Points => _points;

    /// <summary>Forgets the chain's motion; the next evaluation lays it out straight from the anchor again.</summary>
    public void Reset() => _started = false;

    public void Apply(Pose pose, in PoseContext context)
    {
        var anchor = pose.Positions[_bones[0]];
        var rest = Vector3.Transform(RestLocal, pose.Rotations[_parentBone]);
        var up = pose.UpOf(_parentBone);
        var count = _bones.Length;
        _points[0] = anchor;
        if (Rigid)
        {
            for (var i = 1; i <= count; i++)
                _points[i] = anchor + rest * (SegmentLength * i);
            _points.CopyTo(_previous, 0);
            _started = false;
            Write(pose, up);
            return;
        }
        if (!_started)
        {
            for (var i = 1; i <= count; i++)
            {
                _points[i] = anchor + rest * (SegmentLength * i);
                if (Collide && context.Surface.Raycast(_points[i] + Vector3.UnitY, -2f * Vector3.UnitY, out var ground) && ground.Point.Y + Radii[i] > _points[i].Y)
                    _points[i].Y = ground.Point.Y + Radii[i];
            }
            _points.CopyTo(_previous, 0);
            _started = true;
        }
        var steps = Math.Max(1, context.Steps);
        var damping = steps == 1 ? Damping : MathF.Pow(Damping, steps);
        var fall = new Vector3(0f, -Gravity * context.Dt * context.Dt, 0f);
        for (var i = 1; i <= count; i++)
        {
            var velocity = (_points[i] - _previous[i]) * damping;
            _previous[i] = _points[i];
            _points[i] += velocity + fall;
        }
        for (var iteration = 0; iteration < 3; iteration++)
        {
            for (var i = 1; i <= count; i++)
            {
                var direction = i == 1 ? rest : PoseMath.SafeNormalize(_points[i - 1] - _points[i - 2], rest);
                var straight = _points[i - 1] + direction * SegmentLength;
                var stiffness = Stiffness * (1f - 0.75f * (i - 1) / count);
                var bent = Vector3.Lerp(_points[i], straight, stiffness);
                var link = PoseMath.SafeNormalize(bent - _points[i - 1], direction);
                _points[i] = _points[i - 1] + link * SegmentLength;
                if (!Collide)
                    continue;
                // The parent point is outside the terrain, so a link crossing a front face means this point went
                // through it (sphere contacts alone miss points that are already behind a face).
                var corrected = _points[i];
                if (context.Surface.Raycast(_points[i - 1], link * (SegmentLength + Radii[i]), out var crossing))
                    corrected = crossing.Point + crossing.Normal * Radii[i];
                if (context.Surface.Pushout(corrected, Radii[i], up, SegmentLength, out var normal, out var depth))
                    corrected += normal * depth;
                // Move the previous position along with the pushout so a collision stops the point instead of bouncing it.
                _previous[i] += corrected - _points[i];
                _points[i] = corrected;
            }
        }
        Write(pose, up);
    }

    private void Write(Pose pose, Vector3 up)
    {
        for (var i = 0; i < _bones.Length; i++)
            pose.SetSegment(_bones[i], _points[i], _points[i + 1], up);
    }
}
