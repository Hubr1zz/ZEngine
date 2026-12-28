using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>What a creature of a <see cref="CreatureField"/> is at the moment.</summary>
public enum CreatureForm
{
    /// <summary>A body that steps every tick.</summary>
    Entity,
    /// <summary>A place on the <see cref="OffscreenGraph"/> (<see cref="OffscreenTravel"/>) that moves every few ticks.</summary>
    Abstract,
    /// <summary>Not in the world: an empty slot, or a creature removed in this tick, whose slot is free when the tick ends.</summary>
    Gone,
}

/// <summary>
/// Where a creature in abstract form is: on the straight way from <see cref="Origin"/> to node <see cref="To"/>,
/// <see cref="Traveled"/> millimeters along, or at rest on <see cref="Origin"/> when <see cref="To"/> is -1.
/// </summary>
/// <param name="From">The node <see cref="Origin"/> is, or -1 when it is the place the creature gave up its body.</param>
/// <param name="Speed">Millimeters per second.</param>
public readonly record struct OffscreenTravel(int From, Vector3 Origin, int To, long Traveled, int Speed);

/// <summary>The answer of a game to "where next": a neighbor node and a speed in millimeters per second.</summary>
public readonly record struct OffscreenMove(int To, int Speed)
{
    /// <summary>Stays on its node; it is asked again at its next turn.</summary>
    public static OffscreenMove Stay => new(-1, 0);
}

/// <summary>What becomes of two creatures in abstract form that met.</summary>
public enum OffscreenOutcome
{
    Stay,
    /// <summary>The first one leaves the world (<see cref="CreatureForm.Gone"/>).</summary>
    RemoveFirst,
    RemoveSecond,
}

/// <summary>
/// What decides for the creatures in abstract form; the game supplies it, beside its <see cref="ICreatureDriver"/>. All
/// calls come on the simulation thread in slot order and may draw from the world's generator. Whatever the game
/// keeps per creature (species, needs, goals) is its own state.
/// </summary>
public interface IOffscreenDriver
{
    /// <summary>The creature gives up its body and sets out for node <paramref name="toward"/>: how fast, in millimeters per second.</summary>
    int Abstracted(CreatureField field, World world, Handle creature, int toward);

    /// <summary>The creature is on <paramref name="node"/> with nowhere to go: one of the node's neighbors, or <see cref="OffscreenMove.Stay"/>.</summary>
    OffscreenMove Decide(CreatureField field, World world, Handle creature, int node);

    /// <summary>
    /// Two creatures in abstract form are within the meeting distance of each other on the graph; <paramref name="first"/>
    /// has the lower slot. Called again at every turn of <paramref name="second"/> while they stay that near.
    /// </summary>
    OffscreenOutcome Meet(CreatureField field, World world, Handle first, Handle second);

    /// <summary>The creature has a body again, standing where it was.</summary>
    void Materialized(CreatureField field, World world, Handle creature)
    {
    }
}

public sealed partial class CreatureField
{
    private const string OffscreenKey = Prefix + "offscreen";
    private const string ArrivalPrefix = "spawn.";

    /// <summary>Without a driver a creature that gives up its body walks to the nearest node at this speed (mm/s) and stays.</summary>
    private const int DefaultSpeed = 1000;

    /// <summary>A body is put on the first floor found from this far above its place to this far below (m).</summary>
    private const float GroundProbeUp = 0.5f;
    private const float GroundProbeDown = 6f;

    [StateByHand("Write: creature.<i>.form")] private readonly CreatureForm[] _forms;
    [StateByHand("Write: creature.<i>.travel.*")] private readonly OffscreenTravel[] _travels;
    [NotState("a check of the setup against the stream, made once per process")] private bool _radiiChecked;

    /// <summary>The graph and the numbers of the abstract form, or null in a world where every creature keeps its body.</summary>
    [StateByHand("Write: field.offscreen and offscreen.*")]
    public OffscreenSetup? Offscreen { get; }

    /// <summary>Decides for the creatures in abstract form; not state.</summary>
    [NotState("the module that decides writes its own state")]
    public IOffscreenDriver? OffscreenDriver { get; set; }

    /// <summary>
    /// The point bodies are kept around, from the world's state only; not state itself. Null: the focus of the world's
    /// <see cref="WorldStream"/> (<see cref="IGame.Focus"/>). Without either no creature changes form.
    /// </summary>
    [NotState("set by the host; reads the state of the world")]
    public Func<World, Vector3?>? Focus { get; set; }

    /// <summary>Form of the creature in slot <paramref name="slot"/>; <see cref="CreatureForm.Gone"/> when the slot is empty.</summary>
    public CreatureForm FormOf(int slot) => _forms[slot];

