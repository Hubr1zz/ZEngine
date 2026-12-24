using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// The rules of the herd: creatures come at random places and go at random while the world runs, the walkers among them
/// find their way to their corner, the others walk in circles; without a body they roam a small graph. Each means nothing;
/// together they use every way a creature can come, change and go.
/// </summary>
[State]
internal sealed partial class HerdBrain : ICreatureDriver, IOffscreenDriver, IWorldModule
{
    public const string ModuleId = "herd.brain";

    public static readonly ImmutableArray<Vector3> Corners = [new(3f, 0f, 3f), new(-3f, 0f, 3f), new(-3f, 0f, -3f), new(3f, 0f, -3f)];

    [NotState("the field module of the world")] private readonly CreatureField _field;
    [NotState("the wishes of the tick that is running")] private readonly Vector3[] _wishes;
    /// <summary>Ticks each creature has lived, by slot: what a game keeps beside the field.</summary>
    [StateField("herd.age", Length = nameof(Capacity))] private int[] _ages;
    /// <summary>One in this many ticks somebody comes, or goes; 0: never.</summary>
    [StateField("herd.churn")] private int _churn;
    [StateField("herd.came")] private int _came;
    [StateField("herd.went")] private int _went;
    [StateField("herd.refused")] private int _refused;

    public HerdBrain(CreatureField field, int churn = 0)
    {
        _field = field;
        _churn = churn;
        _wishes = new Vector3[field.Capacity];
        _ages = new int[field.Capacity];
        field.Driver = this;
        field.OffscreenDriver = this;
    }

    public string Id => ModuleId;

    private int Capacity => _field.Capacity;

    public int Came => _came;

    public int Went => _went;

    public int Refused => _refused;

    public int Churn
    {
        set => _churn = value;
    }

    public int AgeOf(Handle creature) => _ages[creature.Index];

    public void Think(CreatureField field, World world, InputFrame input)
    {
        if (_churn > 0 && world.NextUInt64() % (ulong)_churn == 0)
        {
            var place = new Vector2(world.NextFloat() * 8f - 4f, world.NextFloat() * 8f - 4f);
            var spawn = new CreatureSpawn((int)(world.NextUInt64() % (ulong)field.Plans.Count), place, world.NextFloat() * MathF.Tau);
            if (!field.TrySpawn(spawn, isWalker: field.Nav != null && world.NextFloat() < 0.5f, out _))
                _refused++;
        }
        if (_churn > 0 && field.Creatures.Length > 0 && world.NextUInt64() % (ulong)_churn == 0)
            field.Remove(field.HandleAt((int)(world.NextUInt64() % (ulong)field.Creatures.Length)));
        for (var i = 0; i < field.Creatures.Length; i++)
        {
            var creature = field.HandleAt(i);
            if (creature.IsNone)
                continue;
            _ages[i]++;
            if (!field.IsEntity(creature))
                continue;
            if (field.Nav?.WalkerOf(creature) is { } walker)
                field.Nav.Seek(walker, field.Creatures[i], field.Nav.Graph.Nearest(Corners[i % Corners.Length], Vector3.UnitY));
            var angle = i * 0.7f + _ages[i] * 0.01f;
            _wishes[i] = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * 0.8f;
        }
        field.Nav?.SplitBudget(world.Tick);
    }

    public Vector3 Act(Handle creature, ISurfaceQuery query)
    {
        if (_field.Nav?.WalkerOf(creature) is not { } walker)
            return _wishes[creature.Index];
        var nav = _field.Nav!;
        nav.Expand(walker);
        return nav.Arrived(walker, _field.Creatures[creature], 0.4f) ? Vector3.Zero : nav.Steer(walker, _field.Creatures[creature]);
    }

    public void Removed(CreatureField field, World world, Handle creature)
    {
        Assert.False(field.IsAlive(creature));
        _ages[creature.Index] = 0;
        _went++;
    }

