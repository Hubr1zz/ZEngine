using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Shared setup for the S8 navigation tests (docs/S8攀爬导航.md): the room scene and variations of it.</summary>
internal static class NavScenes
{
    /// <summary>The room with a second lizard (creature 1) that chases creature 0; creature 0 follows the input or its autopilot.</summary>
    public static string Chase => $"-entity.lizard.chaser.\n{CreatureScenes.Creature("hunter", CreatureScenes.Lizard, 1, -4.5f, -2f)}\nentity.hunter.chaser.target = entity.lizard";

    /// <summary>Scene lines of the lizard's autopilot goals.</summary>
    public static string Goals(params (float X, float Z)[] goals) => string.Join("\n", goals.Select((goal, i) => string.Create(CultureInfo.InvariantCulture, $"entity.goal_{i}.transform.position = {goal.X} 0 {goal.Z}\nentity.goal_{i}.goal.creature = entity.lizard\nentity.goal_{i}.goal.order = {i}")));

    /// <summary>The room scene with <paramref name="extra"/> lines changed (<see cref="CreatureScenes.Scene"/>).</summary>
    public static World Room(string extra = "", ulong seed = 1, Func<ProtoSetup, ProtoSetup>? adjust = null)
    {
        var setup = CreatureScenes.Setup(CreatureScenes.Scene("nav_room", extra: extra)).Setup;
        if (adjust != null)
            setup = adjust(setup);
        return setup.CreateWorld(seed, FixedTimestep.DefaultTickRate);
    }

    public static CreaturePlan Lizard => CreaturePlan.FromFile(CreatureScenes.Load(CreatureScenes.Lizard));

    public static Behavior LizardBehavior => Behavior.FromFile(CreatureScenes.Load(CreatureScenes.BehaviorOf(CreatureScenes.Lizard)), "lizard");

    /// <summary>A body that only walks on ground: no walls, no ceilings.</summary>
    public static CreaturePlan Walker(bool requireReturn = false) => Lizard with
    {
        NavSurfaceUse = [NavUse.Allowed, NavUse.Forbidden, NavUse.Forbidden],
        NavRequireReturn = requireReturn,
    };

    /// <summary>Flat ground with a 3 x 2 x 3 m platform at the origin; the creature starts on top, its goal is on the ground beside it.</summary>
    public static ProtoSetup Platform(CreaturePlan plan)
    {
        var terrain = new TerrainDesc { Seed = 1, Size = 10f, Cell = 0.5f, Blocks = [new TerrainBlock(new Vector3(0f, 1f, 0f), new Vector3(3f, 2f, 3f))] };
        var nav = new NavSetup(new NavBuildParams(), new NavBudgetParams(100000, 100000, 100000), []);
        var field = new CreatureSetup(terrain, [plan], [new CreatureSpawn(0, Vector2.Zero, 0f)], nav);
        return new ProtoSetup(field, [LizardBehavior], [[]], [new ChaseAgentSetup(0, -1, new Vector3(3f, 0f, 0f))]);
    }
}

/// <summary>A chaser on the platform whose goal is on the ground it cannot get to (no drops in phase 1).</summary>
public sealed class NavPlatformTests
{
    [Fact]
    public void ACreatureThatMustReturnRefusesAGoalItCannotComeBackFrom()
    {
        using var free = NavScenes.Platform(NavScenes.Walker()).CreateWorld(1, FixedTimestep.DefaultTickRate);
        using var careful = NavScenes.Platform(NavScenes.Walker(true)).CreateWorld(1, FixedTimestep.DefaultTickRate);
        var input = InputFrame.Neutral(TestGame.Layout);
        for (var i = 0; i < 30; i++)
        {
            free.Step(input);
            careful.Step(input);
        }
        // The free one searches for a way (and finds none); the careful one knows beforehand and does not search at all.
        Assert.False(free.Brain.Agents[0].GoalNode.IsNone);
        Assert.Equal(free.Brain.Agents[0].GoalNode, free.Nav.Walkers[0].Field.Goal);
        Assert.True(free.Nav.Walkers[0].Field.Pops > 100 && free.Nav.Walkers[0].Field.Exhausted);
        Assert.True(careful.Nav.Walkers[0].Field.Goal.IsNone);
        Assert.Equal(Vector3.Zero, free.Field.Creatures[0].Wish);
        Assert.Equal(Vector3.Zero, careful.Field.Creatures[0].Wish);
        // A climber goes down the side of the platform.
        using var climber = NavScenes.Platform(NavScenes.Lizard with { NavRequireReturn = true }).CreateWorld(1, FixedTimestep.DefaultTickRate);
        for (var i = 0; i < 30; i++)
            climber.Step(input);
        Assert.True(climber.Field.Creatures[0].Wish.Length() > 0.9f);
    }
}

