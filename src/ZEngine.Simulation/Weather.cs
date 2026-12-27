using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>Input actions of the weather (docs/雨淋潮湿.md 第 3 节), ids declared per D17.</summary>
public static class WeatherActions
{
    /// <summary>
    /// The developer's override of the rain (analog, held; 天气 panel): 0 = none, the game decides (<see cref="IWeatherDriver"/>;
    /// no rain in a game without one); above 0 = that much rain; below 0 = no rain. Old replays without it keep the rain off.
    /// </summary>
    [Id("weather.rain")] public const string Rain = "weather.rain";
}

/// <summary>
/// When and how much it rains (docs/表现通道设计.md 第 2 节): a world module of the game implements this, and
/// <see cref="WeatherField"/> asks the first one in step order every tick. The answer is part of the simulation: compute it from
/// the world's state only (the module's own counters), never from the clock or the screen. A driver stepping after
/// <c>weather.field</c> is heard one tick later.
/// </summary>
public interface IWeatherDriver
{
    /// <summary>Target rain intensity 0..1 for this tick; the rain follows it over <see cref="WeatherRates.RainFollowSeconds"/>.</summary>
    float RainTarget(World world);
}

/// <summary>
/// Weather time constants (docs/雨淋潮湿.md 第 3 节), one global set: the <c>weather.rates.*</c> keys of
/// <c>testbed/assets/weather.params</c> (<see cref="Read"/>, missing keys keep the defaults). Copied into the world state
/// (same keys), so a state replay keeps the values it was recorded with.
/// </summary>
[State]
public sealed partial record WeatherRates
{
    public static WeatherRates Default { get; } = new();

    /// <summary>Seconds for the rain intensity to follow its target.</summary>
    [StateField("weather.rates.rain_follow_seconds")]
    public float RainFollowSeconds { get; init; } = 4f;
    /// <summary>Time constant of the reference surface getting wet in full rain.</summary>
    [StateField("weather.rates.wet_seconds")]
    public float WetSeconds { get; init; } = 20f;
    /// <summary>Time constant of the reference surface drying without rain.</summary>
    [StateField("weather.rates.dry_seconds")]
    public float DrySeconds { get; init; } = 90f;
    [StateField("weather.rates.puddle_fill_seconds")]
    public float PuddleFillSeconds { get; init; } = 60f;
    [StateField("weather.rates.puddle_dry_seconds")]
    public float PuddleDrySeconds { get; init; } = 300f;
    /// <summary>Puddles only fill once the surface is this wet ("积水比表面湿度涨得晚").</summary>
    [StateField("weather.rates.puddle_start_surface")]
    public float PuddleStartSurface { get; init; } = 0.6f;

    /// <summary>The weather.rates.* keys of <paramref name="file"/> on top of the defaults (times at least one tick of 1/1000 s).</summary>
    public static WeatherRates Read(ParamFile file) => new()
    {
        RainFollowSeconds = MathF.Max(file.GetFloat("weather.rates.rain_follow_seconds", Default.RainFollowSeconds), 1e-3f),
        WetSeconds = MathF.Max(file.GetFloat("weather.rates.wet_seconds", Default.WetSeconds), 1e-3f),
        DrySeconds = MathF.Max(file.GetFloat("weather.rates.dry_seconds", Default.DrySeconds), 1e-3f),
        PuddleFillSeconds = MathF.Max(file.GetFloat("weather.rates.puddle_fill_seconds", Default.PuddleFillSeconds), 1e-3f),
        PuddleDrySeconds = MathF.Max(file.GetFloat("weather.rates.puddle_dry_seconds", Default.PuddleDrySeconds), 1e-3f),
        PuddleStartSurface = Math.Clamp(file.GetFloat("weather.rates.puddle_start_surface", Default.PuddleStartSurface), 0f, 1f),
    };

    /// <summary>Rates from <paramref name="path"/>, or the defaults when the file does not exist.</summary>
    public static WeatherRates Load(string? path) => path != null && File.Exists(path) ? Read(ParamFile.Load(path)) : Default;
}

