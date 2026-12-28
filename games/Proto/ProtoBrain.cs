using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// The prototype game's creature driver and world module <see cref="ModuleId"/>. The first creature is the player's: the input axes
/// (<c>player.move_x</c>, <c>player.move_z</c>, world space) steer it when not centered. Each tick, before the bodies step,
/// it updates every non-navigating creature's <see cref="Intent"/> in creature order (the autopilots draw from the world's
/// generator), then lets every <see cref="ChaseAgent"/> think in creature order, then splits the search budget; in the
/// body shards a navigating creature takes its wish from its walker, any other the wish its intent chose. Its own
/// <see cref="Step"/> does nothing: the <see cref="CreatureField"/> calls it as its <see cref="ICreatureDriver"/>.
/// State: <c>proto.behavior.&lt;i&gt;.*</c>, <c>intent.creature.&lt;i&gt;.*</c> and, with navigation, <c>chase.*</c>.
/// </summary>
[State]
public sealed partial class ProtoBrain : ICreatureDriver, IWorldModule
{
    [Id("proto.brain")] public const string ModuleId = "proto.brain";

    [NotState("the field module of the world")] private readonly CreatureField _field;
    [StateField("proto.behavior", Length = nameof(PlanCount))] private List<Behavior> _behaviors = [];
    [StateField("intent.creature", CountKey = "intent.creature_count", MaxCount = CreatureSetup.MaxCreatures)] private ImmutableArray<Intent> _intents = [];
    [NotState("the agent per slot, rebuilt by Bind")] private readonly ChaseAgent?[] _byCreature;
    [NotState("the wishes of the tick that is running")] private readonly Vector3[] _wishes;

    private ProtoBrain(CreatureField field)
    {
        _field = field;
        _byCreature = new ChaseAgent?[field.Capacity];
        _wishes = new Vector3[field.Capacity];
    }

    // One behavior per body plan of the field, so the state needs no count for them.
    private int PlanCount => _field.Plans.Count;

    private bool HasNav => _field.Nav != null;

    public string Id => ModuleId;

    /// <summary>Behavior per body plan, in plan order.</summary>
    public IReadOnlyList<Behavior> Behaviors => _behaviors;

    /// <summary>Intent per slot (a navigating creature's stays as it was, that of an empty slot means nothing).</summary>
    public ImmutableArray<Intent> Intents => _intents;

    /// <summary>Chasers in slot order; each has the walker of the same creature.</summary>
    [StateField("chase.agent", CountKey = "chase.agent_count", When = nameof(HasNav))]
    public ImmutableArray<ChaseAgent> Agents { get; private set; } = [];

    /// <summary>The chaser driving creature <paramref name="creature"/>, or null.</summary>
    public ChaseAgent? AgentOf(Handle creature) => _field.IsAlive(creature) ? _byCreature[creature.Index] : null;

    /// <summary>Builds the driver of <paramref name="field"/> from the scene setup and installs it as the field's driver.</summary>
    public static ProtoBrain Create(CreatureField field, ProtoSetup setup)
    {
        var intents = ImmutableArray.CreateBuilder<Intent>(setup.Field.Spawns.Length);
        for (var i = 0; i < setup.Field.Spawns.Length; i++)
        {
            var spawn = setup.Field.Spawns[i].Position;
            var goals = setup.Goals[i].Select(goal => new Vector3(goal.X, Creature.SurfaceTop(field.Collision, goal.X, goal.Y), goal.Y)).ToImmutableArray();
            var start = new Vector3(spawn.X, Creature.SurfaceTop(field.Collision, spawn.X, spawn.Y), spawn.Y);
            intents.Add(Intent.Create(goals, start));
        }
        var agents = ImmutableArray.CreateBuilder<ChaseAgent>(setup.Agents.Length);
        foreach (var agent in setup.Agents)
        {
            var chaser = new ChaseAgent(field.HandleAt(agent.Creature), agent.Chase >= 0 ? field.HandleAt(agent.Chase) : Handle.None, agent.Goal);
            chaser.Resolve(field.Nav!, field.Creatures[agent.Creature].PlanIndex, field.HasTerrain);
            agents.Add(chaser);
        }
        var brain = new ProtoBrain(field) { _behaviors = [.. setup.Behaviors], _intents = intents.MoveToImmutable(), Agents = agents.MoveToImmutable() };
        brain.Bind();
        return brain;
    }

