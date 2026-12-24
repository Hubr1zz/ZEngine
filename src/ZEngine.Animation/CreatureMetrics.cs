using System.Globalization;
using System.Numerics;
using System.Text;
using ZEngine.Simulation;

namespace ZEngine.Animation;

/// <summary>
/// Animation quality metrics (<c>docs/离线测试与检查入口.md</c> section 5), sampled once per tick after the rig:
/// <list type="bullet">
/// <item>foot slide: how far the drawn ankle moves while the simulation says the foot is planted (per stance, meters);</item>
/// <item>penetration: deepest overlap of any drawn part (bones sampled as spheres of their radius) with the terrain,
/// measured on the analytic terrain, not through the collision library;</item>
/// <item>jitter: high-frequency residual of bone end points, |p(t) − mean of p over t±2 ticks|; smooth motion, even
/// accelerating, stays near zero, tick-to-tick shaking does not.</item>
/// </list>
/// </summary>
public sealed class CreatureMetrics
{
    private const int Window = 5;

    /// <summary>Jitter is not sampled in the first second: the tail drops from its straight start pose onto the ground.</summary>
    public const int WarmupTicks = 60;

    private readonly CreatureRig _rig;
    private readonly Vector3[] _lastAnkle;
    private readonly float[] _stanceSlide;
    private readonly bool[] _wasPlanted;
    private readonly Vector3[][] _history;
    private int _samples;
    private Vector3 _lastCenter;
    private double _jitterSquares;
    private long _jitterCount;

    /// <summary>Metrics for the creature <paramref name="rig"/> draws (one rig, one creature; the rig must stay the same object).</summary>
    public CreatureMetrics(CreatureRig rig)
    {
        _rig = rig;
        Skeleton = rig.Skeleton;
        var limbs = rig.Plan.LimbCount;
        _lastAnkle = new Vector3[limbs];
        _stanceSlide = new float[limbs];
        _wasPlanted = new bool[limbs];
        _history = new Vector3[Window][];
        for (var i = 0; i < Window; i++)
            _history[i] = new Vector3[Skeleton.Count];
    }

    public Skeleton Skeleton { get; }

    public int Ticks { get; private set; }

    public int Stances { get; private set; }

    public float MaxStanceSlide { get; private set; }

    public float TotalSlide { get; private set; }

    /// <summary>Largest distance between a planted foot's drawn ankle and its target (an IK that cannot reach).</summary>
    public float MaxPlantedError { get; private set; }

    public float MaxPenetration { get; private set; }

    public string MaxPenetrationBone { get; private set; } = "-";

    public float MaxJitterBody { get; private set; }

    public float MaxJitterLegs { get; private set; }

    public float MaxJitterChains { get; private set; }

    /// <summary>Bone and tick of the largest jitter residual of any group (for debugging).</summary>
    public string MaxJitterAt { get; private set; } = "-";

    private float _maxJitterAny;

    public string MaxJitterLegsAt { get; private set; } = "-";

    public string MaxJitterBodyAt { get; private set; } = "-";

    public float RmsJitterBody => _jitterCount == 0 ? 0f : (float)Math.Sqrt(_jitterSquares / _jitterCount);

    public float Distance { get; private set; }

    public int FootDowns { get; private set; }

    public int FootUps { get; private set; }

    /// <summary>Ticks during which the body had no support (falling).</summary>
    public int UnsupportedTicks { get; private set; }

    /// <summary>Samples one tick; call after the rig was ticked at full detail, interval 1.</summary>
    public void Sample(Creature creature, Terrain terrain)
    {
        var rig = _rig;
        var pose = rig.Current;
        Ticks++;
        var center = creature.Center;
        if (Ticks > 1)
            Distance += Vector3.Distance(center, _lastCenter);
        _lastCenter = center;
        if (!creature.Supported)
            UnsupportedTicks++;

        Span<FootEvent> events = stackalloc FootEvent[Math.Max(1, creature.Limbs.Count)];
        var count = CreatureEvents.FootEvents(creature, events);
        for (var i = 0; i < count; i++)
        {
            if (events[i].Down)
                FootDowns++;
            else
                FootUps++;
        }

        SampleSlide(creature, rig);
        SamplePenetration(terrain, creature, pose);
        SampleJitter(pose);
    }