    /// <summary>Form of the creature; <see cref="CreatureForm.Gone"/> when the handle is stale.</summary>
    public CreatureForm FormOf(Handle creature) => _slots.IsAlive(creature) ? _forms[creature.Index] : CreatureForm.Gone;

    public bool IsEntity(int slot) => _forms[slot] == CreatureForm.Entity;

    public bool IsEntity(Handle creature) => FormOf(creature) == CreatureForm.Entity;

    /// <summary>Where on the graph the creature in slot <paramref name="slot"/> is; meaningless for one that has its body and for an empty slot.</summary>
    public OffscreenTravel TravelOf(int slot) => _travels[slot];

    /// <inheritdoc cref="TravelOf(int)"/>
    public OffscreenTravel TravelOf(Handle creature)
    {
        RequireAlive(creature);
        return _travels[creature.Index];
    }

    /// <summary>Where a creature is in any form: its middle, its place on the graph, or where it left the world. Throws when the handle is stale.</summary>
    public Vector3 PositionOf(Handle creature)
    {
        RequireAlive(creature);
        return PositionOf(creature.Index);
    }

    /// <summary>The same for the creature in slot <paramref name="slot"/>; the origin for an empty one.</summary>
    public Vector3 PositionOf(int slot)
    {
        if (_forms[slot] == CreatureForm.Entity)
            return BodyAt(slot).Center;
        var travel = _travels[slot];
        if (travel.To < 0 || _forms[slot] == CreatureForm.Gone)
            return travel.Origin;
        return Vector3.Lerp(travel.Origin, Offscreen!.Graph.Nodes[travel.To].Position, Math.Clamp(travel.Traveled / (float)SegmentLength(travel), 0f, 1f));
    }

    // Length in millimeters of the way a travel is on.
    private int SegmentLength(in OffscreenTravel travel)
    {
        var graph = Offscreen!.Graph;
        if (travel.From >= 0)
            return graph.Length(travel.From, travel.To);
        return Math.Max(1, (int)MathF.Round(Vector3.Distance(travel.Origin, graph.Nodes[travel.To].Position) * 1000f));
    }

    // Serial, before anybody thinks: bodies far from the focus are given up, the abstract creatures whose turn it is
    // move, decide and meet, and those near the focus get a body. Everything in creature order and from state alone.
    private void StepForms(World world)
    {
        if (Offscreen is not { } offscreen)
            return;
        if (!_radiiChecked && _stream?.Source is { } source)
        {
            _radiiChecked = true;
            // A world kept whole has every cell active, whatever its radius says.
            if (!source.Settings.IsResident && offscreen.MaterializeRadius + FreezeRadius > source.Settings.ActiveRadius)
                throw new FormatException($"offscreen: materialize_radius {offscreen.MaterializeRadius} plus {FreezeRadius} m must not exceed the world's stream.active_radius {source.Settings.ActiveRadius}: a body would stand on cells that are not active");
        }
        var focus = Focus?.Invoke(world) ?? _stream?.FocusOf(world);
        var hasFocus = focus is { } point && float.IsFinite(point.LengthSquared());
        var near = offscreen.MaterializeRadius * offscreen.MaterializeRadius;
        if (hasFocus)
        {
            // Beyond the outer radius, or where the ground went away under it; one near the focus waits for its ground instead.
            var limit = offscreen.AbstractRadius * offscreen.AbstractRadius;
            for (var i = 0; i < HighWater; i++)
            {
                if (_forms[i] != CreatureForm.Entity)
                    continue;
                var center = _bodies[i]!.Center;
                if (!float.IsFinite(center.LengthSquared()))
                    continue;
                var distance = Vector3.DistanceSquared(center, focus!.Value);
                if (distance > limit || (distance > near && IsFrozen(i)))
                    GiveUpBody(world, i, center);
            }
        }
        var first = (int)((offscreen.Interval - world.Tick % offscreen.Interval) % offscreen.Interval);
        for (var i = first; i < HighWater; i += offscreen.Interval)
        {
            if (_forms[i] == CreatureForm.Abstract)
                TakeTurn(world, offscreen, i);
        }
        if (!hasFocus)
            return;
        for (var i = 0; i < HighWater; i++)
        {
            if (_forms[i] != CreatureForm.Abstract)
                continue;
            var place = PositionOf(i);
            if (Vector3.DistanceSquared(place, focus!.Value) <= near && (_stream == null || _stream.IsActiveAround(place, FreezeRadius)) && TryGround(place, out var ground))
                TakeBody(world, i, ground);
        }
    }

    private void GiveUpBody(World world, int index, Vector3 place)
    {
        var toward = Offscreen!.Graph.Nearest(place);
        var speed = OffscreenDriver?.Abstracted(this, world, _slots.HandleAt(index), toward) ?? DefaultSpeed;
        // The game may have removed it when asked; the same goes for the questions below.
        if (_forms[index] == CreatureForm.Gone)
            return;
        _forms[index] = CreatureForm.Abstract;
        _travels[index] = new OffscreenTravel(-1, place, toward, 0, Math.Max(speed, 0));
        // The body left in memory is the one a state read back would make, so nothing can come to depend on the old one.
        _bodies[index]!.Restand(place, 0f);
        Nav?.Restart(index);
    }

