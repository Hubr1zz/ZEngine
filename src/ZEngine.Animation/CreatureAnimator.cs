using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Animation;

/// <summary>
/// Presentation of every creature in a <see cref="CreatureField"/>: one <see cref="CreatureRig"/> per creature, a level
/// of detail per rig from <see cref="AnimationBudget"/> each tick (significance = distance to the
/// <see cref="Focus"/> creature, from state), and the rig evaluations, in fixed shards on <see cref="WorkerPool.Shared"/>
/// when <see cref="Parallelism"/> is above 1. Rigs read only their creature and the static terrain, so the poses do not
/// depend on the shard count or on how many threads the pool has. Reads simulation state, never writes it.
/// Rigs are by slot (<see cref="CreatureField.HandleAt"/>): a slot whose creature changed gets a new rig in the next
/// <see cref="Tick"/>, an empty one keeps a hidden rig.
/// </summary>
public sealed class CreatureAnimator
{
    private readonly CreatureField _field;
    private readonly List<CreatureRig> _rigs = [];
    private readonly Handle[] _creatures;
    private readonly RigLod[] _lods;
    private readonly float[] _distances;
    private readonly float[] _fullCost;
    private readonly float[] _reducedCost;
    private readonly int[] _order;
    private readonly bool[] _evaluated;
    private readonly ulong _seed;
    private ISurfaceQuery[] _queries = [];

    /// <param name="rigParams">Rig parameters per body plan (same order as <see cref="CreatureField.Plans"/>).</param>
    public CreatureAnimator(CreatureField field, IReadOnlyList<CreatureRigParams> rigParams, AnimationBudgetParams budget, ulong seed)
    {
        if (rigParams.Count != field.Plans.Count)
            throw new ArgumentException($"{rigParams.Count} rig parameter sets for {field.Plans.Count} plans", nameof(rigParams));
        _field = field;
        _seed = seed;
        Budget = budget;
        RigParams = [.. rigParams];
        // For every creature there can ever be; only the slots in use are looked at.
        var count = field.Capacity;
        _creatures = new Handle[count];
        _lods = new RigLod[count];
        _distances = new float[count];
        _fullCost = new float[count];
        _reducedCost = new float[count];
        _order = new int[count];
        _evaluated = new bool[count];
        FollowCreatures();
    }

    public AnimationBudgetParams Budget { get; set; }

    public IReadOnlyList<CreatureRigParams> RigParams { get; private set; }

    /// <summary>A rig per slot in use; that of an empty slot is not <see cref="CreatureRig.Visible"/>.</summary>
    public IReadOnlyList<CreatureRig> Rigs => _rigs;

    public ReadOnlySpan<RigLod> Lods => _lods.AsSpan(0, _rigs.Count);

    /// <summary>The creature significance is measured from (the player's); the first one there is when it is not in the world.</summary>
    public Handle Focus { get; set; } = Handle.First;

    /// <summary>Shards of rig evaluation, run on <see cref="WorkerPool.Shared"/> (1 = on the calling thread). Any value gives the same poses.</summary>
    public int Parallelism { get; set; } = 1;

    /// <summary>Estimated rig cost of the last tick's schedule, microseconds per tick (amortized over the intervals).</summary>
    public float EstimatedMicroseconds { get; private set; }

    /// <summary>Rigs evaluated in the last tick.</summary>
    public int Evaluations { get; private set; }

