using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>A post of the test game: sparks fly from it to the post it names.</summary>
[Component("test_post")]
public struct TestPostComponent
{
    public TestPostComponent()
    {
    }

    [Field("next")] public EntityRef Next = default;

    [Field("speed", Min = 0)] public float Speed = 1f;
}

/// <summary>State of a post: placed by the scene, never gone unless a test asks for it.</summary>
[State]
public partial struct Post
{
    [StateField("position")] public Vector3 Position;
    [StateField("next")] public Handle Next;
    [StateField("speed")] public float Speed;
    [StateField("arrived")] public int Arrived;
}

/// <summary>State of a spark: comes and goes while the world runs.</summary>
[State]
public partial struct Spark
{
    [StateField("position")] public Vector3 Position;
    [StateField("target")] public Handle Target;
    [StateField("speed")] public float Speed;
}

/// <summary>
/// The rules of the test game, over the two stores: posts throw sparks at random ticks, sparks fly in a parallel job, and one
/// that arrives counts for its post and goes.
/// </summary>
[State]
internal sealed class SparkRules : IWorldModule
{
    public const string ModuleId = "sparks.rules";

    [NotState("the result does not depend on it")] private readonly WorkerPool _pool;
    [StateByHand("Write: sparks.refused")] private int _refused;

    public SparkRules(WorkerPool pool)
    {
        _pool = pool;
    }

    public string Id => ModuleId;

    public int Refused => _refused;

    public void Step(World world, InputFrame input)
    {
        var posts = world.Get<EntityStore<Post>>()!;
        var sparks = world.Get<EntityStore<Spark>>()!;
        foreach (var post in posts)
        {
            if (post.Value.Next.IsNone || world.NextUInt64() % 4 != 0)
                continue;
            if (!sparks.TrySpawn(new Spark { Position = post.Value.Position, Target = post.Value.Next, Speed = post.Value.Speed * (1f + world.NextFloat()) }, out _))
                _refused++;
        }
        var flight = new Flight(sparks, posts, world.TickSeconds);
        _pool.Run(flight, sparks.HighWater, 1);
        foreach (var spark in sparks)
        {
            if (!posts.IsAlive(spark.Value.Target))
            {
                sparks.Remove(spark.Handle);
                continue;
            }
            ref var target = ref posts[spark.Value.Target];
            if (Vector3.DistanceSquared(spark.Value.Position, target.Position) > 0.01f)
                continue;
            target.Arrived++;
            sparks.Remove(spark.Handle);
        }
    }

    public void Write(ParamWriter writer) => writer.Set("sparks.refused", _refused);

    public static SparkRules Read(ParamReader reader, WorkerPool pool) => new(pool) { _refused = reader.GetInt32("sparks.refused") };

    private readonly struct Flight(EntityStore<Spark> sparks, EntityStore<Post> posts, float seconds) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
            {
                var handle = sparks.HandleAt(i);
                if (handle.IsNone)
                    continue;
                ref var spark = ref sparks[handle];
                if (!posts.TryGet(spark.Target, out var target))
                    continue;
                var way = target.Position - spark.Position;
                var step = spark.Speed * seconds;
                spark.Position = way.Length() <= step ? target.Position : spark.Position + Vector3.Normalize(way) * step;
            }
        }
    }
}

/// <summary>The smallest game with entities that come and go; an example of what docs/模拟状态与回放格式.md 2.2 节 describes.</summary>
internal sealed class SparkGame : IGame, IDisposable
{
    public const string PostsId = "sparks.posts";
    public const string SparksId = "sparks.sparks";

    // a and b point at each other, c at a; d is nobody's target and has none.
    public const string Scene = """
        entity.a.transform.position = 0 0 0
        entity.a.test_post.next = entity.b
        entity.a.test_post.speed = 6
        entity.b.transform.position = 3 0 0
        entity.b.test_post.next = entity.a
        entity.b.test_post.speed = 4
        entity.c.transform.position = 0 0 4
        entity.c.test_post.next = entity.a
        entity.d.transform.position = 9 0 4
        entity.d.test_post.speed = 2

        """;

    private readonly WorkerPool _pool;
    private readonly int _capacity;

    public SparkGame(int shards = 1, int capacity = 128)
    {
        _pool = new WorkerPool(shards);
        _capacity = capacity;
        Modules = new WorldModuleRegistry().RegisterEntities<Post>(PostsId).RegisterEntities<Spark>(SparksId);
        Modules.Register(SparkRules.ModuleId, (reader, _) => SparkRules.Read(reader, _pool));
    }

    public void Dispose() => _pool.Dispose();

    public string Name => "sparks";

    public InputLayout Input { get; } = new([]);

    public ImmutableArray<InputAction> Controls => Input.Actions;

    public WorldModuleRegistry Modules { get; }

    public string AssetRoot => "tests/ZEngine.Tests";

    public IReadOnlyDictionary<string, string> Scenes { get; } = new Dictionary<string, string>();

    public void RegisterComponents(ComponentRegistry registry) => TestsComponents.Register(registry);

    public World NewWorld(ulong seed = 5)
    {
        return CreateSceneWorld(Compose(), seed, FixedTimestep.DefaultTickRate, _ => throw new NotSupportedException());
    }

    public static ComposedScene Compose()
    {
        var registry = new ComponentRegistry();
        CoreComponents.Register(registry);
        TestsComponents.Register(registry);
        return ComposedScene.Compose([SceneFile.Parse(Scene, "sparks.scene", registry)], new PrefabLibrary(registry));
    }

    public World CreateWorld(ulong seed, int tickRate) => throw new NotSupportedException("needs a scene");

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load)
    {
        var world = new World(seed, tickRate, Input);
        var posts = new EntityStore<Post>(PostsId, 4);
        posts.Populate<TestPostComponent>(scene, (entity, post) => new Post { Position = entity.Position, Next = posts.Find(post.Next), Speed = post.Speed });
        world.AddModule(posts);
        world.AddModule(new EntityStore<Spark>(SparksId, _capacity));
        world.AddModule(new SparkRules(_pool));
        return world;
    }

    public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input);
}
