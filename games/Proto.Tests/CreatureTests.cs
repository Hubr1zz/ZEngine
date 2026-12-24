using System.Globalization;
using System.Numerics;
using ZEngine.Animation;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Shared setup for the S3 creature tests: scene files under games/Proto.Tests/Scenes, body and behavior files from games/Proto/assets.</summary>
internal static class CreatureScenes
{
    public const string Lizard = "games/Proto/assets/creatures/lizard.params";
    public const string Hexapod = "games/Proto/assets/creatures/hexapod.params";
    public const string Snake = "games/Proto/assets/creatures/snake.params";

    public static string Root { get; } = FindRoot();

    public static ParamFile Load(string relative) => ParamFile.Load(Path.Combine(Root, relative));

    /// <summary>The behavior file that goes with body file <paramref name="body"/>.</summary>
    public static string BehaviorOf(string body) => body.Replace("/creatures/", "/behaviors/", StringComparison.Ordinal);

    /// <summary>Component types of the engine modules and the game, as a host registers them.</summary>
    public static ComponentRegistry Registry { get; } = CreateRegistry();

    private static ComponentRegistry CreateRegistry()
    {
        var registry = new ComponentRegistry();
        CoreComponents.Register(registry);
        RenderComponents.Register(registry);
        SimulationComponents.Register(registry);
        AnimationComponents.Register(registry);
        TestGame.Game.RegisterComponents(registry);
        return registry;
    }

    /// <summary>Scene <paramref name="name"/> of the game itself.</summary>
    public static ComposedScene GameScene(string name) => ComposedScene.Load(Path.Combine(Root, TestGame.Game.Scenes[name]), PrefabLibrary.Scan(Registry, Path.Combine(Root, TestGame.Game.AssetRoot)));

    /// <summary>
    /// A test scene; <paramref name="plan"/> replaces the lizard's files (body and behavior). A line of
    /// <paramref name="extra"/> replaces the line of the same key or is added; one starting with <c>-</c> removes every line
    /// that starts with the rest of it.
    /// </summary>
    public static ComposedScene Scene(string scene, string? plan = null, string extra = "")
    {
        var text = File.ReadAllText(Path.Combine(Root, "games", "Proto.Tests", "Scenes", scene + ".scene"));
        if (plan != null)
            text = text.Replace(Lizard, plan, StringComparison.Ordinal).Replace(BehaviorOf(Lizard), BehaviorOf(plan), StringComparison.Ordinal);
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        foreach (var line in extra.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] == '-')
            {
                lines.RemoveAll(existing => existing.StartsWith(line[1..], StringComparison.Ordinal));
                continue;
            }
            var key = line[..(line.IndexOf(" = ", StringComparison.Ordinal) + 3)];
            lines.RemoveAll(existing => existing.StartsWith(key, StringComparison.Ordinal));
            lines.Add(line);
        }
        return ComposedScene.Compose([SceneFile.Parse(string.Join("\n", lines) + "\n", scene + ".scene", Registry)], new PrefabLibrary(Registry));
    }

    /// <summary>Scene lines of one more creature that stands still without a goal or a target.</summary>
    public static string Creature(string name, string body, int order, float x, float z) => string.Create(CultureInfo.InvariantCulture, $"entity.{name}.transform.position = {x} 0 {z}\nentity.{name}.transform.rotation = 0 -90 0\nentity.{name}.creature.plan = {body}\nentity.{name}.creature.order = {order}\nentity.{name}.behavior.source = {BehaviorOf(body)}");

    /// <summary>Scene lines that add a hexapod and a snake, so a crowd has three bodies.</summary>
    public static string MoreBodies => $"{Creature("hexapod", Hexapod, 1, -4f, 1f)}\n{Creature("snake", Snake, 2, -4f, -1f)}";

    /// <summary>Setup plus the body files in plan order (for the rig parameters).</summary>
    public static (ProtoSetup Setup, List<ParamFile> Files) Setup(ComposedScene scene) => (ProtoSetup.FromScene(scene, Load), [.. CreatureSetup.PlanPaths(scene).Select(Load)]);

    public static World NewWorld(string scene, ulong seed = 1, string? plan = null) => Setup(Scene(scene, plan)).Setup.CreateWorld(seed, FixedTimestep.DefaultTickRate);

    public static CreatureAnimator Animator(World world, List<ParamFile> files, AnimationBudgetParams? budget = null)
    {
        var field = world.Field;
        var rigParams = files.Select((file, i) => CreatureRigParams.FromFile(file, field.Plans[i])).ToArray();
        return new CreatureAnimator(field, rigParams, budget ?? AnimationBudgetParams.Unlimited, 1);
    }

    /// <summary>Runs <paramref name="ticks"/> autopilot ticks, posing creature 0 and sampling its metrics after every one.</summary>
    public static (World World, CreatureRig Rig, CreatureMetrics Metrics) Walk(string scene, int ticks, string? plan = null)
    {
        var (setup, files) = Setup(Scene(scene, plan));
        var world = setup.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var animator = Animator(world, files);
        animator.Tick(world.Tick, world.TickSeconds);
        var rig = animator.Rigs[0];
        var metrics = new CreatureMetrics(rig);
        var input = InputFrame.Neutral(TestGame.Layout);
        for (var i = 0; i < ticks; i++)
        {
            world.Step(input);
            animator.Tick(world.Tick, world.TickSeconds);
            metrics.Sample(world.Field.Creatures[0], world.Field.Terrain);
        }
        return (world, rig, metrics);
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("repository root (ZEngine.slnx) not found");
    }
}

