using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>
/// The scene has weather: dry and rainy spells take turns, starting dry. Put it on any one entity. The example of a game
/// deciding its rain (<see cref="EmptyRain"/>).
/// </summary>
[Component("rain_cycle", Hint = "下雨周期：这个场景晴一阵、下一阵，轮着来。一个场景放一个")]
public record struct RainCycleComponent()
{
    [Field("dry_seconds", Unit = "s", Min = 1, Max = 3600, Hint = "每次晴多久")]
    public float DrySeconds = 120f;

    [Field("rain_seconds", Unit = "s", Min = 1, Max = 3600, Hint = "每次下多久")]
    public float RainSeconds = 60f;

    [Field("amount", Min = 0, Max = 1, Hint = "下的时候的降雨量，0..1")]
    public float Amount = 0.7f;
}

/// <summary>
/// Decides when it rains in a world of the empty game, as world module <see cref="ModuleId"/> (<see cref="IWeatherDriver"/>):
/// counts the ticks of the cycle a <see cref="RainCycleComponent"/> sets and asks for its amount of rain in the second part.
/// Only scenes with that component get it, together with the engine's <see cref="WeatherField"/>, which turns the wish into
/// rain, wet surfaces and puddles.
/// </summary>
[State]
public sealed partial class EmptyRain : IWorldModule, IWeatherDriver
{
    [Id("empty.rain")] public const string ModuleId = "empty.rain";

    private const string Prefix = "empty.rain.";

    [StateField(Prefix + "dry_ticks")] private int _dryTicks = 1;
    [StateField(Prefix + "rain_ticks")] private int _rainTicks = 1;
    [StateField(Prefix + "amount")] private float _amount;

    /// <summary>Ticks into the cycle, which begins with the dry spell.</summary>
    [StateField(Prefix + "ticks")] private int _ticks;

    public string Id => ModuleId;

    /// <summary>Adds the weather to <paramref name="world"/> when <paramref name="scene"/> asks for it: this module first, so the rain hears it in the same tick.</summary>
    public static void AddTo(World world, ComposedScene scene)
    {
        var cycles = scene.Each<RainCycleComponent>().ToList();
        if (cycles.Count == 0)
            return;
        if (cycles.Count > 1)
            throw new FormatException($"{cycles[0].Entity.Id} and {cycles[1].Entity.Id} both have a rain_cycle; a scene has one weather");
        var cycle = cycles[0].Component;
        world.AddModule(new EmptyRain { _dryTicks = Ticks(cycle.DrySeconds, world), _rainTicks = Ticks(cycle.RainSeconds, world), _amount = Math.Clamp(cycle.Amount, 0f, 1f) });
        world.AddModule(new WeatherField());
    }

    private static int Ticks(float seconds, World world) => Math.Max(1, (int)MathF.Round(seconds * world.TickRate));

    public void Step(World world, InputFrame input) => _ticks = (_ticks + 1) % (_dryTicks + _rainTicks);

    public float RainTarget(World world) => _ticks >= _dryTicks ? _amount : 0f;

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static EmptyRain Read(ParamReader reader) => ReadState(reader, "");

    // What the generated reader cannot know: the cycle must have a length.
    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (_dryTicks < 1 || _rainTicks < 1 || _ticks < 0 || _ticks >= _dryTicks + _rainTicks)
            throw new FormatException($"state: {Prefix}dry_ticks and rain_ticks must be at least 1 and {Prefix}ticks inside the cycle");
    }
}
