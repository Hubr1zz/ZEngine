using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// Where a creature wants to go when it does not navigate: from the player's axes when it is steered, else from its
/// autopilot, which walks to scripted goals in order and then to random goals drawn from the world's generator.
/// Gameplay state under <c>intent.creature.&lt;i&gt;.</c>; the wish itself is kept by the engine's creature.
/// </summary>
[State]
public sealed partial class Intent
{
    /// <summary>Most scripted goals per creature.</summary>
    public const int MaxGoals = 256;

    /// <summary>Saturation point of <see cref="GoalsReached"/>, so the counter never wraps.</summary>
    public const int MaxGoalsReached = 1_000_000_000;

    private Intent()
    {
    }

    /// <summary>That of a slot without a creature. Nobody updates it, so one is enough for all.</summary>
    internal static Intent Idle { get; } = new();

    /// <summary>Scripted goals (world positions on the surface), visited in order.</summary>
    [StateField("goal", MaxCount = MaxGoals)]
    public ImmutableArray<Vector3> Goals { get; private set; } = [];

    /// <summary>Index of the scripted goal that becomes the target after the current one.</summary>
    [StateField("next_goal")]
    public int NextGoal { get; private set; }

    /// <summary>Where the autopilot walks now.</summary>
    [StateField("target")]
    public Vector3 Target { get; private set; }

    /// <summary>Scripted or random goals reached so far.</summary>
    [StateField("goals_reached")]
    public int GoalsReached { get; private set; }

    public static Intent Create(ImmutableArray<Vector3> goals, Vector3 start)
    {
        var intent = new Intent { Goals = goals, Target = start };
        if (goals.Length == 0)
            return intent;
        intent.Target = goals[0];
        intent.NextGoal = 1;
        return intent;
    }

    /// <summary>
    /// Picks this tick's wish: <paramref name="steer"/> when it is not centered, else toward the target (advancing to the
    /// next goal once the leader is within the behavior's goal radius). Random goals stay the behavior's goal margin
    /// inside the terrain edge. Must run in creature order on the simulation thread (it draws from the world's generator).
    /// </summary>
    public Vector3 Update(Behavior behavior, Vector3 leader, Vector3 steer, World world, CreatureField field)
    {
        if (Vector3.Distance(leader, Target) < behavior.GoalRadius)
        {
            Target = PickNextTarget(behavior, world, field);
            GoalsReached = Math.Min(GoalsReached + 1, MaxGoalsReached);
        }
        var wish = steer;
        if (steer.LengthSquared() < 1e-6f)
            wish = Target - leader;
        if (wish.LengthSquared() > 1f)
            wish = Vector3.Normalize(wish);
        return wish;
    }

    private Vector3 PickNextTarget(Behavior behavior, World world, CreatureField field)
    {
        if (NextGoal < Goals.Length)
            return Goals[NextGoal++];
        var half = field.Terrain.Desc.Size * 0.5f - behavior.GoalMargin;
        var x = (world.NextFloat() * 2f - 1f) * half;
        var z = (world.NextFloat() * 2f - 1f) * half;
        return new Vector3(x, Creature.SurfaceTop(field.Collision, x, z), z);
    }

    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (NextGoal < 0 || NextGoal > Goals.Length)
            throw new FormatException($"state: {reader.Prefix}{prefix}next_goal {NextGoal} is out of range");
        if (GoalsReached is < 0 or > MaxGoalsReached)
            throw new FormatException($"state: {reader.Prefix}{prefix}goals_reached must be 0..{MaxGoalsReached}");
    }
}