    // After the state members are set: what is derived from them, and the field starts asking this brain.
    private void Bind()
    {
        Array.Clear(_byCreature);
        foreach (var agent in Agents)
            _byCreature[agent.Creature.Index] = agent;
        _field.Driver = this;
    }

    /// <summary>Replaces the behavior of body plan <paramref name="index"/> (hot reload); takes effect on the next tick and goes into the state.</summary>
    public void SetBehavior(int index, Behavior behavior)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _behaviors.Count);
        behavior.Validate("behavior");
        _behaviors[index] = behavior;
    }

    public void Think(CreatureField field, World world, InputFrame input)
    {
        var steer = new Vector3(InputFrame.AxisToFloat(input.GetAxis(PlaceholderActions.MoveX)), 0f, InputFrame.AxisToFloat(input.GetAxis(PlaceholderActions.MoveZ)));
        var nav = field.Nav;
        for (var i = 0; i < field.Creatures.Length; i++)
        {
            var handle = field.HandleAt(i);
            if (!field.IsEntity(handle) || nav?.WalkerOf(handle) != null)
                continue;
            var creature = field.Creatures[i];
            _wishes[i] = _intents[i].Update(_behaviors[creature.PlanIndex], creature.Chunks[0].Position, handle == Handle.First ? steer : Vector3.Zero, world, field);
        }
        if (nav == null)
            return;
        foreach (var agent in Agents)
            agent.Think(nav, field, _behaviors, world);
        nav.SplitBudget(world.Tick);
    }

    public Vector3 Act(Handle creature, ISurfaceQuery query)
    {
        var agent = _byCreature[creature.Index];
        if (agent == null)
            return _wishes[creature.Index];
        var body = _field.Creatures[creature];
        return agent.Act(_field.Nav!, body, _behaviors[body.PlanIndex]);
    }

    /// <summary>What it kept for the creature must not pass on to the next one in the slot; whoever chased it finds the handle stale.</summary>
    public void Removed(CreatureField field, World world, Handle creature)
    {
        _wishes[creature.Index] = Vector3.Zero;
        _intents = _intents.SetItem(creature.Index, Intent.Idle);
        if (_byCreature[creature.Index] is not { } agent)
            return;
        _byCreature[creature.Index] = null;
        Agents = Agents.Remove(agent);
    }

    /// <summary>Its autopilot walks to random goals; with a walker it stands until somebody makes it chase.</summary>
    public void Spawned(CreatureField field, World world, Handle creature)
    {
        while (_intents.Length <= creature.Index)
            _intents = _intents.Add(Intent.Idle);
        _intents = _intents.SetItem(creature.Index, Intent.Create([], field.Creatures[creature].Chunks[0].Position));
    }

    public void Step(World world, InputFrame input)
    {
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    /// <summary>Reads what <see cref="Write"/> wrote; the <see cref="CreatureField"/> must already be in <paramref name="world"/>.</summary>
    public static ProtoBrain Read(ParamReader reader, World world)
    {
        var field = world.Get<CreatureField>() ?? throw new FormatException($"state: module {ModuleId} needs {CreatureField.ModuleId} before it in world.modules");
        var brain = new ProtoBrain(field);
        brain.LoadState(reader, "");
        return brain;
    }

    // What the generated reader cannot know: who is in the field, and that every agent has a walker of its navigation.
    partial void OnStateRead(ParamReader reader, string prefix)
    {
        for (var i = _intents.Length; i < _field.Creatures.Length; i++)
        {
            if (!_field.HandleAt(i).IsNone)
                throw new FormatException($"state: intent.creature_count {_intents.Length} must be above every slot with a creature, such as {i}");
        }
        if (_field.Nav is { } nav)
            ValidateAgents(nav);
        Bind();
    }

    private void ValidateAgents(NavSystem nav)
    {
        for (var k = 0; k < Agents.Length; k++)
        {
            var agent = Agents[k];
            if (nav.WalkerOf(agent.Creature) == null || (k > 0 && agent.Creature.Index <= Agents[k - 1].Creature.Index))
                throw new FormatException($"state: chase.agent.{k}.creature must be the creature of a walker, agents in slot order");
            if (agent.Chase == agent.Creature)
                throw new FormatException($"state: chase.agent.{k}.chase must be none or another creature");
        }
    }
}
