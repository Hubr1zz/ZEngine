using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// Everything needed to build a prototype scene world: the engine's <see cref="CreatureSetup"/> (crowd spawns already
/// appended; its walkers are filled in from <see cref="Agents"/> when the world is built), the behavior of every body
/// plan, the scripted goals (x, z) of every creature and the chasers.
/// </summary>
public sealed record ProtoSetup(CreatureSetup Field, ImmutableArray<Behavior> Behaviors, ImmutableArray<ImmutableArray<Vector2>> Goals, ImmutableArray<ChaseAgentSetup> Agents)
{
    /// <summary>
    /// The engine part (<see cref="CreatureSetup.FromScene"/>), then the game's components: every creature's
    /// <see cref="BehaviorComponent"/> (one file per body), its <see cref="GoalComponent"/> entities, the
    /// <see cref="CrowdComponent"/> and, with navigation, the <see cref="ChaserComponent"/> creatures. Throws
    /// <see cref="FormatException"/> naming the entity.
    /// </summary>
    public static ProtoSetup FromScene(ComposedScene scene, Func<string, ParamFile> load)
    {
        var field = CreatureSetup.FromScene(scene, load);
        var creatures = CreatureSetup.Creatures(scene);
        var setup = new ProtoSetup(field, ReadBehaviors(creatures, field, load), ReadGoals(scene, creatures), ReadChasers(scene, creatures));
        if (scene.Single<CrowdComponent>() is { } crowd)
            setup = setup.WithCrowd(crowd.Component, IndexOf(creatures, crowd.Component.Target));
        setup.Validate();
        return setup;
    }

    private static ImmutableArray<Behavior> ReadBehaviors(ImmutableArray<ComposedEntity> creatures, CreatureSetup field, Func<string, ParamFile> load)
    {
        var paths = new string[field.Plans.Length];
        for (var i = 0; i < creatures.Length; i++)
        {
            var plan = field.Spawns[i].Plan;
            var path = creatures[i].Get<BehaviorComponent>().Source;
            paths[plan] ??= path;
            if (paths[plan] != path)
                throw new FormatException($"{creatures[i].Id}: body {field.Plans[plan].Name} already behaves as {paths[plan]}; creatures with the same body share one behavior");
        }
        return [.. paths.Select((path, plan) => Behavior.FromFile(load(path), field.Plans[plan].Name))];
    }

    private static ImmutableArray<ImmutableArray<Vector2>> ReadGoals(ComposedScene scene, ImmutableArray<ComposedEntity> creatures)
    {
        var goals = Enumerable.Range(0, creatures.Length).Select(_ => new List<Vector2>()).ToArray();
        foreach (var (entity, goal) in scene.Each<GoalComponent>().OrderBy(item => item.Component.Order))
        {
            var creature = IndexOf(creatures, goal.Creature);
            if (creature < 0)
                throw new FormatException($"{entity.Id}: goal.creature must be an entity with a 'creature'");
            goals[creature].Add(new Vector2(entity.Position.X, entity.Position.Z));
        }
        return [.. goals.Select(list => list.ToImmutableArray())];
    }

    private static ImmutableArray<ChaseAgentSetup> ReadChasers(ComposedScene scene, ImmutableArray<ComposedEntity> creatures)
    {
        var agents = ImmutableArray.CreateBuilder<ChaseAgentSetup>();
        for (var i = 0; i < creatures.Length; i++)
        {
            if (!creatures[i].TryGet<ChaserComponent>(out var chaser))
                continue;
            if (chaser.Target.IsNone)
                throw new FormatException($"{creatures[i].Id}: chaser.target names no entity");
            agents.Add(new ChaseAgentSetup(i, IndexOf(creatures, chaser.Target), scene.Find(chaser.Target.Id)!.Position));
        }
        foreach (var (entity, _) in scene.Each<ChaserComponent>())
        {
            if (!creatures.Contains(entity))
                throw new FormatException($"{entity.Id}: a chaser needs a 'creature'");
        }
        return agents.ToImmutable();
    }