    /// <summary>Schedules and evaluates the rigs for the field's current tick. Call once after every simulation step.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Tick(long tick, float tickSeconds)
    {
        FollowCreatures();
        Evaluations = 0;
        EstimatedMicroseconds = 0f;
        var focus = FocusSlot();
        if (focus < 0)
            return;
        var creatures = _field.Creatures;
        var count = _rigs.Count;
        var center = creatures[focus].Center;
        for (var i = 0; i < count; i++)
            _distances[i] = _field.IsEntity(i) ? Vector3.Distance(creatures[i].Center, center) : float.PositiveInfinity;
        EstimatedMicroseconds = AnimationBudget.Allocate(_distances.AsSpan(0, count), _fullCost, _reducedCost, Budget, focus, _lods, _order);
        // A creature without a body (abstract form, or gone) has nothing to pose; its rig starts over when the body is back.
        for (var i = 0; i < count; i++)
        {
            if (!_field.IsEntity(i))
                _lods[i] = new RigLod(RigTier.Hidden, 1);
        }

        var shards = _field.ShardsFor(Parallelism);
        if (shards > 1 && _queries.Length < shards)
            EnsureQueries(shards);
        if (shards == 1)
            TickShard(0, 1, _field.Surface, tick, tickSeconds);
        else
            WorkerPool.Shared.Run(new TickJob(this, shards, tick, tickSeconds), shards, 1);
        var evaluations = 0;
        foreach (var evaluated in _evaluated.AsSpan(0, count))
        {
            if (evaluated)
                evaluations++;
        }
        Evaluations = evaluations;
    }

    /// <summary>Replaces the rig parameters of plan <paramref name="plan"/> (hot reload) and rebuilds the rigs of the creatures using it; they restart from their current state.</summary>
    public void SetRigParams(int plan, CreatureRigParams rigParams)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plan);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(plan, RigParams.Count);
        var list = RigParams.ToArray();
        list[plan] = rigParams;
        RigParams = list;
        RebuildAll(plan);
    }

    /// <summary>Rebuilds every rig against the creatures' current plans (after a simulation plan hot reload).</summary>
    public void RebuildAll() => RebuildAll(-1);

    // Those of one plan, or all with -1.
    private void RebuildAll(int plan)
    {
        for (var i = 0; i < _rigs.Count; i++)
        {
            if (_field.TryGet(_creatures[i], out var creature) && (plan < 0 || creature.PlanIndex == plan))
                _rigs[i] = NewRig(i, creature.PlanIndex);
        }
    }

    // Rigs of the creatures that came since the last look, none for those that went.
    private void FollowCreatures()
    {
        for (var i = 0; i < _field.Creatures.Length; i++)
        {
            var creature = _field.HandleAt(i);
            if (i == _rigs.Count)
                _rigs.Add(NewRig(i, creature.IsNone ? 0 : _field.Creatures[i].PlanIndex));
            else if (creature == _creatures[i])
                continue;
            else if (!creature.IsNone)
                _rigs[i] = NewRig(i, _field.Creatures[i].PlanIndex);
            _creatures[i] = creature;
            if (!creature.IsNone)
                continue;
            _rigs[i].Hide();
            _fullCost[i] = 0f;
            _reducedCost[i] = 0f;
        }
    }

    private CreatureRig NewRig(int slot, int plan)
    {
        var rigParams = RigParams[plan];
        _fullCost[slot] = rigParams.CostFullMicroseconds;
        _reducedCost[slot] = rigParams.CostReducedMicroseconds;
        return new CreatureRig(rigParams, _field.Plans[plan], _seed ^ ((ulong)slot * 0x9E3779B97F4A7C15UL));
    }

    private int FocusSlot()
    {
        if (_field.IsAlive(Focus))
            return Focus.Index;
        for (var i = 0; i < _creatures.Length && i < _rigs.Count; i++)
        {
            if (!_creatures[i].IsNone)
                return i;
        }
        return -1;
    }

    // Rare (Parallelism grew): kept out of Tick so the per-tick path has no allocation site.
    private void EnsureQueries(int shards) => _queries = [.. Enumerable.Range(0, shards).Select(shard => shard == 0 ? (ISurfaceQuery)_field.Collision : _field.Collision.CreateQuery())];

    /// <summary>Evaluates the rigs of shards [start, end) of one tick.</summary>
    private readonly struct TickJob(CreatureAnimator animator, int shards, long tick, float tickSeconds) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var shard = start; shard < end; shard++)
                animator.TickShard(shard, shards, animator._queries[shard], tick, tickSeconds);
        }
    }

    private void TickShard(int shard, int shards, ISurfaceQuery query, long tick, float tickSeconds)
    {
        var creatures = _field.Creatures;
        for (var i = shard; i < _rigs.Count; i += shards)
            _evaluated[i] = !_creatures[i].IsNone && _rigs[i].Tick(creatures[i], query, tick, tickSeconds, _lods[i], i);
    }
}
