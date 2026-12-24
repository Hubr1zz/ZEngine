using ZEngine.Animation;
using ZEngine.Simulation;
using ZEngine.Tests;

namespace ZEngine.Games.Proto.Tests;

/// <summary>
/// Steady-state ticks allocate nothing on the calling thread (docs/性能与资源设计.md, section 7): the game's creature
/// scene, measured after a warm-up so one-time growth (pool start, shard queries, caches) is not counted.
/// </summary>
public sealed class TickAllocationTests
{
    private const int WarmUpTicks = 120;
    private const int MeasuredTicks = 600;

    [Theory]
    [InlineData(4)]
    [InlineData(1)]
    public void CreatureFieldStepDoesNotAllocate(int parallelism) => Assert.Equal(0.0, Measure(parallelism, animate: false));

    [Theory]
    [InlineData(4)]
    [InlineData(1)]
    public void CreatureAnimatorTickDoesNotAllocate(int parallelism) => Assert.Equal(0.0, Measure(parallelism, animate: true));

    /// <summary>Navigation with ghosts: one creature chasing the lizard plus a crowd of ten doing the same, searches under a shared budget.</summary>
    [Fact]
    public void NavigationChaseStepDoesNotAllocate()
    {
        const string crowd = "entity.crowd.crowd.count = 10\nentity.crowd.crowd.seed = 5\nentity.crowd.crowd.spread = 4\nentity.crowd.crowd.target = entity.lizard";
        using var world = NavScenes.Room(NavScenes.Chase + "\n" + crowd + "\nentity.terrain.navigation.budget_expansions = 150", 9);
        var input = InputFrame.Neutral(TestGame.Layout);
        // Longer warm-up than the other cases: the trackers' lists reach their final capacity only after the chasers
        // have lost sight of the lizard for the first time (about 12 KB once, between ticks 300 and 720).
        for (var i = 0; i < 1200; i++)
            world.Step(input);
        Assert.Equal(0.0, ManagedAllocation.PerFrame(MeasuredTicks, _ => world.Step(input)));
    }

    /// <summary>Bytes per tick the calling thread allocated in <see cref="World.Step"/> (which steps the creature field), and with <paramref name="animate"/> in <see cref="CreatureAnimator.Tick"/> after it too.</summary>
    private static double Measure(int parallelism, bool animate)
    {
        var scene = CreatureScenes.GameScene("creatures");
        var (setup, files) = CreatureScenes.Setup(scene);
        using var world = setup.CreateWorld(1, FixedTimestep.DefaultTickRate);
        // The scene's budget, so reduced, hidden and interval-skipped rigs are measured too.
        var animator = CreatureScenes.Animator(world, files, AnimationBudgetParams.FromScene(scene));
        world.Field.Parallelism = parallelism;
        animator.Parallelism = parallelism;
        var input = InputFrame.Neutral(TestGame.Layout);
        for (var i = 0; i < WarmUpTicks; i++)
        {
            world.Step(input);
            animator.Tick(world.Tick, world.TickSeconds);
        }
        return ManagedAllocation.PerFrame(MeasuredTicks, _ =>
        {
            world.Step(input);
            if (animate)
                animator.Tick(world.Tick, world.TickSeconds);
        });
    }
}