/// <summary>The S8 acceptance scenes: a climbing creature finding its way, chasing, and guessing.</summary>
public sealed class NavBehaviorTests(ITestOutputHelper output)
{
    [Fact]
    public void ClimberReachesTheCeilingGoalAcrossFloorWallAndCeiling()
    {
        using var world = NavScenes.Room();
        var nav = world.Nav;
        var agent = world.Brain.Agents[0];
        var walker = nav.Walkers[0];
        var lizard = world.Field.Creatures[0];
        var input = InputFrame.Neutral(TestGame.Layout);
        var visited = new List<SurfaceClass>();
        var unsupported = 0;
        for (var i = 0; i < 2400 && !agent.Arrived; i++)
        {
            world.Step(input);
            if (!lizard.Supported)
                unsupported++;
            if (!walker.At.IsNone && (visited.Count == 0 || visited[^1] != nav.Graph.Class(walker.At)))
                visited.Add(nav.Graph.Class(walker.At));
        }
        output.WriteLine($"arrived at tick {world.Tick}, head {lizard.Chunks[0].Position}, up {lizard.Up}, unsupported {unsupported}, surfaces {string.Join(" > ", visited)}");
        Assert.True(agent.Arrived, $"not there after {world.Tick} ticks: head {lizard.Chunks[0].Position}");
        Assert.Equal([SurfaceClass.Ground, SurfaceClass.Wall, SurfaceClass.Ceiling], visited);
        Assert.True(lizard.Up.Y < -0.95f, "it should hang from the ceiling");
        Assert.True(lizard.Supported);
        Assert.InRange(lizard.Chunks[0].Position.Y, 1.75f, 1.95f);
        Assert.True(Vector3.Distance(lizard.Chunks[0].Position, nav.Graph.Position(agent.GoalNode)) < world.Brain.Behaviors[0].GoalRadius);
        Assert.True(unsupported < 30, $"{unsupported} unsupported ticks");
        // It stays there.
        for (var i = 0; i < 120; i++)
            world.Step(input);
        Assert.True(agent.Arrived && lizard.Supported && lizard.Chunks[0].Position.Y > 1.75f);
    }