    private void TakeBody(World world, int index, Vector3 ground)
    {
        var travel = _travels[index];
        var yaw = 0f;
        if (travel.To >= 0)
        {
            var way = (Offscreen!.Graph.Nodes[travel.To].Position - travel.Origin) with { Y = 0f };
            if (way.LengthSquared() > 1e-6f)
                yaw = MathUtil.YawPitchFromForward(way).Yaw;
        }
        _bodies[index]!.Restand(ground, yaw);
        _forms[index] = CreatureForm.Entity;
        _travels[index] = default;
        Nav?.Restart(index);
        OffscreenDriver?.Materialized(this, world, _slots.HandleAt(index));
    }

    // The floor under a place on the graph; with navigation it must be on the surface graph.
    private bool TryGround(Vector3 place, out Vector3 ground)
    {
        ground = default;
        if (!Surface.Raycast(place + new Vector3(0f, GroundProbeUp, 0f), new Vector3(0f, -(GroundProbeUp + GroundProbeDown), 0f), out var hit) || hit.Normal.Y < 0.5f)
            return false;
        if (Nav != null && Nav.Graph.Nearest(hit.Point, Vector3.UnitY).IsNone)
            return false;
        ground = hit.Point;
        return true;
    }

    private void TakeTurn(World world, OffscreenSetup offscreen, int index)
    {
        var graph = offscreen.Graph;
        var travel = _travels[index];
        if (travel.To >= 0)
        {
            var traveled = travel.Traveled + (long)travel.Speed * offscreen.Interval / world.TickRate;
            if (traveled >= SegmentLength(travel))
            {
                travel = new OffscreenTravel(travel.To, graph.Nodes[travel.To].Position, -1, 0, 0);
                _bodies[index]!.Restand(travel.Origin, 0f);
            }
            else
            {
                travel = travel with { Traveled = traveled };
            }
        }
        if (travel.To < 0 && OffscreenDriver is { } driver)
        {
            var move = driver.Decide(this, world, _slots.HandleAt(index), travel.From);
            if (_forms[index] == CreatureForm.Gone)
                return;
            if (move.To >= 0 && move.To < graph.Nodes.Length && move.Speed > 0 && graph.Length(travel.From, move.To) > 0)
                travel = travel with { To = move.To, Speed = move.Speed };
        }
        _travels[index] = travel;
        if (OffscreenDriver is not { } rules)
            return;
        var reach = (long)MathF.Round(offscreen.MeetDistance * 1000f);
        for (var other = 0; other < index; other++)
        {
            if (_forms[other] != CreatureForm.Abstract || !AreWithin(graph, _travels[other], _travels[index], reach))
                continue;
            var outcome = rules.Meet(this, world, _slots.HandleAt(other), _slots.HandleAt(index));
            if (outcome == OffscreenOutcome.RemoveFirst)
                Remove(_slots.HandleAt(other));
            if (outcome == OffscreenOutcome.RemoveSecond)
                Remove(_slots.HandleAt(index));
            if (_forms[index] == CreatureForm.Gone)
                return;
        }
    }

    // A travel as a stretch between two nodes: how far it is from each of them. A creature still on its way from the
    // place it gave up its body is on no edge yet.
    private static bool TryStretch(OffscreenGraph graph, in OffscreenTravel travel, out (int Node, long Distance) near, out (int Node, long Distance) far)
    {
        near = far = default;
        if (travel.From < 0)
            return false;
        if (travel.To < 0)
        {
            near = far = (travel.From, 0);
            return true;
        }
        near = (travel.From, travel.Traveled);
        far = (travel.To, graph.Length(travel.From, travel.To) - travel.Traveled);
        return true;
    }

    // Along the graph: on the same edge, or around a node both are next to.
    private static bool AreWithin(OffscreenGraph graph, in OffscreenTravel a, in OffscreenTravel b, long reach)
    {
        // Most pairs have no node in common: told apart before any edge is looked up.
        if (a.From < 0 || b.From < 0)
            return false;
        if (a.From != b.From && a.From != b.To && (a.To < 0 || (a.To != b.From && a.To != b.To)))
            return false;
        if (!TryStretch(graph, a, out var aNear, out var aFar) || !TryStretch(graph, b, out var bNear, out var bFar))
            return false;
        // The same edge, either way round: the gap between them.
        if (aNear.Node == bNear.Node && aFar.Node == bFar.Node)
            return Math.Abs(aNear.Distance - bNear.Distance) <= reach;
        if (aNear.Node == bFar.Node && aFar.Node == bNear.Node)
            return Math.Abs(aNear.Distance - bFar.Distance) <= reach;
        return Shares(aNear, bNear, reach) || Shares(aNear, bFar, reach) || Shares(aFar, bNear, reach) || Shares(aFar, bFar, reach);
    }

