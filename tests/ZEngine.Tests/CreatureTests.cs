using System.Numerics;
using ZEngine.Animation;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Body plans in files: strict reading, validation, state round trip.</summary>
public sealed class CreaturePlanTests
{
    [Theory]
    [InlineData(EngineScenes.LizardFile)]
    [InlineData(EngineScenes.HexapodFile)]
    [InlineData(EngineScenes.SnakeFile)]
    public void PlansReadAndRoundTripThroughTheirStateText(string path)
    {
        var file = EngineScenes.Load(path);
        var plan = CreaturePlan.FromFile(file);
        _ = CreatureRigParams.FromFile(file, plan);
        Assert.True(ParamFile.TryParse(plan.ToText(), out var text, out _));
        Assert.Equal(plan, CreaturePlan.Read(new ParamReader(text), ""));
    }

    [Theory]
    [InlineData("creature.body.constraint.0.b = 2", "creature.body.constraint.0.b = 3")]
    [InlineData("creature.body.constraint.0.b = 2", "creature.body.constraint.0.b = 0")]
    [InlineData("creature.gait.rule = neighbors", "creature.gait.rule = gallop")]
    [InlineData("creature.limb.pair.0.chunk = 1", "creature.limb.pair.0.chunk = 7")]
    [InlineData("creature.body.chunk.1.link = 0.24", "creature.body.chunk.1.link = 0")]
    [InlineData("creature.body.frame_back = 2", "creature.body.frame_back = 0")]
    [InlineData("creature.name = lizard", "creature.name = two words")]
    [InlineData("creature.move.speed = 0.9", "creature.move.speed = NaN")]
    [InlineData("creature.body.drag = 1", "creature.body.drag = -60")]
    [InlineData("creature.move.undulation_wavelength = 1", "creature.move.undulation_wavelength = 0.001")]
    [InlineData("creature.name = lizard", "creature.name = lizard\ncreature.limb.pair.5.upper = 0.1")]
    public void BadPlansAreRejected(string line, string replacement)
    {
        var text = File.ReadAllText(Path.Combine(EngineScenes.Root, EngineScenes.LizardFile)).Replace(line, replacement, StringComparison.Ordinal);
        Assert.Contains(replacement, text);
        if (!ParamFile.TryParse(text, out var file, out _))
            return;
        Assert.Throws<FormatException>(() => CreaturePlan.FromFile(file));
    }

    [Fact]
    public void UnknownAnimationKeysAreRejected()
    {
        var text = File.ReadAllText(Path.Combine(EngineScenes.Root, EngineScenes.SnakeFile)) + "\ncreature.anim.knee_out = 0.5\n";
        Assert.True(ParamFile.TryParse(text, out var file, out _));
        Assert.Throws<FormatException>(() => CreatureRigParams.FromFile(file, CreaturePlan.FromFile(file)));
    }
}

/// <summary>Significance and budget scheduling (pure functions of distances and cost estimates).</summary>
public sealed class AnimationBudgetTests
{
    private static RigLod[] Allocate(float[] distances, float budget, float full = 40f, float reduced = 10f, float fullDistance = 3f, float visibleDistance = 10f)
    {
        var result = new RigLod[distances.Length];
        var fullCost = Enumerable.Repeat(full, distances.Length).ToArray();
        var reducedCost = Enumerable.Repeat(reduced, distances.Length).ToArray();
        AnimationBudget.Allocate(distances, fullCost, reducedCost, new AnimationBudgetParams(budget, fullDistance, visibleDistance), 0, result, new int[distances.Length]);
        return result;
    }

    [Fact]
    public void AmpleBudgetEvaluatesEveryVisibleRigEveryTick()
    {
        var lods = Allocate([0f, 1f, 5f, 20f], 1000f);
        Assert.Equal([new RigLod(RigTier.Full, 1), new RigLod(RigTier.Full, 1), new RigLod(RigTier.Reduced, 1)], lods[..3]);
        Assert.Equal(RigTier.Hidden, lods[3].Tier);
    }

    [Fact]
    public void TightBudgetGivesLongerIntervalsToLessSignificantRigs()
    {
        float[] distances = [0f, 2.5f, 0.5f, 1f, 2f, 1.5f];
        var lods = Allocate(distances, 100f);
        Assert.Equal(1, lods[0].Interval);
        var byDistance = Enumerable.Range(0, distances.Length).OrderBy(i => distances[i]).Select(i => lods[i].Interval).ToArray();
        Assert.Equal(byDistance.Order().ToArray(), byDistance);
        Assert.True(lods.Sum(lod => 40f / lod.Interval) <= 100f);
    }