    [Fact]
    public void MovingTargetIsChasedWithoutWaitingForTheSearch()
    {
        // A budget so small that every new search takes several ticks to reach the chaser.
        using var world = NavScenes.Room($"{NavScenes.Chase}\nentity.terrain.navigation.budget_expansions = 3\nentity.terrain.navigation.budget_urgent = 3\nentity.terrain.navigation.budget_background = 3\n{NavScenes.Goals((-4f, 3f), (0f, 4.5f), (4.5f, 2f))}");
        var field = world.Field;
        var nav = world.Nav;
        var agent = world.Brain.Agents[0];
        var walker = nav.Walkers[0];
        var (target, chaser) = (field.Creatures[0], field.Creatures[1]);
        var input = InputFrame.Neutral(TestGame.Layout);
        var generations = 0;
        var covered = false;
        var stalled = 0;
        var walkedOnOldField = 0;
        var searching = 0;
        var traveled = 0f;
        var moving = 0;
        var closest = float.MaxValue;
        var lastGoal = NavNode.None;
        for (var i = 0; i < 1500; i++)
        {
            var before = chaser.Chunks[0].Position;
            world.Step(input);
            Assert.True(nav.Granted <= nav.Budget.Expansions);
            if (walker.Field.Goal != lastGoal)
                generations++;
            lastGoal = walker.Field.Goal;
            covered |= walker.Field.Covers(walker.At);
            closest = MathF.Min(closest, Vector3.Distance(target.Center, chaser.Center));
            if (!covered || agent.Arrived)
                continue;
            moving++;
            traveled += Vector3.Distance(before, chaser.Chunks[0].Position);
            var wishing = chaser.Wish.Length() > 0.9f;
            if (!wishing)
                stalled++;
            if (walker.Field.Current(walker.At))
                continue;
            searching++;
            if (wishing)
                walkedOnOldField++;
        }
        output.WriteLine($"generations {generations}, ticks moving {moving}, stalled {stalled}, ticks with the search still on its way {searching} (walking in {walkedOnOldField}), traveled {traveled:F2} m, closest {closest:F2} m");
        Assert.True(generations > 20, $"the goal should move often, {generations} generations");
        Assert.True(searching > 100, "the budget should make searches span ticks");
        Assert.Equal(searching, walkedOnOldField);
        Assert.Equal(0, stalled);
        Assert.True(traveled > moving * world.TickSeconds * 0.35f, $"traveled {traveled:F2} m in {moving} ticks");
        Assert.True(closest < 1f, $"never got closer than {closest:F2} m");
    }

    [Fact]
    public void AWideChaserFollowsASmallTargetFromAGridOfItsOwn()
    {
        using var world = NavScenes.Room($"{NavScenes.Chase}\nentity.coarse.navigation_grid.name = big\nentity.coarse.navigation_grid.cell = 0.5\n{NavScenes.Goals((-4f, 3f), (0f, 4.5f), (4.5f, 2f))}", 1, WideHunter);
        var nav = world.Nav;
        var (target, chaser) = (world.Field.Creatures[0], world.Field.Creatures[1]);
        Assert.Equal(["main", "big"], [nav.GridOf(target.PlanIndex).Name, nav.GridOf(chaser.PlanIndex).Name]);
        var closest = float.MaxValue;
        for (var i = 0; i < 1500; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            closest = MathF.Min(closest, Vector3.Distance(target.Center, chaser.Center));
            var goal = nav.Walkers[0].Field.Goal;
            Assert.True(goal.IsNone || nav.GridOf(chaser.PlanIndex).Graph.Contains(goal));
        }
        Assert.True(closest < 1.2f, $"never got closer than {closest:F2} m");
        var text = world.ExportState();
        using var imported = TestGame.Import(text);
        Assert.Equal(text, imported.ExportState());
    }

    // The hunter gets a body plan of its own: the lizard's, 0.8 m in radius for the navigation, on the grid "big".
    private static ProtoSetup WideHunter(ProtoSetup setup)
    {
        var plans = setup.Field.Plans;
        var spawns = setup.Field.Spawns;
        return setup with
        {
            Field = setup.Field with { Plans = plans.Add(plans[0] with { Name = "wide", NavRadius = 0.8f, NavGrid = "big" }), Spawns = spawns.SetItem(1, spawns[1] with { Plan = plans.Length }) },
            Behaviors = setup.Behaviors.Add(setup.Behaviors[0]),
        };
    }

