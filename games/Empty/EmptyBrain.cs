using System.Collections.Immutable;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>
/// Moves the creatures of the empty game, as world module <see cref="ModuleId"/>: the <see cref="PlayerComponent"/> creature
/// follows the input axes, every <see cref="WanderComponent"/> creature walks to random places around its start, the others
/// stand. Its own <see cref="Step"/> does nothing: the <see cref="CreatureField"/> calls it as its driver.
/// <para>
/// It also decides for creatures in abstract form (<see cref="IOffscreenDriver"/>) with PLACEHOLDER rules that mean nothing
/// for any game and only show that the engine's interface is enough: a wanderer on a node goes on to a random neighbor
/// node, and when two creatures meet a coin is tossed for whether the one in the higher slot is removed.
/// </para>
/// </summary>
[State]
public sealed partial class EmptyBrain : ICreatureDriver, IOffscreenDriver, IWanderers, IWorldModule
{
    [Id("empty.brain")] public const string ModuleId = "empty.brain";

    /// <summary>Event: a wanderer has rested and sets off for its next place. What it sounds like is in <c>audio/mix.params</c>.</summary>
    [Id("empty.creature.call")] public const string Call = "empty.creature.call";

    /// <summary>Situation of the music: how near the closest wanderer is to the player. What it does is in <c>audio/music/*.music</c>.</summary>
    [Id("empty.danger")] public const string Danger = "empty.danger";

    /// <summary>The danger begins at the first distance between player and wanderer (m) and is complete at the second.</summary>
    private const float DangerFar = 10f;
    private const float DangerNear = 2f;

    private const string Prefix = "empty.";

    /// <summary>Close enough to the goal (m).</summary>
    private const float Arrived = 0.4f;

    /// <summary>A goal keeps this far from the wall in front of it (m).</summary>
    private const float WallGap = 0.8f;

    /// <summary>Something is in the way: after this long (s) it looks for another place.</summary>
    private const float GiveUpSeconds = 8f;

    /// <summary>Placeholder: a creature in abstract form at pace 1 covers this much (mm/s).</summary>
    private const int OffscreenSpeed = 1500;

    [State]
    private partial struct Walker
    {
        [StateField("creature")] public Handle Creature;
        [StateField("radius")] public float Radius;
        [StateField("pause")] public float Pause;
        [StateField("pace")] public float Pace;
        [StateField("home")] public Vector3 Home;
        [StateField("goal")] public Vector3 Goal;

        /// <summary>Ticks left of the rest (above 0) or walked towards the goal so far (0 and below).</summary>
        [StateField("ticks")] public int Ticks;
    }

    [NotState("the field module of the world")] private readonly CreatureField _field;
    [StateField(Prefix + "walker")] private Walker[] _walkers = [];
    [NotState("the wishes of the tick that is running")] private readonly Vector3[] _wishes;
    [NotState("index into _walkers per slot, rebuilt by Bind")] private readonly int[] _walkerOf;
    [StateField(Prefix + "pace")] private float _pace = 1f;

    private EmptyBrain(CreatureField field)
    {
        _field = field;
        _wishes = new Vector3[field.Capacity];
        _walkerOf = new int[field.Capacity];
    }

    public string Id => ModuleId;

    /// <summary>The player's creature, or none.</summary>
    [StateField(Prefix + "player")]
    public Handle Player { get; private set; }

    public static EmptyBrain Create(CreatureField field, ImmutableArray<ComposedEntity> creatures)
    {
        var player = -1;
        var pace = 1f;
        var walkers = new List<Walker>();
        for (var i = 0; i < creatures.Length; i++)
        {
            if (creatures[i].TryGet<PlayerComponent>(out var steered))
            {
                if (player >= 0)
                    throw new FormatException($"{creatures[player].Id} and {creatures[i].Id} are both the player; only one creature can be");
                player = i;
                pace = steered.Pace;
            }
            else if (creatures[i].TryGet<WanderComponent>(out var wander))
            {
                var home = field.Creatures[i].Center;
                walkers.Add(new Walker { Creature = field.HandleAt(i), Radius = wander.Radius, Pause = wander.Pause, Pace = wander.Pace, Home = home, Goal = home });
            }
        }
        var brain = new EmptyBrain(field) { Player = player < 0 ? Handle.None : field.HandleAt(player), _pace = pace, _walkers = [.. walkers] };
        brain.Bind();
        return brain;
    }

    // After the state members are set: what is derived from them, and the field starts asking this brain.
    private void Bind()
    {
        Array.Fill(_walkerOf, -1);
        for (var i = 0; i < _walkers.Length; i++)
            _walkerOf[_walkers[i].Creature.Index] = i;
        _field.Driver = this;
        _field.OffscreenDriver = this;
    }

    public void Think(CreatureField field, World world, InputFrame input)
    {
        if (field.IsEntity(Player))
        {
            var move = new Vector3(InputFrame.AxisToFloat(input.GetAxis(EmptyActions.MoveX)), 0f, InputFrame.AxisToFloat(input.GetAxis(EmptyActions.MoveZ)));
            _wishes[Player.Index] = Limited(move) * _pace;
        }
        foreach (ref var walker in _walkers.AsSpan())
        {
            if (field.IsEntity(walker.Creature) && !field.IsFrozen(walker.Creature))
                _wishes[walker.Creature.Index] = Walk(ref walker, world);
        }
    }

    public Vector3 Act(Handle creature, ISurfaceQuery query) => _wishes[creature.Index];