    [Fact]
    public void OverBudgetDemotesTheFarthestToReducedDetail()
    {
        var distances = Enumerable.Range(0, 40).Select(i => i * 0.05f).ToArray();
        var lods = Allocate(distances, 120f);
        Assert.Equal(RigTier.Full, lods[0].Tier);
        Assert.Equal(RigTier.Full, lods[1].Tier);
        Assert.Equal(RigTier.Reduced, lods[^1].Tier);
        var firstReduced = Array.FindIndex(lods, lod => lod.Tier == RigTier.Reduced);
        Assert.All(lods[firstReduced..], lod => Assert.Equal(RigTier.Reduced, lod.Tier));
        Assert.True(lods.Sum(lod => (lod.Tier == RigTier.Full ? 40f : 10f) / lod.Interval) <= 120f);
    }
}

/// <summary>Pose nodes in isolation (P2: pose in, pose out).</summary>
public sealed class PoseNodeTests
{
    private sealed class NoSurface : ISurfaceQuery
    {
        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = default;
            return false;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            return false;
        }
    }

    /// <summary>The half space y &lt; 0 is solid.</summary>
    private sealed class Floor : ISurfaceQuery
    {
        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = default;
            if (origin.Y < 0f || origin.Y + delta.Y >= 0f)
                return false;
            var t = origin.Y / -delta.Y;
            hit = new SurfaceHit(origin + delta * t, Vector3.UnitY, t);
            return true;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = Vector3.UnitY;
            depth = radius - center.Y;
            return depth > 0f && center.Y > 0f;
        }
    }

    private static PoseContext Context(ISurfaceQuery? surface = null) => new(1f / 60f, 0, surface ?? new NoSurface());

    [Fact]
    public void TwoBoneIkReachesTargetsInRangeAndBendsTowardThePole()
    {
        var pose = new Pose(3);
        var ik = new TwoBoneIkNode(0, 1, 2, 0.3f, 0.3f);
        pose.Positions[0] = Vector3.Zero;
        pose.Positions[1] = new Vector3(0f, 0f, 1f);
        pose.Positions[2] = new Vector3(0f, -0.4f, 0f);
        ik.Apply(pose, Context());
        Assert.True(Vector3.Distance(pose.End(1), new Vector3(0f, -0.4f, 0f)) < 1e-4f);
        Assert.True(MathF.Abs(pose.Lengths[0] - 0.3f) < 1e-4f);
        Assert.True(pose.End(0).Z > 0.1f, "the middle joint bends toward the pole hint");

        pose.Positions[0] = Vector3.Zero;
        pose.Positions[1] = new Vector3(0f, 0f, 1f);
        pose.Positions[2] = new Vector3(0f, -2f, 0f);
        ik.Apply(pose, Context());
        Assert.True(pose.Positions[2].Length() < 0.6f + 1e-3f, "an unreachable target is clamped to the leg length");
    }

    [Fact]
    public void TerrainAwareKneeSwingsOutOfTheFloor()
    {
        var pose = new Pose(3);
        var ik = new TwoBoneIkNode(0, 1, 2, 0.2f, 0.2f) { Clearance = 0.02f };
        // Hip just above the floor, foot ahead on it, pole pointing down: the plain solution puts the knee underground.
        pose.Positions[0] = new Vector3(0f, 0.05f, 0f);
        pose.Positions[1] = new Vector3(0f, -1f, 0.1f);
        pose.Positions[2] = new Vector3(0f, 0.02f, 0.3f);
        ik.Apply(pose, Context(new Floor()));
        Assert.True(pose.End(0).Y > 0f, $"knee at y = {pose.End(0).Y:F3}");
        Assert.True(Vector3.Distance(pose.End(1), new Vector3(0f, 0.02f, 0.3f)) < 1e-4f, "the foot still reaches its target");
    }

    [Fact]
    public void ThreeBoneIkKeepsTheCoxaAndReachesTheTarget()
    {
        var pose = new Pose(4);
        var ik = new ThreeBoneIkNode(0, 1, 2, 3, 0.05f, 0.2f, 0.2f);
        pose.Positions[0] = Vector3.Zero;
        pose.Positions[1] = new Vector3(1f, 0f, 0f);
        pose.Positions[2] = new Vector3(0.1f, 1f, 0f);
        pose.Positions[3] = new Vector3(0.3f, -0.15f, 0f);
        ik.Apply(pose, Context());
        Assert.True(Vector3.Distance(pose.End(0), new Vector3(0.05f, 0f, 0f)) < 1e-4f, "coxa points along its hint");
        Assert.True(Vector3.Distance(pose.End(2), new Vector3(0.3f, -0.15f, 0f)) < 1e-4f);
        Assert.True(pose.End(1).Y > 0f, "the knee bends up toward its pole");
    }

    [Fact]
    public void LookAtTurnsTowardTheTargetWithinItsLimit()
    {
        var pose = new Pose(1);
        var look = new LookAtNode(0) { Target = new Vector3(1f, 0f, 0f), Weight = 1f, MaxAngle = 0.3f };
        look.Apply(pose, Context());
        var angle = MathF.Acos(Vector3.Dot(pose.Forward(0), Vector3.UnitZ));
        Assert.True(MathF.Abs(angle - 0.3f) < 1e-4f, $"turned {angle:F4} rad");
        Assert.True(pose.Forward(0).X > 0f);
    }

    [Fact]
    public void SpringSettlesOnItsTarget()
    {
        var pose = new Pose(1);
        var spring = new SpringNode(0, 3f, 1f);
        spring.Apply(pose, Context());
        var turned = PoseMath.LookRotation(Vector3.UnitX, Vector3.UnitY);
        pose.Rotations[0] = turned;
        spring.Apply(pose, Context());
        Assert.True(Vector3.Dot(pose.Forward(0), Vector3.UnitZ) > 0.9f, "the spring lags right after the jump");
        for (var i = 0; i < 180; i++)
        {
            pose.Rotations[0] = turned;
            spring.Apply(pose, Context());
        }
        Assert.True(Vector3.Dot(pose.Forward(0), Vector3.UnitX) > 0.999f);
    }

    [Fact]
    public void SpringStaysStableAtEightTickSteps()
    {
        var pose = new Pose(1);
        var spring = new SpringNode(0, 4f, 0.8f);
        var context = new PoseContext(8f / 60f, 0, new NoSurface(), 8);
        spring.Apply(pose, context);
        var turned = PoseMath.LookRotation(Vector3.UnitX, Vector3.UnitY);
        for (var i = 0; i < 30; i++)
        {
            pose.Rotations[0] = turned;
            spring.Apply(pose, context);
        }
        Assert.True(Vector3.Dot(pose.Forward(0), Vector3.UnitX) > 0.999f);
    }

    [Fact]
    public void ChainKeepsItsSegmentLengths()
    {
        var pose = new Pose(4);
        var chain = new ChainNode([1, 2, 3], 0) { SegmentLength = 0.1f, Stiffness = 0.3f, Damping = 0.9f, Gravity = 9.81f };
        for (var tick = 0; tick < 120; tick++)
        {
            pose.SetSegment(0, new Vector3(tick * 0.01f, 1f, 0f), new Vector3(tick * 0.01f + 0.2f, 1f, 0f), Vector3.UnitY);
            pose.Positions[1] = pose.Positions[0];
            chain.Apply(pose, Context());
        }
        for (var bone = 1; bone <= 3; bone++)
            Assert.True(MathF.Abs(pose.Lengths[bone] - 0.1f) < 1e-4f);
        Assert.True(chain.Points[3].Y < 1f, "the free chain sags under gravity");
    }

    [Fact]
    public void RigidChainLiesAlongItsRestDirection()
    {
        var pose = new Pose(3);
        var chain = new ChainNode([1, 2], 0) { SegmentLength = 0.1f, Rigid = true, RestLocal = Vector3.Normalize(new Vector3(1f, 1f, 0f)) };
        pose.SetSegment(0, Vector3.Zero, new Vector3(0f, 0f, 0.2f), Vector3.UnitY);
        pose.Positions[1] = Vector3.Zero;
        chain.Apply(pose, Context());
        var expected = Vector3.Normalize(new Vector3(1f, 1f, 0f)) * 0.2f;
        Assert.True(Vector3.Distance(chain.Points[2], expected) < 1e-5f, $"tip at {chain.Points[2]}");
    }
}
