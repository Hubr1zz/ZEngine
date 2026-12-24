using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>A game whose only thing is a walker that the solids of the streamed world stop, and that feels for them every tick: any difference in which cells it can read reaches the state.</summary>
internal sealed class WalkGame : IGame
{
    public const string MoveX = "walk.move_x";

    private static readonly Dictionary<string, string> _scenes = new(StringComparer.Ordinal);

    public static WalkGame Instance { get; } = new();

    private WalkGame()
    {
        Modules = new WorldModuleRegistry().RegisterEngineModules();
        Modules.Register(Walker.ModuleId, (reader, _) => Walker.Read(reader));
    }

    public string Name => "walk";

    public InputLayout Input { get; } = new([new InputAction(MoveX, InputKind.Axis)]);

    public ImmutableArray<InputAction> Controls => Input.Actions;

    public WorldModuleRegistry Modules { get; }

    public string AssetRoot => "tests/ZEngine.Tests";

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public World CreateWorld(ulong seed, int tickRate)
    {
        var world = new World(seed, tickRate, Input);
        world.AddModule(new Walker());
        return world;
    }

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException();

    public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input);

    public Vector3? Player(World world) => world.Get<Walker>()!.Position;

    public InputFrame Move(int direction) => InputFrame.Neutral(Input).WithAxis(MoveX, (short)(direction * 32767));
}

internal sealed class Walker : IWorldModule
{
    public const string ModuleId = "walk.walker";

    private const float Radius = 0.4f;
    private const float Speed = 5f;

    public string Id => ModuleId;

    public Vector3 Position { get; set; } = new(0f, 1f, 0f);

    /// <summary>Sum of the distances felt below, ahead and sideways.</summary>
    public float Felt { get; private set; }

    public void Step(World world, InputFrame input)
    {
        Position += new Vector3(InputFrame.AxisToFloat(input.GetAxis(WalkGame.MoveX)) * Speed * world.TickSeconds, 0f, 0f);
        var solids = world.Get<WorldStream>()!;
        if (solids.SphereContact(Position, Radius, out var normal, out var depth))
            Position += normal * depth;
        foreach (var ray in (ReadOnlySpan<Vector3>)[new(0f, -8f, 0f), new(8f, 0f, 0f), new(0f, 0f, 8f)])
            Felt += solids.Raycast(Position, ray, out var hit) ? hit.Fraction : 2f;
    }

    public void Write(ParamWriter writer)
    {
        writer.Set("walk.felt", Felt);
        writer.Set("walk.x", Position.X);
        writer.Set("walk.y", Position.Y);
        writer.Set("walk.z", Position.Z);
    }

    public static Walker Read(ParamReader reader) => new() { Felt = reader.GetFloat("walk.felt"), Position = new Vector3(reader.GetFloat("walk.x"), reader.GetFloat("walk.y"), reader.GetFloat("walk.z")) };
}

/// <summary>An opened world with its loader, in a cache folder of its own that goes with it.</summary>
internal sealed class OpenWorld : IDisposable
{
    public const string ThreeRooms = "testbed/assets/worlds/three_rooms/three_rooms.world";

    private readonly string? _ownCache;

    public OpenWorld(string path, int slowdown = 1, string? cache = null)
    {
        if (cache == null)
            cache = _ownCache = Path.Combine(Path.GetTempPath(), "zengine-tests", $"stream-{Guid.NewGuid():N}");
        var file = WorldFile.Load(path);
        Content = WorldContent.Open(file, ComposedScene.Load(file, new PrefabLibrary(TestScenes.Registry)), TestRepo.Root, cache, Log);
        Queue = new LoadQueue(slowdown: slowdown);
        Cells = new CellSource(Content, Queue, Log);
    }

    public static OpenWorld Rooms(int slowdown = 1) => new(Path.Combine(TestRepo.Root, ThreeRooms), slowdown);

    public StringWriter Log { get; } = new(CultureInfo.InvariantCulture);

    public WorldContent Content { get; }

    public LoadQueue Queue { get; }

    public CellSource Cells { get; }

    /// <summary>A walker's world inside this one.</summary>
    public World NewWorld(ulong seed = 1)
    {
        var world = WalkGame.Instance.CreateWorld(seed, FixedTimestep.DefaultTickRate);
        world.AddModule(new WorldStream(ThreeRooms));
        return Bind(world);
    }

    public World Bind(World world)
    {
        world.Get<WorldStream>()!.Bind(world, Cells, WalkGame.Instance.Player);
        return world;
    }

    public void Dispose()
    {
        Cells.Dispose();
        Queue.Dispose();
        if (_ownCache != null)
            Directory.Delete(_ownCache, true);
    }
}

/// <summary>A copy of the three-room world that a test may edit, with its cache; deleted with it.</summary>
internal sealed class WorldFolder : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"world-{Guid.NewGuid():N}");
    private readonly string[] _simulationComponents;

    public WorldFolder()
    {
        Directory.CreateDirectory(_folder);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(Path.Combine(TestRepo.Root, OpenWorld.ThreeRooms))!))
            File.Copy(file, PathOf(Path.GetFileName(file)));
        var registry = new ComponentRegistry();
        SimulationComponents.Register(registry);
        _simulationComponents = [.. registry.Types.Select(type => type.Id)];
    }

    public string PathOf(string file) => Path.Combine(_folder, file);

    public OpenWorld Open() => new(PathOf("three_rooms.world"), cache: PathOf("cache"));

    public ulong Fingerprint()
    {
        var world = WorldFile.Load(PathOf("three_rooms.world"));
        return SceneFingerprint.Compute(ComposedScene.Load(world, new PrefabLibrary(TestScenes.Registry)), _simulationComponents, TestRepo.Root, world);
    }

    public void Replace(string file, string line, string with)
    {
        var text = File.ReadAllText(PathOf(file));
        Assert.Contains(line + "\n", text);
        File.WriteAllText(PathOf(file), text.Replace(line + "\n", with + "\n", StringComparison.Ordinal));
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
