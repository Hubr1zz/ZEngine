using System.Globalization;

namespace ZEngine.Core;

/// <summary>
/// CPU budget of this machine (docs/性能与资源设计.md, section 2). Threads that take part in parallel work = logical cores − 2,
/// so the OS, the GPU driver and other programs keep two. Only rendering, loading and baking may size anything from this:
/// the simulation must never do so, or results would differ between machines.
/// </summary>
/// <param name="LogicalCores">Logical processors visible to the process.</param>
/// <param name="WorkerThreads">Threads that execute parallel work, the calling thread included; at least 1.</param>
public readonly record struct MachineBudget(int LogicalCores, int WorkerThreads)
{
    /// <summary>Logical cores left to the rest of the machine.</summary>
    public const int ReservedCores = 2;

    /// <summary>Environment variable that overrides <see cref="WorkerThreads"/> on one machine (an integer in [1, logical cores]).</summary>
    public const string WorkersVariable = "ZENGINE_WORKERS";

    /// <summary>Default parallel threads for <paramref name="logicalCores"/>: all but <see cref="ReservedCores"/>, at least 1.</summary>
    public static int WorkersFor(int logicalCores) => Math.Max(1, logicalCores - ReservedCores);

    /// <summary>Budget for <paramref name="logicalCores"/>; <paramref name="overrideText"/> wins when it is an integer in [1, logical cores], otherwise it is ignored.</summary>
    public static MachineBudget Resolve(int logicalCores, string? overrideText)
    {
        if (int.TryParse(overrideText, NumberStyles.None, CultureInfo.InvariantCulture, out var workers) && workers >= 1 && workers <= logicalCores)
            return new MachineBudget(logicalCores, workers);
        return new MachineBudget(logicalCores, WorkersFor(logicalCores));
    }

    /// <summary>Budget of the current process, honoring <see cref="WorkersVariable"/>.</summary>
    public static MachineBudget Detect() => Resolve(Environment.ProcessorCount, Environment.GetEnvironmentVariable(WorkersVariable));
}
