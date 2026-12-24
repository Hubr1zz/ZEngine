using ZEngine.Core.Scenes;

namespace ZEngine.Animation;

/// <summary>
/// Budget settings, read from a scene's <see cref="AnimationBudgetComponent"/>: the per-tick budget for rig evaluations (estimated
/// microseconds) and the distances (meters from the focus creature) within which a rig is drawn at full detail, or at
/// all (at reduced detail); beyond that it is hidden and only the simulation runs.
/// </summary>
public sealed record AnimationBudgetParams(float BudgetMicroseconds, float FullDistance, float VisibleDistance)
{
    /// <summary>No budget limit and every rig at full detail (tests, single-creature scenes).</summary>
    public static AnimationBudgetParams Unlimited { get; } = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);

    /// <summary>The scene's <see cref="AnimationBudgetComponent"/>, or <see cref="Unlimited"/> without one.</summary>
    public static AnimationBudgetParams FromScene(ComposedScene scene)
    {
        if (scene.Single<AnimationBudgetComponent>() is not { } found)
            return Unlimited;
        var budget = found.Component;
        if (!(budget.BudgetUs > 0f) || !(budget.VisibleDistance >= budget.FullDistance))
            throw new FormatException($"{found.Entity.Id}.animation_budget: budget_us must be positive and visible_distance at least full_distance");
        return new AnimationBudgetParams(budget.BudgetUs, budget.FullDistance, budget.VisibleDistance);
    }
}

/// <summary>
/// Significance-ordered budget allocation for rigs (after UE's Significance Manager and Animation Budget Allocator).
/// Significance here is distance to the focus, taken from simulation state; costs are per-plan estimates from the
/// creature files, not measured times, so the plan for a tick is a pure function of the state: replays, tests and
/// screenshots see the same levels of detail. Each rig gets a tier from its distance, then rigs in order of
/// significance take the shortest evaluation interval (1, 2, 4, 8 ticks) that still leaves room for every rig after
/// them at interval 8. When even that does not fit, reduced detail replaces full detail from the least significant up.
/// </summary>
public static class AnimationBudget
{
    // A field, not a collection expression in the getter: that allocated a new array on every read (72 bytes per rig per tick).
    private static readonly int[] _intervals = [1, 2, 4, 8];

    public static ReadOnlySpan<int> Intervals => _intervals;

    public const int MaxInterval = 8;

    /// <summary>
    /// Fills <paramref name="result"/> for every rig; <paramref name="order"/> is scratch of the same length. Rig
    /// <paramref name="focus"/> (if in range) always gets full detail at interval 1 when it fits. Returns the estimated
    /// cost per tick in microseconds.
    /// </summary>
    public static float Allocate(ReadOnlySpan<float> distances, ReadOnlySpan<float> fullCost, ReadOnlySpan<float> reducedCost, AnimationBudgetParams settings, int focus, Span<RigLod> result, Span<int> order)
    {
        var count = distances.Length;
        Span<Significance> sorted = count <= 256 ? stackalloc Significance[count] : new Significance[count];
        for (var i = 0; i < count; i++)
        {
            var tier = RigTier.Hidden;
            if (i == focus || distances[i] <= settings.FullDistance)
                tier = RigTier.Full;
            else if (distances[i] <= settings.VisibleDistance)
                tier = RigTier.Reduced;
            result[i] = new RigLod(tier, MaxInterval);
            sorted[i] = new Significance(i == focus ? float.NegativeInfinity : distances[i], i);
        }
        // Most significant first: the focus, then by distance, ties by index (a total order, so any sort gives the same result).
        sorted.Sort();
        for (var i = 0; i < count; i++)
            order[i] = sorted[i].Index;

        var floor = 0f;
        for (var i = 0; i < count; i++)
            floor += Cost(result[i].Tier, i, fullCost, reducedCost) / MaxInterval;
        // Demote full to reduced from the least significant while even the cheapest schedule is over budget.
        for (var n = count - 1; n >= 0 && floor > settings.BudgetMicroseconds; n--)
        {
            var i = order[n];
            if (result[i].Tier != RigTier.Full || i == focus)
                continue;
            floor -= (fullCost[i] - reducedCost[i]) / MaxInterval;
            result[i] = result[i] with { Tier = RigTier.Reduced };
        }

        var spent = 0f;
        foreach (var i in order[..count])
        {
            var cost = Cost(result[i].Tier, i, fullCost, reducedCost);
            if (cost <= 0f)
                continue;
            floor -= cost / MaxInterval;
            var chosen = MaxInterval;
            foreach (var interval in Intervals)
            {
                if (spent + cost / interval + floor > settings.BudgetMicroseconds)
                    continue;
                chosen = interval;
                break;
            }
            result[i] = result[i] with { Interval = chosen };
            spent += cost / chosen;
        }
        return spent;
    }

    private readonly record struct Significance(float Distance, int Index) : IComparable<Significance>
    {
        public int CompareTo(Significance other)
        {
            var byDistance = Distance.CompareTo(other.Distance);
            return byDistance != 0 ? byDistance : Index.CompareTo(other.Index);
        }
    }

    private static float Cost(RigTier tier, int i, ReadOnlySpan<float> fullCost, ReadOnlySpan<float> reducedCost) => tier switch
    {
        RigTier.Full => fullCost[i],
        RigTier.Reduced => reducedCost[i],
        _ => 0f,
    };
}