/// <summary>
/// S3 metrics as assertions, each bound to a small scene (docs/S3程序化动画.md section 4). Thresholds leave headroom over
/// the measured values recorded there; a failure means the motion got visibly worse, not a rounding change.
/// </summary>
public sealed class CreatureWalkTests
{
    private const float Millimeter = 0.001f;

    [Fact]
    public void LizardWalksBumpyGroundPlantedAndOutOfTheGround()
    {
        var (world, _, metrics) = CreatureScenes.Walk("lizard_bumpy", 900);
        using var _ = world;
        Assert.True(metrics.Distance > 6f, $"walked {metrics.Distance:F2} m");
        Assert.Equal(0, metrics.UnsupportedTicks);
        Assert.True(metrics.MaxStanceSlide < 1f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxPlantedError < 1f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxPenetration < 10f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterBody < 5f * Millimeter, metrics.Summary());
        Assert.True(metrics.RmsJitterBody < 0.5f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterLegs < 100f * Millimeter, metrics.Summary());
        Assert.True(metrics.FootDowns > 100, metrics.Summary());
    }

    [Fact]
    public void LizardWalksAndTurnsOnFlatGroundSmoothly()
    {
        var (world, _, metrics) = CreatureScenes.Walk("lizard_flat", 900);
        using var _ = world;
        Assert.True(world.Brain.Intents[0].GoalsReached >= 1, metrics.Summary());
        Assert.Equal(0, metrics.UnsupportedTicks);
        Assert.True(metrics.MaxStanceSlide < 1f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxPenetration < 10f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterBody < 5f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterLegs < 40f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterChains < 80f * Millimeter, metrics.Summary());
    }

    [Fact]
    public void LizardClimbsTheWallOntoTheBlockTop()
    {
        using var world = CreatureScenes.NewWorld("lizard_wall");
        var lizard = world.Field.Creatures[0];
        var input = InputFrame.Neutral(TestGame.Layout);
        var climbed = false;
        var unsupported = 0;
        for (var i = 0; i < 900 && world.Brain.Intents[0].GoalsReached == 0; i++)
        {
            world.Step(input);
            climbed |= MathF.Abs(lizard.Up.X) > 0.9f;
            if (!lizard.Supported)
                unsupported++;
        }
        Assert.True(climbed, "the lizard never stood on the wall");
        Assert.Equal(1, world.Brain.Intents[0].GoalsReached);
        Assert.True(lizard.Center.Y > 1.1f);
        Assert.True(unsupported < 30, $"{unsupported} unsupported ticks");
    }

