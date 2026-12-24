namespace ZEngine.Core;

/// <summary>
/// When it gets light and dark, in hours of a day of 24 (docs/昼夜系统.md): from dark to light between the two dawn hours,
/// from light to dark between the two dusk hours.
/// </summary>
public readonly record struct DayTimes(float DawnStart, float DawnEnd, float DuskStart, float DuskEnd)
{
    public const float Hours = 24f;

    public static DayTimes Default { get; } = new(5f, 7f, 18f, 20f);

    /// <summary>In order and within the day.</summary>
    public bool IsValid => DawnStart >= 0f && DawnStart < DawnEnd && DawnEnd <= DuskStart && DuskStart < DuskEnd && DuskEnd <= Hours;

    /// <summary>Share of the night at <paramref name="hour"/>: 0 by day, 1 at night, smooth between.</summary>
    public float Night(float hour) => 1f - Smooth(DawnStart, DawnEnd, hour) + Smooth(DuskStart, DuskEnd, hour);

    private static float Smooth(float from, float to, float hour)
    {
        var t = Math.Clamp((hour - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
