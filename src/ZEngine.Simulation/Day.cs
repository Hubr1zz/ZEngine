using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>Input actions of the clock (docs/昼夜系统.md), ids declared per D17.</summary>
public static class DayActions
{
    /// <summary>Sets the clock while it is held: hour / 24 above 0, so midnight is 1. 0 = the clock is left alone.</summary>
    [Id("day.hour")] public const string Hour = "day.hour";

    /// <summary>The clock stands still while it is held.</summary>
    [Id("day.hold")] public const string Hold = "day.hold";

    /// <summary><paramref name="frame"/> with the clock set to <paramref name="hour"/> (null = left alone) or held; unchanged when its layout has no clock.</summary>
    public static InputFrame Set(InputFrame frame, float? hour, bool isHeld)
    {
        if (frame.Layout.IndexOf(Hour) >= 0 && hour is { } set)
            frame = frame.WithAxis(Hour, Wrapped(set) / DayTimes.Hours);
        if (frame.Layout.IndexOf(Hold) >= 0)
            frame = frame.WithButton(Hold, isHeld);
        return frame;
    }

    // Midnight and the first seconds after it, which would be rounded to "left alone", are 24.
    private static float Wrapped(float hour)
    {
        hour = (hour % DayTimes.Hours + DayTimes.Hours) % DayTimes.Hours;
        return InputFrame.QuantizeAxis(hour / DayTimes.Hours) == 0 ? DayTimes.Hours : hour;
    }
}

/// <summary>
/// How long a day is and when it gets dark, one global set: the <c>day.*</c> keys of <c>weather.params</c> beside the
/// <see cref="WeatherRates"/> (<see cref="Read"/>, missing keys keep the defaults). Copied into the world state like those.
/// </summary>
[State]
public sealed partial record DayRates
{
    public static DayRates Default { get; } = new();

    /// <summary>Seconds of game time for 24 hours; 0 = the clock only moves when it is set.</summary>
    [StateField("day.rates.length_seconds")]
    public float LengthSeconds { get; init; } = 1440f;
    [StateField("day.rates.dawn_start")]
    public float DawnStart { get; init; } = DayTimes.Default.DawnStart;
    [StateField("day.rates.dawn_end")]
    public float DawnEnd { get; init; } = DayTimes.Default.DawnEnd;
    [StateField("day.rates.dusk_start")]
    public float DuskStart { get; init; } = DayTimes.Default.DuskStart;
    [StateField("day.rates.dusk_end")]
    public float DuskEnd { get; init; } = DayTimes.Default.DuskEnd;

    public DayTimes Times => new(DawnStart, DawnEnd, DuskStart, DuskEnd);

    /// <summary>The day.rates.* keys of <paramref name="file"/> on top of the defaults; throws <see cref="FormatException"/> when the hours are not in order.</summary>
    public static DayRates Read(ParamFile file)
    {
        var rates = new DayRates
        {
            LengthSeconds = MathF.Max(file.GetFloat("day.rates.length_seconds", Default.LengthSeconds), 0f),
            DawnStart = file.GetFloat("day.rates.dawn_start", Default.DawnStart),
            DawnEnd = file.GetFloat("day.rates.dawn_end", Default.DawnEnd),
            DuskStart = file.GetFloat("day.rates.dusk_start", Default.DuskStart),
            DuskEnd = file.GetFloat("day.rates.dusk_end", Default.DuskEnd),
        };
        if (!rates.Times.IsValid)
            throw new FormatException("day.rates: the hours must be in order: 0 <= dawn_start < dawn_end <= dusk_start < dusk_end <= 24");
        return rates;
    }
}

/// <summary>
/// Engine module (<see cref="ModuleId"/>) holding the time of day. A game that wants days adds it to its worlds and puts
/// <see cref="DayActions.Hour"/> (an axis) and <see cref="DayActions.Hold"/> (a button) in its input layout: a scene's start
/// hour and the 天气 panel come in through them, so a replay has them too. The hour is counted in whole ticks from the
/// last time it was set, so no rounding adds up over long days.
/// </summary>
[State]
public sealed partial class DayField : IWorldModule
{
    [Id("day.field")] public const string ModuleId = "day.field";

    /// <summary>Hour of a new world.</summary>
    public const float Noon = 12f;

    [StateField("day.hour")] private float _hour = Noon;
    [StateField("day.set_hour")] private float _setHour = Noon;
    [StateField("day.ticks_since_set")] private long _ticks;

    public string Id => ModuleId;

    /// <summary>Time of day, 0 to 24.</summary>
    public float Hour => _hour;

    /// <summary>Share of the night, 0 by day to 1.</summary>
    public float Night => Rates.Times.Night(_hour);

    /// <summary>Length of the day, dawn and dusk (global, <c>weather.params</c>; part of the state).</summary>
    [StateField]
    public DayRates Rates { get; set; } = DayRates.Default;

    public void Step(World world, InputFrame input)
    {
        var set = input.Layout.IndexOf(DayActions.Hour) >= 0 ? InputFrame.AxisToFloat(input.GetAxis(DayActions.Hour)) : 0f;
        if (set > 0f)
            (_setHour, _ticks) = (set * DayTimes.Hours % DayTimes.Hours, 0);
        else if (Rates.LengthSeconds > 0f && !(input.Layout.IndexOf(DayActions.Hold) >= 0 && input.GetButton(DayActions.Hold)))
            _ticks++;
        var days = Rates.LengthSeconds > 0f ? _ticks / ((double)Rates.LengthSeconds * world.TickRate) : 0.0;
        _hour = (float)((_setHour + days * DayTimes.Hours) % DayTimes.Hours) % DayTimes.Hours;
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static DayField Read(ParamReader reader) => ReadState(reader, "");
}