    private static bool Shares((int Node, long Distance) a, (int Node, long Distance) b, long reach) => a.Node == b.Node && a.Distance + b.Distance <= reach;

    private void WriteCreature(ParamWriter writer, int index, string prefix)
    {
        if (_slots.PhaseAt(index) == SlotPhase.Spawning)
        {
            _arrivals[index].WriteState(writer, prefix + ArrivalPrefix);
            return;
        }
        writer.Set(prefix + "form", FormName(_forms[index]));
        if (_forms[index] == CreatureForm.Entity)
        {
            _bodies[index]!.Write(writer, prefix);
            return;
        }
        var travel = _travels[index];
        writer.Set(prefix + "plan", _bodies[index]!.PlanIndex);
        writer.Set(prefix + "travel.from", travel.From);
        TerrainDesc.WriteVector(writer, prefix + "travel.origin", travel.Origin);
        writer.Set(prefix + "travel.to", travel.To);
        writer.Set(prefix + "travel.traveled", travel.Traveled);
        writer.Set(prefix + "travel.speed", travel.Speed);
    }

    private static Arrival ReadArrival(ParamReader reader, string prefix, int planCount)
    {
        var arrival = Arrival.ReadState(reader, prefix + ArrivalPrefix);
        if (arrival.Plan < 0 || arrival.Plan >= planCount)
            throw new FormatException($"state: {reader.Prefix}{prefix}{ArrivalPrefix}plan {arrival.Plan} is out of range");
        return arrival;
    }

    private static Creature ReadCreature(ParamReader reader, string prefix, IReadOnlyList<CreaturePlan> plans, SlotPhase phase, out CreatureForm form, out OffscreenTravel travel)
    {
        travel = default;
        var name = reader.GetString(prefix + "form");
        form = name switch
        {
            "entity" => CreatureForm.Entity,
            "abstract" => CreatureForm.Abstract,
            "gone" => CreatureForm.Gone,
            _ => throw new FormatException($"state: {reader.Prefix}{prefix}form must be entity, abstract or gone, got '{name}'"),
        };
        if ((form == CreatureForm.Gone) != (phase == SlotPhase.Removing))
            throw new FormatException($"state: {reader.Prefix}{prefix}form must be gone exactly when the phase of its slot is removing");
        if (form == CreatureForm.Entity)
            return Creature.Read(reader, prefix, plans);
        var plan = reader.GetInt32(prefix + "plan");
        if (plan < 0 || plan >= plans.Count)
            throw new FormatException($"state: {reader.Prefix}{prefix}plan {plan} is out of range");
        travel = new OffscreenTravel(reader.GetInt32(prefix + "travel.from"), TerrainDesc.ReadVector(reader, prefix + "travel.origin"), reader.GetInt32(prefix + "travel.to"), reader.GetInt64(prefix + "travel.traveled"), reader.GetInt32(prefix + "travel.speed"));
        return Creature.Place(plans[plan], plan, travel.Origin, 0f);
    }

    // The offscreen part of the state, and the check of every travel against its graph.
    private static OffscreenSetup? ReadOffscreen(ParamReader reader, SlotTable slots, CreatureForm[] forms, OffscreenTravel[] travels)
    {
        var has = reader.GetInt32(OffscreenKey);
        if (has is not (0 or 1))
            throw new FormatException($"state: {OffscreenKey} must be 0 or 1, got {has}");
        var offscreen = has == 1 ? OffscreenSetup.Read(reader) : null;
        var nodes = offscreen?.Graph.Nodes.Length ?? 0;
        for (var i = 0; i < forms.Length; i++)
        {
            if (forms[i] == CreatureForm.Entity || !slots.IsAliveAt(i))
                continue;
            var travel = travels[i];
            var onGraph = travel.From >= -1 && travel.From < nodes && travel.To >= -1 && travel.To < nodes && travel.Traveled >= 0 && travel.Speed >= 0;
            if (forms[i] == CreatureForm.Abstract)
                onGraph &= offscreen != null && (travel.From >= 0 || travel.To >= 0) && (travel.From < 0 || travel.To < 0 || offscreen.Graph.Length(travel.From, travel.To) > 0);
            if (!onGraph)
                throw new FormatException($"state: creature.{i}.travel.* is not a place on the offscreen graph");
        }
        return offscreen;
    }

    private static string FormName(CreatureForm form) => form switch
    {
        CreatureForm.Entity => "entity",
        CreatureForm.Abstract => "abstract",
        _ => "gone",
    };
}
