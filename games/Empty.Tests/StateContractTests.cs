using ZEngine.Simulation;
using ZEngine.Tests;

namespace ZEngine.Games.Empty.Tests;

/// <summary>Every module the empty game registers, in worlds that use all of its state (<see cref="StateContract"/>).</summary>
public sealed class StateContractTests
{
    private static readonly EmptyGame _game = new();

    private static InputFrame Still(long tick) => InputFrame.Neutral(EmptyActions.Layout);

    private static InputFrame East(long tick) => InputFrame.Neutral(EmptyActions.Layout).WithAxis(EmptyActions.MoveX, 1f);

    [Fact]
    public void EveryRegisteredModuleReadsBackTheSameAndContinuesTheSame()
    {
        var contract = new StateContract(_game);
        contract.Check("no modules", () => _game.CreateWorld(5, FixedTimestep.DefaultTickRate), Still, 100, [0, 50]);
        contract.Check("weather and day", WithWeather, Still, 100, [0, 50]);
        using (var rooms = new CreatureWorldTests.Rooms())
            contract.Check("three rooms", rooms.NewWorld, East, 1200, [0, 77, 600], world => rooms.Bind(world));
        // Creatures give up their bodies, walk the graph, meet and get bodies again on the way (OffscreenWorldTests).
        using (var ecology = new OffscreenWorldTests.Ecology())
            contract.Check("ecology", ecology.NewWorld, OffscreenWorldTests.InputAt, OffscreenWorldTests.End, [307, 1700, 3333], world => ecology.Bind(world));
        // Rain that comes and goes, a spout and a wanderer: the scene of the examples of what a game shows (PresentTests).
        contract.Check("present", () => PresentTests.NewWorld(PresentTests.Short), Still, 600, [0, 130, 400]);
        contract.AssertCoversRegistry();
    }

    private static World WithWeather()
    {
        var world = _game.CreateWorld(5, FixedTimestep.DefaultTickRate);
        world.AddModule(new WeatherField());
        world.AddModule(new DayField());
        return world;
    }
}