    [Fact]
    public void FootEventsAlternatePerLimbAndMatchTheState()
    {
        using var world = CreatureScenes.NewWorld("lizard_bumpy");
        var lizard = world.Field.Creatures[0];
        Span<FootEvent> events = stackalloc FootEvent[lizard.Limbs.Count];
        var planted = new bool[lizard.Limbs.Count];
        for (var limb = 0; limb < planted.Length; limb++)
            planted[limb] = lizard.Limbs.Limbs[limb].Planted;
        var input = InputFrame.Neutral(TestGame.Layout);
        var total = 0;
        for (var i = 0; i < 600; i++)
        {
            world.Step(input);
            var count = CreatureEvents.FootEvents(lizard, events);
            for (var e = 0; e < count; e++)
            {
                var limb = events[e].Limb;
                Assert.NotEqual(planted[limb], events[e].Down);
                Assert.Equal(events[e].Down, lizard.Limbs.Limbs[limb].Planted);
                planted[limb] = events[e].Down;
                total++;
            }
            for (var limb = 0; limb < planted.Length; limb++)
                Assert.Equal(planted[limb], lizard.Limbs.Limbs[limb].Planted);
        }
        Assert.True(total > 100);
    }

    [Fact]
    public void HexapodWalksBumpyGroundWithATripodGait()
    {
        var (world, _, metrics) = CreatureScenes.Walk("lizard_bumpy", 900, CreatureScenes.Hexapod);
        using var _ = world;
        Assert.True(metrics.Distance > 4f, metrics.Summary());
        Assert.Equal(0, metrics.UnsupportedTicks);
        Assert.True(metrics.MaxStanceSlide < 1f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxPenetration < 15f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterBody < 5f * Millimeter, metrics.Summary());
        Assert.True(metrics.FootDowns > 200, metrics.Summary());
    }

    [Fact]
    public void HexapodNeverLiftsTwoNeighborsAtOnce()
    {
        using var world = CreatureScenes.NewWorld("lizard_bumpy", 1, CreatureScenes.Hexapod);
        var insect = world.Field.Creatures[0];
        var input = InputFrame.Neutral(TestGame.Layout);
        var maxAirborne = 0;
        var threeUp = 0;
        for (var i = 0; i < 600; i++)
        {
            world.Step(input);
            var limbs = insect.Limbs.Limbs;
            var airborne = 0;
            for (var limb = 0; limb < limbs.Length; limb++)
            {
                if (limbs[limb].Planted)
                    continue;
                airborne++;
                Assert.True(limbs[limb ^ 1].Planted || limbs[limb].PhaseTicks == 0 || limbs[limb ^ 1].PhaseTicks == 0, $"tick {i}: lateral pair {limb} both up");
            }
            maxAirborne = Math.Max(maxAirborne, airborne);
            if (airborne == 3)
                threeUp++;
        }
        Assert.True(maxAirborne <= 3, $"{maxAirborne} feet up at once");
        Assert.True(threeUp > 0, "never three feet up: no tripod");
    }

    [Fact]
    public void SnakeSlithersOverBumpyGround()
    {
        var (world, rig, metrics) = CreatureScenes.Walk("lizard_bumpy", 900, CreatureScenes.Snake);
        using var _ = world;
        Assert.Equal(0, rig.Plan.LimbCount);
        Assert.True(metrics.Distance > 4f, metrics.Summary());
        Assert.Equal(0, metrics.UnsupportedTicks);
        Assert.True(metrics.MaxPenetration < 15f * Millimeter, metrics.Summary());
        Assert.True(metrics.MaxJitterBody < 5f * Millimeter, metrics.Summary());
    }

    [Fact]
    public void SnakeBodyWeavesSideToSide()
    {
        using var world = CreatureScenes.NewWorld("lizard_flat", 1, CreatureScenes.Snake);
        var snake = world.Field.Creatures[0];
        var input = InputFrame.Neutral(TestGame.Layout);
        var left = float.NegativeInfinity;
        var right = float.PositiveInfinity;
        var turns = 0;
        var lastSign = 0;
        for (var i = 0; i < 300; i++)
        {
            world.Step(input);
            if (i < 120)
                continue;
            // Walking +X along z = 0: the middle chunk swings from side to side (its sideways velocity keeps flipping).
            var z = snake.Chunks[4].Position.Z;
            left = MathF.Max(left, z);
            right = MathF.Min(right, z);
            var sign = Math.Sign(snake.Chunks[4].Velocity.Z);
            if (sign != 0 && lastSign != 0 && sign != lastSign)
                turns++;
            if (sign != 0)
                lastSign = sign;
        }
        Assert.True(left - right > 0.04f, $"middle chunk z range [{right:F3}, {left:F3}]");
        Assert.True(turns >= 4, $"{turns} side changes in 3 s");
    }
}