    [Fact]
    public void LostTargetBecomesGhostsThatSpreadAlongSurfacesAndVanishWhereSeen()
    {
        // The target (creature 0) climbs over a 1.5 m wall and walks off behind it; the chaser starts 2 m behind.
        var scene = $"{NavScenes.Chase}\n-entity.wall_ceiling.\nentity.wall.transform.position = 0 0.75 0\nentity.wall.terrain_block.size = 0.5 1.5 8\n"
            + $"entity.lizard.transform.position = -1.5 0 0\nentity.hunter.transform.position = -4 0 0\n{NavScenes.Goals((1.5f, 0f), (4f, 3f))}";
        using var world = NavScenes.Room(scene);
        var field = world.Field;
        var graph = world.Nav.Graph;
        var tracker = world.Brain.Agents[0].Tracker!;
        var chaser = field.Creatures[1];
        var plan = world.Brain.Behaviors[chaser.PlanIndex];
        var input = InputFrame.Neutral(TestGame.Layout);
        var previous = new List<NavNode>();
        var (lostTicks, mostGhosts, onWalls, sightClears, spreads) = (0, 0, 0, 0, 0);
        var seenAgain = false;
        for (var i = 0; i < 1500; i++)
        {
            var eye = chaser.Chunks[0].Position + chaser.Up * plan.EyeHeight;
            var clearedBefore = tracker.Cleared.Where(entry => entry.Until > world.Tick).Select(entry => entry.Node).ToHashSet();
            world.Step(input);
            if (tracker.Visible)
            {
                Assert.Empty(tracker.Ghosts);
                seenAgain |= lostTicks > 0;
                previous.Clear();
                continue;
            }
            if (tracker.LastSeen.IsNone)
                continue;
            lostTicks++;
            Assert.Equal(tracker.Ghosts.Count, tracker.Ghosts.Distinct().Count());
            Assert.True(tracker.Ghosts.Count <= plan.GhostCount);
            mostGhosts = Math.Max(mostGhosts, tracker.Ghosts.Count);
            onWalls += tracker.Ghosts.Count(node => graph.Class(node) == SurfaceClass.Wall) > 0 ? 1 : 0;
            if (tracker.LostTicks == 1)
            {
                // It slipped out of view: it is on the node it was last seen on or one link away.
                Assert.All(tracker.Ghosts, ghost => Assert.True(ghost == tracker.LastSeen || graph.Linked(tracker.LastSeen, ghost)));
                previous = [tracker.LastSeen, .. tracker.Ghosts];
            }
            {
                // A new ghost came over one link from a ghost of the tick before, and not onto a node already seen empty.
                foreach (var ghost in tracker.Ghosts.Except(previous))
                {
                    spreads++;
                    Assert.Contains(previous, from => graph.Linked(from, ghost));
                    Assert.DoesNotContain(ghost, clearedBefore);
                }
                // A ghost that went into the cleared list was in plain sight of the chaser's eye, and only one can go per tick.
                var cleared = tracker.Cleared.Select(entry => entry.Node).Where(node => !clearedBefore.Contains(node)).ToArray();
                Assert.True(cleared.Length <= 1);
                foreach (var node in cleared)
                {
                    sightClears++;
                    Assert.True(previous.Contains(node) || previous.Any(from => graph.Linked(from, node)));
                    Assert.DoesNotContain(node, tracker.Ghosts);
                    Assert.True(GhostTracker.Sees(field.Collision, eye, graph.Position(node) + graph.Normal(node) * plan.EyeHeight, plan.SightRange));
                }
            }
            // While it has ghosts, the chaser heads for one of them (the search may still be on the previous guess).
            if (tracker.Ghosts.Count > 0)
                Assert.Equal(tracker.Ghosts[0], tracker.BestGuess);
            previous = [.. tracker.Ghosts];
        }
        output.WriteLine($"lost for {lostTicks} ticks, up to {mostGhosts} ghosts, {spreads} spreads, ghosts on a wall in {onWalls} ticks, {sightClears} cleared by sight, seen again {seenAgain}");
        Assert.True(lostTicks > 60, $"the target was only lost for {lostTicks} ticks");
        Assert.True(mostGhosts >= 4, $"at most {mostGhosts} ghosts");
        Assert.True(onWalls > 0, "no ghost ever spread onto the wall");
        Assert.True(sightClears > 0, "no ghost was ever cleared by sight");
    }

