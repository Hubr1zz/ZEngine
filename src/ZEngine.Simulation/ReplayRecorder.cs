using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// Simulation side of D18: keeps a rolling window of recent play, a state snapshot at or before the window start plus
/// every input since, so a clip can be exported at any moment and replayed headless to the same end state.
/// Snapshots are taken every <see cref="SnapshotIntervalTicks"/>, so a clip covers between the window and the window
/// plus one interval (or the whole run if it is shorter).
/// </summary>
public sealed class ReplayRecorder
{
    public const double DefaultWindowSeconds = 5;

    // The entries of a state, not its text: only the snapshot a clip starts from is ever turned into text (Export).
    private readonly List<(long Tick, ParamWriter State)> _snapshots = [];
    private readonly List<InputFrame> _inputs = [];
    private long _nextTick = -1;

    /// <param name="snapshotIntervalTicks">0 means one snapshot per second of simulation.</param>
    public ReplayRecorder(int tickRate, double windowSeconds = DefaultWindowSeconds, int snapshotIntervalTicks = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotIntervalTicks);
        TickRate = tickRate;
        WindowTicks = FixedTimestep.TicksForSeconds(windowSeconds, tickRate);
        SnapshotIntervalTicks = snapshotIntervalTicks == 0 ? tickRate : snapshotIntervalTicks;
    }

    public int TickRate { get; }

    public long WindowTicks { get; }

    public int SnapshotIntervalTicks { get; }

    /// <summary>Ticks currently held (the length a clip exported now would have).</summary>
    public int RecordedTicks => _inputs.Count;

    /// <summary>Call once per tick, right before <c>world.Step(input)</c>, with the same input.</summary>
    public void Record(World world, InputFrame input)
    {
        if (world.TickRate != TickRate)
            throw new ArgumentException($"world runs at {world.TickRate} Hz, recorder at {TickRate} Hz", nameof(world));
        if (_nextTick >= 0 && world.Tick != _nextTick)
            throw new InvalidOperationException($"ticks must be recorded consecutively: expected tick {_nextTick}, got {world.Tick}");
        if (_snapshots.Count == 0 || world.Tick % SnapshotIntervalTicks == 0)
        {
            var state = new ParamWriter();
            world.WriteState(state);
            _snapshots.Add((world.Tick, state));
        }
        _inputs.Add(input);
        _nextTick = world.Tick + 1;
        Trim();
    }

    /// <summary>Records <paramref name="input"/> and steps <paramref name="world"/> with it.</summary>
    public void Step(World world, InputFrame input)
    {
        Record(world, input);
        world.Step(input);
    }

    /// <summary>Exports the clip ending at <paramref name="world"/>'s current tick, with its end hash. Call after the last recorded <c>Step</c>; <paramref name="game"/> is the world's game.</summary>
    public Replay Export(World world, IGame game)
    {
        if (_snapshots.Count == 0)
            throw new InvalidOperationException("nothing recorded yet");
        if (world.Tick != _nextTick)
            throw new InvalidOperationException($"world is at tick {world.Tick} but the recording ends before tick {_nextTick}");
        return Replay.FromState(game, _snapshots[0].State.ToString(), _inputs, world.ComputeHash());
    }

    // Keeps the newest snapshot at or before (next tick - window) as the first one; older snapshots and their inputs
    // can never be a clip start again. Invariant: _inputs[0] is the input of tick _snapshots[0].Tick.
    private void Trim()
    {
        var windowStart = _nextTick - WindowTicks;
        var drop = 0;
        while (drop + 1 < _snapshots.Count && _snapshots[drop + 1].Tick <= windowStart)
            drop++;
        if (drop == 0)
            return;
        _inputs.RemoveRange(0, (int)(_snapshots[drop].Tick - _snapshots[0].Tick));
        _snapshots.RemoveRange(0, drop);
    }
}