/// <summary>Determinism of creature worlds (P3): replays, state export round trips, resume, parallel worlds and parallel creatures, the rigs.</summary>
public sealed class CreatureDeterminismTests
{
    private const string Crowd = "entity.crowd.crowd.count = 12\nentity.crowd.crowd.seed = 5\nentity.crowd.crowd.spread = 4";

    [Fact]
    public void SameReplayTwiceGivesTheSameHash()
    {
        using var start = CreatureScenes.NewWorld("lizard_bumpy", 7);
        var inputs = Enumerable.Range(0, 400).Select(tick => SimTestInputs.At(tick, 3)).ToArray();
        var replay = Replay.FromState(TestGame.Game, start.ExportState(), inputs);
        using var first = replay.Run(TestGame.Game);
        using var second = Replay.Parse(TestGame.Game, replay.ToText()).Run(TestGame.Game);
        Assert.Equal(first.ExportState(), second.ExportState());
        Assert.Equal(first.ComputeHash(), second.ComputeHash());
        Assert.Equal(400, first.Tick);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(250)]
    public void ExportImportExportIsIdenticalAndSorted(int ticks)
    {
        using var world = SimTestInputs.Run(CreatureScenes.NewWorld("lizard_wall"), ticks);
        var text = world.ExportState();
        using var imported = TestGame.Import(text);
        Assert.Equal(text, imported.ExportState());
        var keys = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line[..line.IndexOf(" = ", StringComparison.Ordinal)]).ToArray();
        Assert.Equal(keys.Order(StringComparer.Ordinal).ToArray(), keys);
        Assert.Contains("world.modules = placeholder.point,creature.field,proto.brain", text);
        Assert.Contains("plan.0.gait.foot_speed = ", text);
        Assert.Contains("creature.0.limb.3.planted = ", text);
    }

    [Fact]
    public void MixedPlanWorldRoundTrips()
    {
        var scene = CreatureScenes.Scene("lizard_bumpy", extra: $"{CreatureScenes.MoreBodies}\n{Crowd}");
        using var world = SimTestInputs.Run(CreatureScenes.Setup(scene).Setup.CreateWorld(3, FixedTimestep.DefaultTickRate), 120);
        Assert.Equal(15, world.Field.Creatures.Length);
        Assert.Equal(3, world.Field.Creatures.Select(creature => creature.PlanIndex).Distinct().Count());
        var text = world.ExportState();
        using var imported = TestGame.Import(text);
        Assert.Equal(text, imported.ExportState());
        SimTestInputs.Run(world, 60);
        SimTestInputs.Run(imported, 60);
        Assert.Equal(world.ExportState(), imported.ExportState());
    }

    [Fact]
    public void ResumeFromExportedStateMatchesAStraightRun()
    {
        using var straight = SimTestInputs.Run(CreatureScenes.NewWorld("lizard_wall", 5), 600);
        using var half = SimTestInputs.Run(CreatureScenes.NewWorld("lizard_wall", 5), 300);
        using var resumed = SimTestInputs.Run(TestGame.Import(half.ExportState()), 300);
        Assert.Equal(straight.ExportState(), resumed.ExportState());
    }

    [Fact]
    public void ParallelWorldsMatchSequentialRuns()
    {
        ulong[] seeds = [1, 2, 3, 1, 2, 3, 4, 4];
        var sequential = seeds.Select(seed => RunHash(seed)).ToArray();
        var parallel = new ulong[seeds.Length];
        Parallel.For(0, seeds.Length, i => parallel[i] = RunHash(seeds[i]));
        Assert.Equal(sequential, parallel);
        Assert.Equal(sequential[0], sequential[3]);
        Assert.NotEqual(sequential[0], sequential[1]);
    }

    [Fact]
    public void ShardedCreatureStepsMatchASingleThread()
    {
        var scene = CreatureScenes.Scene("lizard_bumpy", extra: $"{CreatureScenes.MoreBodies}\n{Crowd}");
        var setup = CreatureScenes.Setup(scene).Setup;
        string Run(int parallelism)
        {
            using var world = setup.CreateWorld(9, FixedTimestep.DefaultTickRate);
            world.Field.Parallelism = parallelism;
            return SimTestInputs.Run(world, 240).ExportState();
        }
        var single = Run(1);
        Assert.Equal(single, Run(4));
        Assert.Equal(single, Run(13));
    }

    [Fact]
    public void ConcurrentTerrainQueriesAnswerAsASingleThread()
    {
        using var world = CreatureScenes.NewWorld("lizard_wall");
        var collision = world.Field.Collision;
        var rays = Enumerable.Range(0, 4000).Select(i => (Origin: new Vector3(-3f + i % 61 * 0.1f, 2.5f, -2f + i / 61 * 0.06f), Delta: new Vector3(0.3f * MathF.Sin(i), -4f, 0.3f * MathF.Cos(i)))).ToArray();
        var expected = rays.Select(ray => collision.Raycast(ray.Origin, ray.Delta, out var hit) ? hit : default).ToArray();
        var contacts = rays.Select(ray => collision.SphereContact(ray.Origin + ray.Delta * 0.55f, 0.2f, out var normal, out var depth) ? (normal, depth) : default).ToArray();
        var queries = Enumerable.Range(0, 8).Select(_ => collision.CreateQuery()).ToArray();
        var hits = new SurfaceHit[rays.Length];
        var spheres = new (Vector3, float)[rays.Length];
        Parallel.For(0, queries.Length, shard =>
        {
            for (var i = shard; i < rays.Length; i += queries.Length)
            {
                hits[i] = queries[shard].Raycast(rays[i].Origin, rays[i].Delta, out var hit) ? hit : default;
                spheres[i] = queries[shard].SphereContact(rays[i].Origin + rays[i].Delta * 0.55f, 0.2f, out var normal, out var depth) ? (normal, depth) : default;
            }
        });
        Assert.Equal(expected, hits);
        Assert.Equal(contacts, spheres);
    }

    [Fact]
    public void RigPosesAreBitIdenticalAcrossRuns()
    {
        var (worldA, rigA, metricsA) = CreatureScenes.Walk("lizard_flat", 300);
        var (worldB, rigB, metricsB) = CreatureScenes.Walk("lizard_flat", 300);
        using var a = worldA;
        using var b = worldB;
        Assert.Equal(rigA.Current.Positions, rigB.Current.Positions);
        Assert.Equal(rigA.Current.Rotations, rigB.Current.Rotations);
        Assert.Equal(metricsA.Summary(), metricsB.Summary());
    }

    [Fact]
    public void ShardedRigsMatchASingleThreadUnderABudget()
    {
        var scene = CreatureScenes.Scene("lizard_bumpy", extra: $"{CreatureScenes.MoreBodies}\n{Crowd}");
        var budget = new AnimationBudgetParams(120f, 1.5f, 4f);
        List<Vector3[]> Run(int parallelism)
        {
            var (setup, files) = CreatureScenes.Setup(scene);
            using var world = setup.CreateWorld(9, FixedTimestep.DefaultTickRate);
            var animator = CreatureScenes.Animator(world, files, budget);
            animator.Parallelism = parallelism;
            var input = InputFrame.Neutral(TestGame.Layout);
            for (var i = 0; i < 180; i++)
            {
                world.Step(input);
                animator.Tick(world.Tick, world.TickSeconds);
            }
            Assert.Contains(animator.Lods.ToArray(), lod => lod.Interval > 1);
            return [.. animator.Rigs.Select(rig => rig.Current.Positions.ToArray())];
        }
        var single = Run(1);
        var sharded = Run(5);
        for (var i = 0; i < single.Count; i++)
            Assert.Equal(single[i], sharded[i]);
    }

    [Fact]
    public void PlansTravelInTheState()
    {
        using var world = CreatureScenes.NewWorld("lizard_flat");
        var before = world.ComputeHash();
        var faster = world.Field.Plans[0] with { Speed = 1.5f };
        Assert.True(world.Field.SetPlan(0, faster));
        Assert.Equal(faster, world.Field.Creatures[0].Plan);
        Assert.NotEqual(before, world.ComputeHash());
        using var imported = TestGame.Import(world.ExportState());
        Assert.Equal(faster, imported.Field.Creatures[0].Plan);
        Assert.False(world.Field.SetPlan(0, CreaturePlan.FromFile(CreatureScenes.Load(CreatureScenes.Snake))), "a plan with other chunk and limb counts needs a restart");
    }

    [Fact]
    public void BadCreatureStateIsRejected()
    {
        using var world = CreatureScenes.NewWorld("lizard_flat");
        var text = world.ExportState();
        Assert.Throws<FormatException>(() => TestGame.Import(text.Replace("world.modules = placeholder.point,creature.field,proto.brain", "world.modules = placeholder.point,proto.brain", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => TestGame.Import(text + "creature.0.extra = 1\n"));
        Assert.Throws<FormatException>(() => TestGame.Import(text.Replace("creature.0.plan = 0", "creature.0.plan = 1", StringComparison.Ordinal)));
        var withoutLimb = string.Join("\n", text.Split('\n').Where(line => !line.StartsWith("creature.0.limb.0.planted", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => TestGame.Import(withoutLimb));
        var nan = string.Join("\n", text.Split('\n').Select(line => line.StartsWith("creature.0.chunk.1.position.x ", StringComparison.Ordinal) ? "creature.0.chunk.1.position.x = NaN" : line));
        Assert.Throws<FormatException>(() => TestGame.Import(nan));
        var badPlan = string.Join("\n", text.Split('\n').Select(line => line.StartsWith("plan.0.body.constraint.0.b ", StringComparison.Ordinal) ? "plan.0.body.constraint.0.b = 9" : line));
        Assert.Throws<FormatException>(() => TestGame.Import(badPlan));
        var zeroUp = string.Join("\n", text.Split('\n').Select(line => line.StartsWith("creature.0.up.", StringComparison.Ordinal) ? line[..line.IndexOf(" = ", StringComparison.Ordinal)] + " = 0" : line));
        Assert.Throws<FormatException>(() => TestGame.Import(zeroUp));
        Assert.Throws<FormatException>(() => TestGame.Import(text.Replace("intent.creature.0.goals_reached = 0", "intent.creature.0.goals_reached = 2147483647", StringComparison.Ordinal)));
    }

    private static ulong RunHash(ulong seed)
    {
        using var world = SimTestInputs.Run(CreatureScenes.NewWorld("lizard_bumpy", seed), 240, (int)seed);
        return world.ComputeHash();
    }
}

/// <summary>The rigs of a prototype world under a reduced evaluation interval.</summary>
public sealed class CreatureRigIntervalTests
{
    [Fact]
    public void ReducedIntervalRigInterpolatesBetweenEvaluations()
    {
        var (setup, files) = CreatureScenes.Setup(CreatureScenes.Scene("lizard_flat"));
        using var world = setup.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var field = world.Field!;
        var rig = new CreatureRig(CreatureRigParams.FromFile(files[0], field.Plans[0]), field.Plans[0], 1);
        var input = InputFrame.Neutral(TestGame.Layout);
        var lod = new RigLod(RigTier.Full, 4);
        var evaluations = 0;
        var drawn = new Pose(rig.Skeleton.Count);
        var last = Vector3.Zero;
        var largestStep = 0f;
        for (var i = 0; i < 240; i++)
        {
            world.Step(input);
            if (rig.Tick(field.Creatures[0], field.Collision, world.Tick, world.TickSeconds, lod))
                evaluations++;
            for (var frame = 0; frame < 4; frame++)
            {
                rig.Interpolate(world.Tick, frame / 4f, drawn);
                if (i > 8)
                    largestStep = MathF.Max(largestStep, Vector3.Distance(drawn.Positions[0], last));
                last = drawn.Positions[0];
            }
        }
        Assert.InRange(evaluations, 59, 62);
        // 0.9 m/s at 240 frames per second is under 4 mm a frame; a pose held for 4 ticks and then snapping would jump 15 mm.
        Assert.True(largestStep < 0.008f, $"largest drawn step {largestStep * 1000f:F1} mm");
    }
}