    [Fact]
    public void GhostsOnlyTakeLinksTheTargetCanTake()
    {
        // Same graph, a target that cannot leave the ground (the snake's rules made strict): ghosts never climb.
        using var world = NavScenes.Room();
        var field = world.Field;
        var graph = world.Nav.Graph;
        var plan = NavScenes.LizardBehavior with { GhostCount = 32, GhostSpreadTicks = 1, SightRange = 0.01f };
        var walker = new NavCostTable(NavScenes.Walker(), graph.Voxel);
        var start = graph.Nearest(new Vector3(1.6f, 0f, 0.4f), Vector3.UnitY);
        var tracker = new GhostTracker();
        var far = new Vector3(-5f, 0.2f, -5f);
        // One update with the target next to the eye makes it seen; then it is gone.
        tracker.Update(graph, plan with { SightRange = 50f }, walker, field.Collision, graph.Position(start) + Vector3.UnitY * 0.3f, graph.Position(start) + Vector3.UnitY * 0.1f, start, world);
        Assert.True(tracker.Visible);
        for (var i = 0; i < 200; i++)
            tracker.Update(graph, plan, walker, field.Collision, far, far, NavNode.None, world);
        Assert.Equal(32, tracker.Ghosts.Count);
        Assert.All(tracker.Ghosts, node => Assert.Equal(SurfaceClass.Ground, graph.Class(node)));
        var climber = new GhostTracker();
        climber.Update(graph, plan with { SightRange = 50f }, world.Nav.Costs(0), field.Collision, graph.Position(start) + Vector3.UnitY * 0.3f, graph.Position(start) + Vector3.UnitY * 0.1f, start, world);
        for (var i = 0; i < 200; i++)
            climber.Update(graph, plan, world.Nav.Costs(0), field.Collision, far, far, NavNode.None, world);
        Assert.Contains(climber.Ghosts, node => graph.Class(node) != SurfaceClass.Ground);
    }

    [Fact]
    public void HotReloadedCostsRestartTheSearch()
    {
        using var world = NavScenes.Room();
        var field = world.Field;
        var agent = world.Nav.Walkers[0];
        SimTestInputs.Run(world, 60);
        Assert.True(agent.Field.Covers(agent.At));
        var before = agent.Field.Cost(agent.Home);
        Assert.True(field.SetPlan(0, field.Plans[0] with { NavSurfaceCost = [1f, 5f, 2f] }));
        Assert.True(agent.Field.Goal.IsNone);
        SimTestInputs.Run(world, 60);
        Assert.True(agent.Field.Covers(agent.Home));
        Assert.True(agent.Field.Cost(agent.Home) > before + 5_000);
        using var imported = TestGame.Import(world.ExportState());
        Assert.Equal(world.ExportState(), imported.ExportState());
    }
}

/// <summary>Navigation is gameplay state: replays, state round trips, resuming and sharding give the same hashes.</summary>
public sealed class NavDeterminismTests
{
    private const string Crowd = "entity.crowd.crowd.count = 10\nentity.crowd.crowd.seed = 5\nentity.crowd.crowd.spread = 4\nentity.crowd.crowd.target = entity.lizard";

    [Fact]
    public void SameReplayTwiceGivesTheSameHash()
    {
        // Creature 0 is steered by the recorded input; creature 1 chases it, loses it, guesses.
        using var start = NavScenes.Room(NavScenes.Chase, 7);
        var inputs = Enumerable.Range(0, 600).Select(tick => SimTestInputs.At(tick, 3)).ToArray();
        var replay = Replay.FromState(TestGame.Game, start.ExportState(), inputs);
        using var first = replay.Run(TestGame.Game);
        using var second = Replay.Parse(TestGame.Game, replay.ToText()).Run(TestGame.Game);
        Assert.Equal(first.ExportState(), second.ExportState());
        Assert.Equal(first.ComputeHash(), second.ComputeHash());
        Assert.Equal(600, first.Tick);
        Assert.NotEqual(start.ComputeHash(), first.ComputeHash());
        var agent = first.Nav.Walkers[0];
        Assert.True(!agent.Field.Goal.IsNone && !agent.Field.PreviousGoal.IsNone, "the replay should have exercised the search");
        using var fromSeed = NavScenes.Room(NavScenes.Chase, 7);
        foreach (var input in inputs)
            fromSeed.Step(input);
        Assert.Equal(first.ExportState(), fromSeed.ExportState());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(333)]
    public void ExportImportExportIsIdentical(int ticks)
    {
        using var world = SimTestInputs.Run(NavScenes.Room(NavScenes.Chase), ticks);
        var text = world.ExportState();
        using var imported = TestGame.Import(text);
        Assert.Equal(text, imported.ExportState());
        Assert.Contains("field.nav = 1", text);
        Assert.Contains("nav.slot.0 = -1_-1_-1 0x", text);
        Assert.Contains("nav.walker.0.field.pops = ", text);
        Assert.Contains("chase.agent.0.track.ghost_count = ", text);
        Assert.Contains("plan.0.nav.surface.ceiling.cost = 2", text);
    }

