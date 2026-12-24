namespace ZEngine.Render;

/// <summary>
/// Spawn clock of one emitter for one simulation step: the spawn cycles elapsed (rate x seconds) wrapped by whole
/// generations, and how many wraps happened before. Uploaded in the emitter's per-step entry (WGSL Emitter.cycles / wraps).
/// </summary>
public readonly record struct SpawnClock(float Cycles, uint Wraps);

/// <summary>
/// D23 spawn clock (docs/粒子系统.md 第 5 节). The schedule spawns slot <c>local</c>'s generation n at cycle
/// <c>n x capacity + local</c>, cycle = rate x seconds. Computed in f32 on the GPU from the run time, that product loses
/// precision as the run gets long (past 2^24 cycles a spawn moves by whole cycles, and the error grows with the run).
/// So the CPU keeps the clock in double and hands the GPU only the cycles since the last wrap, a wrap being a whole
/// number of generations (<see cref="Period"/>, about 2^20 cycles): every f32 value the shader sees stays small, and
/// the generation it derives (wraps x generations + generation in the wrap) is the same absolute generation as with
/// exact arithmetic. <see cref="Slot"/> mirrors the shader's slot schedule in particle_sim.wgsl; change both together.
/// </summary>
public static class ParticleClock
{
    public const int StepsPerSecond = 60;
    /// <summary>Target cycles per wrap; f32 resolves 1/16 cycle below it.</summary>
    public const double WrapCycles = 1 << 20;

    /// <summary>Generations per wrap: as many as fit in <see cref="WrapCycles"/>, at least 2 (so a slot's generation always changes).</summary>
    public static uint Generations(uint capacity) => Math.Max(2u, (uint)(WrapCycles / Math.Max(capacity, 1u)));

    /// <summary>Cycles per wrap: <see cref="Generations"/> x capacity.</summary>
    public static double Period(uint capacity) => (double)capacity * Generations(capacity);

    /// <summary>The clock of an emitter at simulation frame <paramref name="frame"/> (60 Hz steps since the clock started).</summary>
    public static SpawnClock At(ulong frame, float rate, uint capacity)
    {
        var total = frame * (double)rate / StepsPerSecond;
        var period = Period(capacity);
        var wraps = Math.Floor(total / period);
        return new SpawnClock((float)(total - wraps * period), (uint)wraps);
    }

    /// <summary>
    /// Mirror of the slot schedule in particle_sim.wgsl, in the same f32 arithmetic: the absolute generation slot
    /// <paramref name="local"/> is in at <paramref name="clock"/> and its age in seconds, or null before its first spawn.
    /// </summary>
    public static (uint Generation, float Age)? Slot(SpawnClock clock, uint local, float rate, uint capacity)
    {
        var generations = Generations(capacity);
        var cycles = clock.Cycles - (float)local;
        var wraps = clock.Wraps;
        if (cycles < 0f && wraps > 0)
        {
            cycles += (float)Period(capacity);
            wraps--;
        }
        if (cycles < 0f)
            return null;
        var inWrap = Math.Min((uint)MathF.Floor(cycles / capacity), generations - 1);
        var age = MathF.Max((cycles - inWrap * (float)capacity) / rate, 0f);
        return (wraps * generations + inWrap, age);
    }
}