    public string Summary()
    {
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"ticks {Ticks}, distance {Distance:F2} m, foot downs {FootDowns}, ups {FootUps}, unsupported ticks {UnsupportedTicks}\n");
        builder.Append(CultureInfo.InvariantCulture, $"foot slide: max per stance {MaxStanceSlide * 1000f:F2} mm, total {TotalSlide * 1000f:F2} mm over {Stances} stances, max planted IK error {MaxPlantedError * 1000f:F2} mm\n");
        builder.Append(CultureInfo.InvariantCulture, $"penetration: max {MaxPenetration * 1000f:F2} mm ({MaxPenetrationBone})\n");
        builder.Append(CultureInfo.InvariantCulture, $"jitter: body max {MaxJitterBody * 1000f:F2} mm ({MaxJitterBodyAt}) rms {RmsJitterBody * 1000f:F3} mm, legs max {MaxJitterLegs * 1000f:F2} mm ({MaxJitterLegsAt}), chains max {MaxJitterChains * 1000f:F2} mm (largest: {MaxJitterAt})\n");
        return builder.ToString();
    }

    private void SampleSlide(Creature creature, CreatureRig rig)
    {
        var legs = creature.Limbs.Limbs;
        for (var leg = 0; leg < legs.Length; leg++)
        {
            var ankle = rig.Current.Positions[rig.FootBone(leg)];
            var planted = legs[leg].Planted;
            if (planted)
                MaxPlantedError = MathF.Max(MaxPlantedError, Vector3.Distance(ankle, rig.FootTarget(leg)));
            if (planted && _wasPlanted[leg] && legs[leg].PhaseTicks > 0)
            {
                var step = Vector3.Distance(ankle, _lastAnkle[leg]);
                _stanceSlide[leg] += step;
                TotalSlide += step;
                MaxStanceSlide = MathF.Max(MaxStanceSlide, _stanceSlide[leg]);
            }
            if (planted && (!_wasPlanted[leg] || legs[leg].PhaseTicks == 0))
            {
                _stanceSlide[leg] = 0f;
                Stances++;
            }
            _wasPlanted[leg] = planted;
            _lastAnkle[leg] = ankle;
        }
    }

    private void SamplePenetration(Terrain terrain, Creature creature, Pose pose)
    {
        for (var i = 0; i < creature.Chunks.Length; i++)
            Check(terrain, creature.Chunks[i].Position, creature.Plan.Chunks[i].Radius, $"chunk.{i}");
        for (var bone = 0; bone < pose.Count; bone++)
        {
            var radius = Skeleton.Bones[bone].Radius;
            var start = pose.Positions[bone];
            var end = pose.End(bone);
            var name = Skeleton.Bones[bone].Name;
            Check(terrain, start, radius, name);
            Check(terrain, (start + end) * 0.5f, radius, name);
            Check(terrain, end, radius, name);
        }
    }

    private void Check(Terrain terrain, Vector3 point, float radius, string name)
    {
        var depth = radius - terrain.SignedDistance(point);
        if (depth <= MaxPenetration)
            return;
        MaxPenetration = depth;
        MaxPenetrationBone = name;
    }

    private void SampleJitter(Pose pose)
    {
        var slot = _samples % Window;
        for (var bone = 0; bone < pose.Count; bone++)
            _history[slot][bone] = pose.End(bone);
        _samples++;
        if (_samples < Window || Ticks <= WarmupTicks)
            return;
        var center = _history[(_samples - 3) % Window];
        for (var bone = 0; bone < pose.Count; bone++)
        {
            var mean = Vector3.Zero;
            for (var i = 0; i < Window; i++)
                mean += _history[i][bone];
            var residual = Vector3.Distance(center[bone], mean / Window);
            if (residual > _maxJitterAny)
            {
                _maxJitterAny = residual;
                MaxJitterAt = $"{Skeleton.Bones[bone].Name} at tick {Ticks - 2}";
            }
            var group = _rig.Group(bone);
            if (group == BoneGroup.Body)
            {
                if (residual > MaxJitterBody)
                    MaxJitterBodyAt = $"{Skeleton.Bones[bone].Name} at tick {Ticks - 2}";
                MaxJitterBody = MathF.Max(MaxJitterBody, residual);
                _jitterSquares += residual * residual;
                _jitterCount++;
            }
            else if (group == BoneGroup.Limb)
            {
                if (residual > MaxJitterLegs)
                    MaxJitterLegsAt = $"{Skeleton.Bones[bone].Name} at tick {Ticks - 2}";
                MaxJitterLegs = MathF.Max(MaxJitterLegs, residual);
            }
            else
            {
                MaxJitterChains = MathF.Max(MaxJitterChains, residual);
            }
        }
    }
}