    public void Spawned(CreatureField field, World world, Handle creature)
    {
        Assert.True(field.IsEntity(creature));
        Assert.Equal(0, _ages[creature.Index]);
        _came++;
    }

    public int Abstracted(CreatureField field, World world, Handle creature, int toward) => 2000;

    public OffscreenMove Decide(CreatureField field, World world, Handle creature, int node)
    {
        var edges = field.Offscreen!.Graph.Edges(node);
        return new OffscreenMove(edges[(int)(world.NextUInt64() % (ulong)edges.Length)].To, 2000);
    }

    public OffscreenOutcome Meet(CreatureField field, World world, Handle first, Handle second) => world.NextUInt64() % 16 == 0 ? OffscreenOutcome.RemoveFirst : OffscreenOutcome.Stay;

    public void Step(World world, InputFrame input)
    {
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static HerdBrain Read(ParamReader reader, World world)
    {
        var brain = new HerdBrain(world.Get<CreatureField>()!);
        brain.LoadState(reader, "");
        return brain;
    }
}

/// <summary>A game whose creatures come and go while it runs, on a small terrain with navigation and an offscreen graph.</summary>
internal sealed class HerdGame : IGame
{
    public const int Capacity = 10;

    private readonly int _parallelism;

    public HerdGame(int parallelism = 1)
    {
        _parallelism = parallelism;
        Modules = new WorldModuleRegistry().RegisterEngineModules();
        Modules.Register(HerdBrain.ModuleId, HerdBrain.Read);
    }

    public string Name => "herd";

    public InputLayout Input { get; } = new([]);

    public WorldModuleRegistry Modules { get; }

    public string AssetRoot => "tests/ZEngine.Tests";

    public IReadOnlyDictionary<string, string> Scenes { get; } = new Dictionary<string, string>();

    public static CreatureSetup Setup
    {
        get
        {
            var terrain = new TerrainDesc { Seed = 1, Size = 12f, Cell = 0.5f, Blocks = [new TerrainBlock(new Vector3(0f, 0.5f, 0f), new Vector3(1f, 1f, 3f))] };
            var nodes = HerdBrain.Corners.Select((corner, i) => new OffscreenNode($"entity.n{i}", OffscreenNodeKind.Placed, "corner", corner * 1.6f)).ToImmutableArray();
            var nav = new NavSetup(new NavBuildParams(), new NavBudgetParams(1500, 400, 100), [1]);
            ImmutableArray<CreatureSpawn> spawns = [new(0, new Vector2(-2f, 0f), 0f, Scene: "entity.first"), new(1, new Vector2(2f, 0f), 0f, Scene: "entity.second")];
            return new CreatureSetup(terrain, [EngineScenes.Lizard, CreaturePlan.FromFile(EngineScenes.Load(EngineScenes.HexapodFile))], spawns, nav, new OffscreenSetup(new OffscreenGraph(nodes, [(0, 1), (1, 2), (2, 3), (0, 3)]), 3f, 4f, 10, 0.5f), Capacity);
        }
    }

    public World CreateWorld(ulong seed, int tickRate) => NewWorld(Setup, seed, churn: 20);

    public World NewWorld(CreatureSetup setup, ulong seed = 1, int churn = 0)
    {
        var world = new World(seed, FixedTimestep.DefaultTickRate, Input);
        var field = CreatureField.Create(setup);
        world.AddModule(field);
        world.AddModule(new HerdBrain(field, churn));
        Bind(world);
        return world;
    }

    /// <summary>What a host sets: the shards, and a focus that goes round, so bodies are given up and taken all the time.</summary>
    public void Bind(World world)
    {
        var field = world.Get<CreatureField>()!;
        field.Parallelism = _parallelism;
        field.Focus = _ => new Vector3(3f * MathF.Cos(world.Tick * 0.01f), 0f, 3f * MathF.Sin(world.Tick * 0.01f));
    }

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException();

    public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input);
}