    // Crowd creatures cycle through the plans at random spots; with a target (a creature index, not -1) they all chase it.
    private ProtoSetup WithCrowd(CrowdComponent crowd, int target)
    {
        var scripted = Field.Spawns.Length;
        if (crowd.Count > CreatureSetup.MaxCreatures - scripted)
            throw new FormatException($"crowd.count must be at most {CreatureSetup.MaxCreatures - scripted}");
        if (target < 0 && !crowd.Target.IsNone)
            throw new FormatException($"crowd.target: '{crowd.Target.Id}' has no 'creature'");
        var spawns = Field.Spawns.ToBuilder();
        var goals = Goals.ToBuilder();
        var agents = Agents.ToBuilder();
        var random = crowd.Seed;
        for (var j = 0; j < crowd.Count; j++)
        {
            var x = (Unit(ref random) * 2f - 1f) * crowd.Spread;
            var z = (Unit(ref random) * 2f - 1f) * crowd.Spread;
            spawns.Add(new CreatureSpawn(j % Field.Plans.Length, new Vector2(x, z), Unit(ref random) * 2f * MathF.PI));
            goals.Add([]);
            if (target >= 0)
                agents.Add(new ChaseAgentSetup(scripted + j, target, Vector3.Zero));
        }
        return this with { Field = Field with { Spawns = spawns.ToImmutable() }, Goals = goals.ToImmutable(), Agents = agents.ToImmutable() };
    }

    private static int IndexOf(ImmutableArray<ComposedEntity> creatures, EntityRef entity) => creatures.IndexOf(creatures.FirstOrDefault(creature => creature.Id == entity.Id)!);

    /// <summary>Throws if the parts do not fit together: one behavior per plan, goals per creature, chasers only with navigation.</summary>
    public void Validate()
    {
        if (Behaviors.Length != Field.Plans.Length)
            throw new FormatException($"setup: {Field.Plans.Length} plan(s) need as many behaviors, got {Behaviors.Length}");
        for (var i = 0; i < Behaviors.Length; i++)
            Behaviors[i].Validate($"setup behavior {i} ");
        if (Goals.Length != Field.Spawns.Length || Goals.Any(goals => goals.Length > Intent.MaxGoals))
            throw new FormatException($"setup: one goal list per creature with at most {Intent.MaxGoals} goals");
        if (Agents.Length > 0 && Field.Nav == null)
            throw new FormatException("setup: chasers need a 'navigation' component");
        ValidateAgents(Agents, Field.Spawns.Length);
    }

    /// <summary>Throws unless chasers are in creature order, one per creature at most, each chasing another existing creature or nothing.</summary>
    public static void ValidateAgents(ImmutableArray<ChaseAgentSetup> agents, int creatureCount)
    {
        for (var k = 0; k < agents.Length; k++)
        {
            var agent = agents[k];
            if (agent.Creature < 0 || agent.Creature >= creatureCount || (k > 0 && agent.Creature <= agents[k - 1].Creature))
                throw new FormatException($"chase agent {k}: creature must be an existing creature, agents in increasing creature order");
            if (agent.Chase < -1 || agent.Chase >= creatureCount || agent.Chase == agent.Creature)
                throw new FormatException($"chase agent {k}: chase must be -1 or another existing creature");
        }
    }

    /// <summary>
    /// The world of this setup: modules <see cref="PlaceholderPoint"/>, <see cref="CreatureField"/> (walkers = the chasers'
    /// creatures) and <see cref="ProtoBrain"/>, in that step order.
    /// </summary>
    public World CreateWorld(ulong seed, int tickRate)
    {
        Validate();
        var world = new World(seed, tickRate, ProtoGame.InputLayout);
        world.AddModule(new PlaceholderPoint());
        var nav = Field.Nav == null ? null : Field.Nav with { Walkers = [.. Agents.Select(agent => agent.Creature)] };
        var field = CreatureField.Create(Field with { Nav = nav });
        world.AddModule(field);
        try
        {
            world.AddModule(ProtoBrain.Create(field, this));
        }
        catch
        {
            world.Dispose();
            throw;
        }
        return world;
    }

    // SplitMix64 step mapped to [0, 1): crowd placement is a pure function of the crowd seed.
    private static float Unit(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return ((z ^ (z >> 31)) >> 40) * (1f / (1UL << 24));
    }
}
