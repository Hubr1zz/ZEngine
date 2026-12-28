using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>One chaser in a scene: which creature (its place among the spawns), the creature it chases (-1: none) and the point it walks to when it chases nothing.</summary>
public readonly record struct ChaseAgentSetup(int Creature, int Chase, Vector3 Goal);

/// <summary>
/// The decision half of a navigating creature (S8): whom it goes after and when it is there. It chases another creature,
/// keeping a <see cref="GhostTracker"/> for where that creature may be, or walks to a fixed goal; each tick it picks the
/// node to go to and hands it to its engine <see cref="NavWalker"/>, which does the searching and the steering.
/// </summary>
[State]
public sealed partial class ChaseAgent
{
    [NotState("version of the graph GoalNode was found in")] private int _goalVersion = -1;

    private ChaseAgent()
    {
    }

    internal ChaseAgent(Handle creature, Handle chase, Vector3 goal)
    {
        Creature = creature;
        Chase = chase;
        Goal = goal;
        Tracker = Chases ? new GhostTracker() : null;
    }

    [StateField("creature")]
    public Handle Creature { get; private set; }

    /// <summary>Creature it chases, or none; stale once that one left the world: then it finishes the way to its last guess and stays there.</summary>
    [StateField("chase")]
    public Handle Chase { get; private set; }

    /// <summary>Fixed goal point (used when it chases nothing).</summary>
    [StateField("goal")]
    public Vector3 Goal { get; private set; }

    /// <summary>Node nearest to <see cref="Goal"/> (derived); none when it chases or while no loaded chunk has a surface there.</summary>
    [NotState("derived: found again by Resolve")]
    public NavNode GoalNode { get; private set; } = NavNode.None;

    /// <summary>What it believes about the creature it chases; null when it chases nothing.</summary>
    [StateField("track", When = nameof(Chases))]
    public GhostTracker? Tracker { get; private set; }

    /// <summary>Its head is within its behavior's goal radius of the field's goal node (derived).</summary>
    [NotState("derived: set by Act in every tick")]
    public bool Arrived { get; private set; }

    private bool Chases => !Chase.IsNone;

    /// <summary>
    /// Finds <see cref="GoalNode"/> again after the chunks changed. With <paramref name="required"/> (a level whose chunks
    /// are all there) a goal point away from every surface is an error of the scene.
    /// </summary>
    internal void Resolve(NavSystem nav, int plan, bool required)
    {
        var graph = nav.GridOf(plan).Graph;
        if (Chases || _goalVersion == graph.Version)
            return;
        _goalVersion = graph.Version;
        GoalNode = nav.NodeFor(plan, Goal, Vector3.Zero);
        if (GoalNode.IsNone && required)
            throw new FormatException($"nav: the goal of creature {Creature.Index} is not within two cells of any surface");
    }

    /// <summary>Serial, in creature order: look, update the ghosts, and send the walker toward the best guess or the goal.</summary>
    internal void Think(NavSystem nav, CreatureField field, IReadOnlyList<Behavior> behaviors, World world)
    {
        var creature = field.Creatures[Creature];
        var behavior = behaviors[creature.PlanIndex];
        Resolve(nav, creature.PlanIndex, false);
        var desired = GoalNode;
        if (Tracker != null && field.TryGet(Chase, out var target))
        {
            // The target and its ghosts move on the grid of the target's body; the chaser looks for the same place on its own.
            var graph = nav.GridOf(target.PlanIndex).Graph;
            var targetNode = graph.Nearest(target.Chunks[0].Position, target.Up);
            Tracker.Update(graph, behavior, nav.Costs(target.PlanIndex), field.Surface, creature.Chunks[0].Position + creature.Up * behavior.EyeHeight, target.Center, targetNode, world);
            desired = nav.Translate(target.PlanIndex, Tracker.BestGuess, creature.PlanIndex);
        }
        nav.Seek(nav.WalkerOf(Creature)!, creature, desired);
    }

    /// <summary>Per creature (may run on a worker): spend the granted search, stop once there, else steer along the field.</summary>
    internal Vector3 Act(NavSystem nav, Creature creature, Behavior behavior)
    {
        var walker = nav.WalkerOf(Creature)!;
        nav.Expand(walker);
        Arrived = nav.Arrived(walker, creature, behavior.GoalRadius);
        if (Arrived)
            return Vector3.Zero;
        return nav.Steer(walker, creature);
    }
}