    /// <summary>
    /// Tells what happened in the tick that just ran: a wanderer calls in the tick of its first step towards a new goal. That
    /// is the one tick in which it has walked exactly one tick, so no state is kept for it (one that does not think, frozen or
    /// without its body, keeps that count and stays quiet). And how near the wanderers are, for the music.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Present(IPresentation show)
    {
        foreach (ref readonly var walker in _walkers.AsSpan())
        {
            if (walker.Ticks == -1 && _field.IsEntity(walker.Creature) && !_field.IsFrozen(walker.Creature))
                show.Event(Call, _field.Creatures[walker.Creature].Center, 1f, walker.Creature.Index);
        }
        var danger = DangerNow();
        if (danger > 0f)
            show.Music(Danger, danger);
    }

    private float DangerNow()
    {
        if (!_field.IsEntity(Player))
            return 0f;
        var center = _field.Creatures[Player].Center;
        var nearest = DangerFar;
        foreach (ref readonly var walker in _walkers.AsSpan())
        {
            if (_field.IsEntity(walker.Creature))
                nearest = MathF.Min(nearest, Vector3.Distance(center, _field.Creatures[walker.Creature].Center));
        }
        return Math.Clamp((DangerFar - nearest) / (DangerFar - DangerNear), 0f, 1f);
    }

    /// <summary>What it kept for the creature must not pass on to the next one in the slot.</summary>
    public void Removed(CreatureField field, World world, Handle creature)
    {
        _wishes[creature.Index] = Vector3.Zero;
        if (Player == creature)
            Player = Handle.None;
        if (_walkerOf[creature.Index] < 0)
            return;
        _walkers = [.. _walkers.Where(walker => walker.Creature != creature)];
        Bind();
    }

    public void Step(World world, InputFrame input)
    {
    }

    public bool IsWanderer(Handle creature) => _field.IsAlive(creature) && _walkerOf[creature.Index] >= 0;

    // Placeholder rules for the abstract form from here on; see the summary of the class.

    public int Abstracted(CreatureField field, World world, Handle creature, int toward) => SpeedOf(creature);

    public OffscreenMove Decide(CreatureField field, World world, Handle creature, int node)
    {
        var edges = field.Offscreen!.Graph.Edges(node);
        if (_walkerOf[creature.Index] < 0 || edges.Length == 0)
            return OffscreenMove.Stay;
        return new OffscreenMove(edges[(int)(world.NextUInt64() % (ulong)edges.Length)].To, SpeedOf(creature));
    }

    public OffscreenOutcome Meet(CreatureField field, World world, Handle first, Handle second) => (world.NextUInt64() & 1) == 0 ? OffscreenOutcome.RemoveSecond : OffscreenOutcome.Stay;

    /// <summary>A wanderer that got its body back walks about the place it stands on now.</summary>
    public void Materialized(CreatureField field, World world, Handle creature)
    {
        _wishes[creature.Index] = Vector3.Zero;
        if (_walkerOf[creature.Index] < 0)
            return;
        ref var walker = ref _walkers[_walkerOf[creature.Index]];
        walker.Home = walker.Goal = field.Creatures[creature].Center;
        walker.Ticks = 0;
    }

    private int SpeedOf(Handle creature) => _walkerOf[creature.Index] < 0 ? OffscreenSpeed : Math.Max(1, (int)(_walkers[_walkerOf[creature.Index]].Pace * OffscreenSpeed));

    private Vector3 Walk(ref Walker walker, World world)
    {
        var center = _field.Creatures[walker.Creature].Center;
        if (walker.Ticks > 0)
        {
            walker.Ticks--;
            return Vector3.Zero;
        }
        var way = (walker.Goal - center) with { Y = 0f };
        if (way.Length() > Arrived && -walker.Ticks < GiveUpSeconds * world.TickRate)
        {
            walker.Ticks--;
            return Vector3.Normalize(way) * walker.Pace;
        }
        walker.Goal = NextGoal(walker, center, world);
        walker.Ticks = (int)(walker.Pause * world.TickRate);
        return Vector3.Zero;
    }

    private Vector3 NextGoal(in Walker walker, Vector3 center, World world)
    {
        var angle = world.NextFloat() * 2f * MathF.PI;
        var distance = walker.Radius * MathF.Sqrt(world.NextFloat());
        var goal = walker.Home + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * distance;
        var way = (goal - center) with { Y = 0f };
        // Not through walls; it would climb them.
        if (!_field.Surface.Raycast(center, way, out var hit))
            return goal;
        var length = way.Length();
        return center + way / length * MathF.Max(length * hit.Fraction - WallGap, 0f);
    }

    private static Vector3 Limited(Vector3 move) => move.LengthSquared() > 1f ? Vector3.Normalize(move) : move;

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static EmptyBrain Read(ParamReader reader, World world)
    {
        var field = world.Get<CreatureField>() ?? throw new FormatException($"state: {ModuleId} needs {CreatureField.ModuleId}");
        var brain = new EmptyBrain(field);
        brain.LoadState(reader, "");
        return brain;
    }

    // What the generated reader cannot know: the handles are those of creatures of the field.
    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (!Player.IsNone && !_field.IsAlive(Player))
            throw new FormatException($"state: {Prefix}player must be none or the handle of a creature that is alive");
        for (var i = 0; i < _walkers.Length; i++)
        {
            if (!_field.IsAlive(_walkers[i].Creature))
                throw new FormatException($"state: {Prefix}walker.{i}.creature must be the handle of a creature that is alive");
        }
        Bind();
    }
}