    [Fact]
    public void ResumeFromExportedStateMatchesAStraightRun()
    {
        // Resuming in the middle of searches, with ghosts alive, must continue exactly: the path fields are replayed.
        foreach (var split in (int[])[97, 420, 700])
        {
            using var straight = SimTestInputs.Run(NavScenes.Room(NavScenes.Chase + "\nentity.terrain.navigation.budget_expansions = 60\nentity.terrain.navigation.budget_urgent = 60", 5), 900);
            using var half = SimTestInputs.Run(NavScenes.Room(NavScenes.Chase + "\nentity.terrain.navigation.budget_expansions = 60\nentity.terrain.navigation.budget_urgent = 60", 5), split);
            using var resumed = SimTestInputs.Run(TestGame.Import(half.ExportState()), 900 - split);
            Assert.Equal(straight.ExportState(), resumed.ExportState());
        }
        using var climb = SimTestInputs.Run(NavScenes.Room(), 1000);
        using var climbHalf = SimTestInputs.Run(NavScenes.Room(), 500);
        using var climbResumed = SimTestInputs.Run(TestGame.Import(climbHalf.ExportState()), 500);
        Assert.Equal(climb.ExportState(), climbResumed.ExportState());
    }

    [Fact]
    public void ShardedStepsMatchASingleThreadUnderATightBudget()
    {
        string Run(int parallelism)
        {
            using var world = NavScenes.Room(NavScenes.Chase + "\n" + Crowd + "\nentity.terrain.navigation.budget_expansions = 150", 9);
            world.Field.Parallelism = parallelism;
            Assert.Equal(11, world.Brain.Agents.Length);
            Assert.Equal(11, world.Nav.Walkers.Length);
            return SimTestInputs.Run(world, 300).ExportState();
        }
        var single = Run(1);
        Assert.Equal(single, Run(4));
        Assert.Equal(single, Run(12));
    }

    [Fact]
    public void BudgetIsSplitInProportionAndNeverExceeded()
    {
        using var world = NavScenes.Room(NavScenes.Chase + "\n" + Crowd + "\nentity.terrain.navigation.budget_expansions = 150", 9);
        var nav = world.Nav;
        var sawContention = false;
        for (var i = 0; i < 200; i++)
        {
            // A tick hands out what the walkers asked for in the tick before.
            var asked = nav.Walkers.Select(walker => walker.Request).ToArray();
            world.Step(SimTestInputs.At(i));
            Assert.Equal(asked.Sum(request => (long)request), nav.Requested);
            var granted = nav.Walkers.Sum(walker => (long)walker.Grant);
            Assert.Equal(nav.Granted, granted);
            Assert.Equal(Math.Min(nav.Requested, 150), granted);
            if (nav.Requested <= 150)
                continue;
            sawContention = true;
            for (var k = 0; k < nav.Walkers.Length; k++)
                Assert.InRange(nav.Walkers[k].Grant, asked[k] * 150L / nav.Requested, asked[k] * 150L / nav.Requested + 1);
        }
        Assert.True(sawContention);
    }

