using System.Globalization;
using Roslyn.Utilities;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>Result of <see cref="FixedTimestep.Advance"/>.</summary>
/// <param name="Ticks">Ticks the host should run this frame.</param>
/// <param name="Accumulator">Leftover time to pass to the next call (opaque units, always below one tick).</param>
/// <param name="DroppedTicks">Ticks discarded because the frame exceeded the per-frame cap (the simulation falls behind real time instead of spiraling).</param>
public readonly record struct FixedStepResult(int Ticks, long Accumulator, int DroppedTicks)
{
    /// <summary>Fraction of the next tick already elapsed, in [0, 1); for interpolating rendering between ticks.</summary>
    public double Alpha => Accumulator / (double)FixedTimestep.UnitsPerTick;
}

/// <summary>
/// Turns real elapsed time into whole fixed ticks. <see cref="World"/> never reads real time: the host measures the
/// frame time, calls <see cref="Advance"/> and runs <see cref="World.Step"/> that many times. Headless runs skip this and
/// loop <see cref="World.Step"/> directly.
/// </summary>
public static class FixedTimestep
{
    public const string TickRateKey = "sim.tick_rate";
    public const int DefaultTickRate = 60;
    public const int MaxTickRate = 1000;
    public const int DefaultMaxTicksPerFrame = 8;

    /// <summary>Accumulator units per tick. The accumulator counts nanoseconds × tick rate, so it is exact integer math and never drifts.</summary>
    public const long UnitsPerTick = 1_000_000_000;

    // Longer frames (debugger pauses, sleep) are clamped before conversion so the integer math cannot overflow.
    private const double MaxElapsedSeconds = 60;

    /// <summary>
    /// Pure: adds <paramref name="elapsedSeconds"/> to <paramref name="accumulator"/> and splits the total into whole
    /// ticks plus a remainder. Negative or NaN elapsed time counts as zero. Start with an accumulator of 0.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public static FixedStepResult Advance(long accumulator, double elapsedSeconds, int tickRate, int maxTicksPerFrame = DefaultMaxTicksPerFrame)
    {
        ValidateTickRate(tickRate);
        ArgumentOutOfRangeException.ThrowIfNegative(accumulator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTicksPerFrame);
        // Round once after scaling by the tick rate, so a frame loses at most half a unit (1e-9 tick), not half a nanosecond per tick-rate step.
        var units = 0L;
        if (elapsedSeconds > 0)
            units = (long)Math.Round(Math.Min(elapsedSeconds, MaxElapsedSeconds) * tickRate * 1e9);
        var total = accumulator + units;
        var ticks = total / UnitsPerTick;
        var remainder = total % UnitsPerTick;
        if (ticks <= maxTicksPerFrame)
            return new FixedStepResult((int)ticks, remainder, 0);
        return new FixedStepResult(maxTicksPerFrame, remainder, (int)(ticks - maxTicksPerFrame));
    }

    /// <summary>Whole ticks covering at least <paramref name="seconds"/>.</summary>
    public static long TicksForSeconds(double seconds, int tickRate)
    {
        ValidateTickRate(tickRate);
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        return (long)Math.Ceiling(seconds * tickRate);
    }

    /// <summary>Reads <c>sim.tick_rate</c>; <see cref="DefaultTickRate"/> when absent. Throws <see cref="FormatException"/> unless it is an integer in [1, <see cref="MaxTickRate"/>].</summary>
    public static int ReadTickRate(ParamFile file)
    {
        if (!file.TryGetString(TickRateKey, out var raw))
            return DefaultTickRate;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var tickRate) || tickRate < 1 || tickRate > MaxTickRate)
            throw new FormatException($"{TickRateKey} must be an integer in [1, {MaxTickRate}], got '{raw}'");
        return tickRate;
    }

    public static void ValidateTickRate(int tickRate)
    {
        if (tickRate < 1 || tickRate > MaxTickRate)
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, $"tick rate must be in [1, {MaxTickRate}]");
    }
}
