using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// <see cref="StateContract"/> on the engine's own test games. The games under <c>games/</c> run the same check in their
/// test projects, each over every module it registers.
/// </summary>
public sealed class StateContractTests
{
    [Fact]
    public void TheFakeGameReadsBackTheSameAndContinuesTheSame()
    {
        var contract = new StateContract(FakeGame.Instance);
        contract.Check("counter", () => FakeGame.NewWorld(12345), tick => FakeGame.At(tick), 300, [0, 1, 137]);
        contract.Check("weather", WithWeather, tick => FakeGame.At(tick, 3), 300, [0, 150]);
        contract.Check("day", WithDay, tick => FakeGame.At(tick), 300, [0, 150]);
    }

    [Fact]
    public void AStreamedWorldReadsBackTheSameAndContinuesTheSame()
    {
        using var rooms = OpenWorld.Rooms();
        var game = WalkGame.Instance;
        new StateContract(game).Check("three rooms", () => rooms.NewWorld(), tick => game.Move(tick < 400 ? 1 : -1), 700, [0, 90, 400], world => rooms.Bind(world));
    }

    /// <summary>The check does fail for a module that leaves a field out of its state.</summary>
    [Fact]
    public void AFieldLeftOutOfTheStateIsFound()
    {
        var game = new ForgetfulGame();
        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => new StateContract(game).Check("forgetful", () => game.CreateWorld(1, FixedTimestep.DefaultTickRate), _ => InputFrame.Neutral(game.Input), 20, [10]));
        Assert.Contains("forgetful.sum", error.Message);
    }

    private static World WithDay()
    {
        var world = FakeGame.NewWorld(7);
        world.AddModule(new DayField { Rates = new DayRates { LengthSeconds = 3f } });
        return world;
    }

    private static World WithWeather()
    {
        var world = FakeGame.NewWorld(7);
        world.AddModule(new WeatherField());
        return world;
    }

    // Counts up by a step that grows; the step is missing from Write and Read, as a hand-written pair could miss it.
    private sealed class Forgetful : IWorldModule
    {
        public const string ModuleId = "forgetful.counter";

        private long _sum;
        private long _step;

        public string Id => ModuleId;

        public void Step(World world, InputFrame input) => _sum += ++_step;

        public void Write(ParamWriter writer) => writer.Set("forgetful.sum", _sum);

        public static Forgetful Read(ParamReader reader) => new() { _sum = reader.GetInt64("forgetful.sum") };
    }

    private sealed class ForgetfulGame : IGame
    {
        public ForgetfulGame()
        {
            Modules.Register(Forgetful.ModuleId, (reader, _) => Forgetful.Read(reader));
        }

        public string Name => "forgetful";

        public InputLayout Input { get; } = new([]);

        public WorldModuleRegistry Modules { get; } = new();

        public string AssetRoot => "tests/ZEngine.Tests";

        public IReadOnlyDictionary<string, string> Scenes { get; } = new Dictionary<string, string>();

        public World CreateWorld(ulong seed, int tickRate)
        {
            var world = new World(seed, tickRate, Input);
            world.AddModule(new Forgetful());
            return world;
        }

        public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException();

        public InputFrame SampleInput(IInputSource source) => InputFrame.Neutral(Input);
    }
}