    [Fact]
    public void BadNavigationStateIsRejected()
    {
        using var world = SimTestInputs.Run(NavScenes.Room(NavScenes.Chase), 200);
        var text = world.ExportState();
        string Replace(string key, string value) => string.Join("\n", text.Split('\n').Select(line => line.StartsWith(key + " = ", StringComparison.Ordinal) ? $"{key} = {value}" : line));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("nav.slot.0", "-1_-1_-1 0x0000000000000001")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("nav.walker.0.field.goal", "99999999")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("nav.walker.0.field.pops", "999999999")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("nav.walker.0.request", "-1")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("chase.agent.0.chase", "1")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("chase.agent.0.track.last_seen", "-5")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("field.nav", "2")));
        Assert.Throws<FormatException>(() => TestGame.Import(text + "nav.walker.0.extra = 1\n"));
        Assert.Throws<FormatException>(() => TestGame.Import(text + "chase.agent.0.extra = 1\n"));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("chase.agent_count", "0")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("chase.agent.0.creature", "0")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("nav.cell", "0.5")));
        Assert.Throws<FormatException>(() => TestGame.Import(Replace("plan.0.nav.surface.wall.use", "sometimes")));
    }

    [Fact]
    public void BadNavigationScenesAreRejected()
    {
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.ceiling_spot.chaser.target = entity.lizard"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.lizard.chaser.target = entity.lizard"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.ceiling_spot.transform.position = 0 1 0.4"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.terrain.navigation.cell = 0"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.terrain.navigation.budget_urgent = 0"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.terrain.navigation.typo = 1"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.lizard.chaser.target = entity.nobody"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("entity.lizard.chaser.target = none"));
        Assert.ThrowsAny<FormatException>(() => NavScenes.Room("-entity.terrain.navigation."));
    }
}

/// <summary>
/// Cost of N creatures path finding at once (docs/S8攀爬导航.md section 5). The numbers go to the test output; the
/// assertions only keep the order of magnitude, since the per-frame budget for creature AI is not decided (D15).
/// </summary>
public sealed class NavCostTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(48)]
    public void ManyChasersStayWithinTheirPopBudget(int chasers)
    {
        // Seed 3 puts the single chaser on the floor in sight of the target; one that spawns on top of the slab never
        // sees it and never searches (docs/S8攀爬导航.md section 7).
        var crowd = $"-entity.lizard.chaser.\nentity.crowd.crowd.count = {chasers}\nentity.crowd.crowd.seed = 3\nentity.crowd.crowd.spread = 5\nentity.crowd.crowd.target = entity.lizard\n{NavScenes.Goals((-4f, 3f), (4.5f, -3f))}";
        const int ticks = 600;
        double Run(bool navigate, out long pops, out long peak, out int nodes, out double waiting)
        {
            // Every chaser sees across the whole room, so all of them search all the time (the worst case).
            using var world = NavScenes.Room(navigate ? crowd : crowd + "\nentity.crowd.crowd.target = none", adjust: setup => setup with { Behaviors = [setup.Behaviors[0] with { SightRange = 50f }] });
            var nav = world.Nav;
            nodes = nav.Graph.NodeCount;
            Assert.Equal(navigate ? chasers : 0, world.Brain.Agents.Length);
            Assert.Equal(navigate ? chasers : 0, nav.Walkers.Length);
            var input = InputFrame.Neutral(TestGame.Layout);
            for (var i = 0; i < 60; i++)
                world.Step(input);
            pops = 0;
            peak = 0;
            long behind = 0;
            var timer = Stopwatch.StartNew();
            for (var i = 0; i < ticks; i++)
            {
                world.Step(input);
                pops += nav.Granted;
                peak = Math.Max(peak, nav.Granted);
                Assert.True(nav.Granted <= nav.Budget.Expansions);
                behind += nav.Walkers.Count(walker => !walker.Field.Goal.IsNone && !walker.Field.Current(walker.At));
            }
            waiting = navigate ? behind / (double)(ticks * chasers) : 0d;
            return timer.Elapsed.TotalMilliseconds / ticks * 1000d;
        }
        Run(true, out _, out _, out _, out _);
        var with = Run(true, out var pops, out var peak, out var nodes, out var waiting);
        var without = Run(false, out _, out _, out _, out _);
        output.WriteLine($"{chasers} chasers, {nodes} nodes: {with:F0} us/tick with navigation, {without:F0} us/tick with the autopilot, difference {with - without:F0} us/tick; {pops / (double)ticks:F0} pops/tick on average, peak {peak}; {waiting:P1} of agent ticks walked on the previous field while the new search was on its way");
        Assert.True(pops > 0);
        Assert.True(with - without < 20_000d, $"navigation added {with - without:F0} us per tick");
    }
}
