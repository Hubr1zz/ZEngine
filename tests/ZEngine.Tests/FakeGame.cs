using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// A minimal game for engine tests: one module (<see cref="FakeCounter"/>) that draws from the world's generator and
/// adds up its input every tick, so state, hashes and replays depend on the seed and on every input frame.
/// </summary>
internal sealed class FakeGame : IGame
{
    public const string MoveX = "fake.move_x";
    public const string Jump = "fake.jump";
    public const string Look = "fake.look";

    private static readonly Dictionary<string, string> _scenes = new(StringComparer.Ordinal);

    public static FakeGame Instance { get; } = new();

    public FakeGame()
    {
        Modules = new WorldModuleRegistry().RegisterEngineModules();
        Modules.Register(FakeCounter.ModuleId, (reader, _) => FakeCounter.Read(reader));
    }

    public string Name => "fake";

    public InputLayout Input { get; } = new([new InputAction(MoveX, InputKind.Axis), new InputAction(Jump, InputKind.Button), new InputAction(Look, InputKind.Axis2D)]);

    public ImmutableArray<InputAction> Controls => Input.Actions;

    public WorldModuleRegistry Modules { get; }

    public string AssetRoot => "tests/ZEngine.Tests";

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public World CreateWorld(ulong seed, int tickRate)
    {
        var world = new World(seed, tickRate, Input);
        world.AddModule(new FakeCounter());
        return world;
    }

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException("the fake game has no scenes");

    public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input).WithAxis(MoveX, source.Axis(MoveX)).WithButton(Jump, source.Button(Jump)).WithAxis2D(Look, source.Axis2D(Look));

    public Vector3? Player(World world) => new(world.Get<FakeCounter>()!.Sum, 0f, 0f);

    /// <summary>A world of this game started from <paramref name="seed"/>.</summary>
    public static World NewWorld(ulong seed, int tickRate = FixedTimestep.DefaultTickRate) => Instance.CreateWorld(seed, tickRate);

    public static World Import(string text) => Instance.ImportState(text);

    /// <summary>Deterministic scripted input: a pure function of (salt, tick).</summary>
    public static InputFrame At(long tick, int salt = 0)
    {
        var x = (short)(((tick / 7 + salt) % 16 - 8) * 4000);
        return InputFrame.Neutral(Instance.Input).WithAxis(MoveX, x).WithButton(Jump, (tick + salt) % 45 < 10);
    }

    public static World Run(World world, long ticks, int salt = 0)
    {
        for (var i = 0L; i < ticks; i++)
            world.Step(At(world.Tick, salt));
        return world;
    }
}

/// <summary>The fake game's module: a running sum of the move and look axes, jump presses and one generator draw per tick.</summary>
internal sealed class FakeCounter : IWorldModule
{
    public const string ModuleId = "fake.counter";

    public string Id => ModuleId;

    public long Sum { get; private set; }

    public ulong Last { get; private set; }

    public void Step(World world, InputFrame input)
    {
        Last = world.NextUInt64();
        Sum += input.GetAxis(FakeGame.MoveX);
        var look = input.GetAxis2D(FakeGame.Look);
        Sum += (long)(look.X * 1000f) + (long)(look.Y * 100f);
        if (input.GetButton(FakeGame.Jump))
            Sum += 100_000;
    }

    public void Write(ParamWriter writer)
    {
        writer.Set("fake.sum", Sum);
        writer.SetHex("fake.last", Last);
    }

    public static FakeCounter Read(ParamReader reader) => new() { Sum = reader.GetInt64("fake.sum"), Last = reader.GetUInt64("fake.last") };
}
