using System.Diagnostics.CodeAnalysis;
using Roslyn.Utilities;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// Simulation root and module host. Advances in fixed ticks of <c>1 / TickRate</c> seconds and never reads real time; all
/// randomness comes from the seeded generator, so the same start state and inputs give the same run. Each tick steps
/// the <see cref="IWorldModule"/>s in the order they were added, then entities asked for or given up in the tick come and go
/// (<see cref="ITickBoundary"/>). The whole state can be exported to text
/// (<see cref="ExportState"/>) and read back (<see cref="ImportState"/>) without loss. Modules holding native resources
/// (such as a <see cref="CreatureField"/>) are disposed with the world: dispose such worlds.
/// </summary>
public sealed class World : IDisposable
{
    public const int StateFormat = 10;

    /// <summary>Value of <c>world.modules</c> for a world without modules (a state value cannot be empty).</summary>
    public const string NoModules = "none";

    private readonly List<IWorldModule> _modules = [];
    private readonly List<ITickBoundary> _boundaries = [];
    private ulong _rngState;

    public World(ulong seed, int tickRate, InputLayout layout)
    {
        FixedTimestep.ValidateTickRate(tickRate);
        ArgumentNullException.ThrowIfNull(layout);
        Seed = seed;
        TickRate = tickRate;
        Layout = layout;
        _rngState = seed;
    }

    /// <summary>Input actions <see cref="Step"/> accepts (frames must use this very instance).</summary>
    public InputLayout Layout { get; }

    /// <summary>The seed the world was created from (kept for reference; the generator's current state is separate).</summary>
    public ulong Seed { get; }

    public int TickRate { get; }

    /// <summary>Ticks stepped since the world was created from its seed.</summary>
    public long Tick { get; private set; }

    /// <summary>Length of one tick in simulation seconds.</summary>
    public float TickSeconds => 1f / TickRate;

    /// <summary>Modules in step order.</summary>
    public IReadOnlyList<IWorldModule> Modules => _modules;

    /// <summary>Appends <paramref name="module"/> to the step order; ids must be valid and unique.</summary>
    public void AddModule(IWorldModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (!IdAttribute.IsValid(module.Id))
            throw new ArgumentException($"invalid module id '{module.Id}'", nameof(module));
        if (_modules.Any(existing => existing.Id == module.Id))
            throw new ArgumentException($"the world already has module '{module.Id}'", nameof(module));
        _modules.Add(module);
        if (module is ITickBoundary boundary)
            _boundaries.Add(boundary);
    }

    /// <summary>The first module of type <typeparamref name="T"/>, or null.</summary>
    public T? Get<T>() where T : class
    {
        foreach (var module in _modules)
        {
            if (module is T match)
                return match;
        }
        return null;
    }

    /// <summary>Advances one tick with the input sampled for that tick.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Step(InputFrame input)
    {
        if (!ReferenceEquals(input.Layout, Layout))
            ThrowLayoutMismatch(nameof(input));
        foreach (var boundary in _boundaries)
            boundary.BeginTick();
        foreach (var module in _modules)
            module.Step(this, input);
        foreach (var boundary in _boundaries)
            boundary.EndTick(this);
        Tick++;
    }

    // Outside Step so the hot path contains no allocation.
    [DoesNotReturn]
    private static void ThrowLayoutMismatch(string paramName) => throw new ArgumentException("input frame was built for a different input layout", paramName);

    /// <summary>SplitMix64: deterministic 64-bit sequence derived from the seed.</summary>
    public ulong NextUInt64()
    {
        _rngState += 0x9E3779B97F4A7C15UL;
        var z = _rngState;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform float in [0, 1).</summary>
    public float NextFloat() => (NextUInt64() >> 40) * (1f / (1UL << 24));

    /// <summary>Writes every piece of simulation state, keys namespaced by owner.</summary>
    public void WriteState(ParamWriter writer)
    {
        writer.Set("state.format", StateFormat);
        writer.Set("world.seed", Seed);
        writer.Set("world.tick", Tick);
        writer.Set("world.tick_rate", TickRate);
        writer.SetHex("world.rng", _rngState);
        writer.Set("world.modules", _modules.Count == 0 ? NoModules : string.Join(',', _modules.Select(module => module.Id)));
        foreach (var module in _modules)
            module.Write(writer);
    }

    /// <summary>Canonical state text: same state, byte-identical text.</summary>
    public string ExportState()
    {
        var writer = new ParamWriter();
        WriteState(writer);
        return writer.ToString();
    }

    /// <summary>FNV-1a 64 of the UTF-8 bytes of <see cref="ExportState"/>.</summary>
    public ulong ComputeHash() => Fnv1a64.Hash(ExportState());

    /// <summary>Parses text written by <see cref="ExportState"/>; throws <see cref="FormatException"/> on any missing, malformed or unknown key.</summary>
    public static World ImportState(string text, InputLayout layout, WorldModuleRegistry modules)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException("state: " + error);
        return ReadState(new ParamReader(file), layout, modules);
    }

    /// <summary>Reads the state under <paramref name="reader"/>'s prefix; every key under it must belong to the state.</summary>
    public static World ReadState(ParamReader reader, InputLayout layout, WorldModuleRegistry modules)
    {
        var format = reader.GetInt32("state.format");
        if (format != StateFormat)
            throw new FormatException($"state: format {format} is not supported (expected {StateFormat})");
        var tickRate = reader.GetInt32("world.tick_rate");
        if (tickRate < 1 || tickRate > FixedTimestep.MaxTickRate)
            throw new FormatException($"state: world.tick_rate {tickRate} is out of range");
        var tick = reader.GetInt64("world.tick");
        if (tick < 0)
            throw new FormatException($"state: world.tick {tick} is negative");
        var ids = ReadModuleIds(reader.GetString("world.modules"), modules);
        var world = new World(reader.GetUInt64("world.seed"), tickRate, layout) { Tick = tick, _rngState = reader.GetUInt64("world.rng") };
        try
        {
            foreach (var id in ids)
                world.AddModule(modules.Read(id, reader, world));
            reader.EnsureAllRead();
        }
        catch
        {
            world.Dispose();
            throw;
        }
        return world;
    }

    private static string[] ReadModuleIds(string value, WorldModuleRegistry modules)
    {
        if (value == NoModules)
            return [];
        var ids = value.Split(',');
        for (var i = 0; i < ids.Length; i++)
        {
            if (!modules.Contains(ids[i]))
                throw new FormatException($"state: world.modules names unknown module '{ids[i]}'");
            if (Array.IndexOf(ids, ids[i]) != i)
                throw new FormatException($"state: world.modules names '{ids[i]}' twice");
        }
        return ids;
    }

    /// <summary>Disposes the modules that hold resources, last added first.</summary>
    public void Dispose()
    {
        for (var i = _modules.Count - 1; i >= 0; i--)
            (_modules[i] as IDisposable)?.Dispose();
    }
}
