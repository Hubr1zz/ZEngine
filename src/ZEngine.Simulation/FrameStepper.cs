namespace ZEngine.Simulation;

/// <summary>
/// Per-frame tick pump of a window host: owns the <see cref="FixedTimestep"/> accumulator and can be paused. While
/// paused no tick is due and the frame time is discarded, so a pause leaves no trace in the simulation or in a replay
/// recorded around it (the playtest feedback panel pauses this way).
/// </summary>
public sealed class FrameStepper
{
    private long _accumulator;

    public FrameStepper(int tickRate)
    {
        FixedTimestep.ValidateTickRate(tickRate);
        TickRate = tickRate;
    }

    public int TickRate { get; }

    /// <summary>While true <see cref="Advance"/> returns 0 and drops the elapsed time.</summary>
    public bool Paused { get; set; }

    /// <summary>Fraction of the next tick already elapsed, for interpolated rendering; frozen while paused.</summary>
    public double Alpha { get; private set; }

    /// <summary>Ticks discarded so far by the per-frame cap.</summary>
    public long DroppedTicks { get; private set; }

    /// <summary>Ticks the host should run for a frame that took <paramref name="elapsedSeconds"/>.</summary>
    public int Advance(double elapsedSeconds)
    {
        if (Paused)
            return 0;
        var step = FixedTimestep.Advance(_accumulator, elapsedSeconds, TickRate);
        _accumulator = step.Accumulator;
        Alpha = step.Alpha;
        DroppedTicks += step.DroppedTicks;
        return step.Ticks;
    }
}