/// <summary>
/// Weather state (docs/雨淋潮湿.md 第 3 节): rain intensity following its target, the water on a reference surface, the
/// puddle level and the seconds since the rain stopped. Everything the renderer shows of wet surfaces, puddles and drips is
/// derived from these four numbers and static geometry, so a replay or a jump to any tick shows the same wetness.
/// </summary>
[State]
public partial struct Weather
{
    /// <summary>Rain below this counts as stopped.</summary>
    public const float RainThreshold = 0.01f;

    [StateField("weather.rain")] public float Rain;
    [StateField("weather.surface")] public float Surface;
    [StateField("weather.puddle")] public float Puddle;
    [StateField("weather.dry_seconds")] public float DrySecondsElapsed;

    /// <summary>Advances <paramref name="dt"/> seconds toward rain intensity <paramref name="target"/> (clamped to 0..1).</summary>
    public void Step(float target, float dt, WeatherRates rates)
    {
        target = Math.Clamp(target, 0f, 1f);
        Rain += (target - Rain) * MathF.Min(dt / rates.RainFollowSeconds, 1f);
        if (Rain < RainThreshold)
        {
            Surface -= Surface * MathF.Min(dt / rates.DrySeconds, 1f);
            Puddle -= Puddle * MathF.Min(dt / rates.PuddleDrySeconds, 1f);
            DrySecondsElapsed += dt;
            return;
        }
        Surface += Rain * MathF.Min(dt / rates.WetSeconds, 1f) * (1f - Surface);
        if (Surface > rates.PuddleStartSurface)
            Puddle += Rain * MathF.Min(dt / rates.PuddleFillSeconds, 1f) * (1f - Puddle);
        DrySecondsElapsed = 0f;
    }
}

/// <summary>
/// Engine module (<see cref="ModuleId"/>) holding the <see cref="Weather"/> state and its <see cref="WeatherRates"/>. A game
/// that wants weather adds it to its worlds. When it rains is game design (docs/雨淋潮湿.md 第 10 节): a module of the game
/// implementing <see cref="IWeatherDriver"/> gives the target, and <see cref="WeatherActions.Rain"/> (an axis of the game's
/// input layout, optional) lets the developer override it; with neither the target is 0. The engine only integrates the target
/// into the wetness the renderer shows. The driver is looked up among the world's modules, so it adds nothing to this state.
/// </summary>
[State]
public sealed partial class WeatherField : IWorldModule
{
    [Id("weather.field")] public const string ModuleId = "weather.field";

    [StateField] private Weather _weather;

    public string Id => ModuleId;

    /// <summary>Weather state (copy): rain, surface water, puddles, seconds since the rain stopped.</summary>
    public Weather Weather => _weather;

    /// <summary>Weather time constants (global, <c>testbed/assets/weather.params</c>; part of the state).</summary>
    [StateField]
    public WeatherRates Rates { get; set; } = WeatherRates.Default;

    public void Step(World world, InputFrame input)
    {
        _weather.Step(Target(world, input), world.TickSeconds, Rates);
    }

    /// <summary>The rain asked for this tick: the developer's override when the axis is not 0, else the game's driver, else none.</summary>
    public static float Target(World world, InputFrame input)
    {
        var asked = input.Layout.IndexOf(WeatherActions.Rain) >= 0 ? input.GetAxis(WeatherActions.Rain) : (short)0;
        if (asked > 0)
            return InputFrame.AxisToFloat(asked);
        if (asked < 0)
            return 0f;
        var wanted = world.Get<IWeatherDriver>()?.RainTarget(world) ?? 0f;
        // A driver's NaN would stay in the state forever.
        if (!float.IsFinite(wanted))
            return 0f;
        return wanted;
    }

    /// <summary>The axis value recording <paramref name="rain"/> as the developer's override: no rain is -1, and a little rain never rounds to "no override".</summary>
    public static short OverrideAxis(float rain)
    {
        if (!(rain > 0f))
            return (short)-InputFrame.AxisMax;
        return Math.Max(InputFrame.QuantizeAxis(rain), (short)1);
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static WeatherField Read(ParamReader reader) => ReadState(reader, "");
}
