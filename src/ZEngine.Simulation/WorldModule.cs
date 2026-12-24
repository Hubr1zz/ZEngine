using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// A part of a <see cref="World"/>: the world steps its modules in the order they were added and writes each one's state
/// into the state export. <see cref="Id"/> is a D17 id (<c>module.name</c>) and names the module in <c>world.modules</c>;
/// a <see cref="WorldModuleRegistry"/> maps it back to the reader on import. Modules that hold native resources implement
/// <see cref="IDisposable"/> and are disposed with the world.
/// </summary>
public interface IWorldModule
{
    string Id { get; }

    /// <summary>One tick, on the simulation thread, with the input of that tick.</summary>
    void Step(World world, InputFrame input);

    /// <summary>Writes every piece of the module's state under its own key prefix.</summary>
    void Write(ParamWriter writer);
}

/// <summary>
/// A module whose entities come and go. Spawning and removing are requests during the tick; the world has every such module
/// carry them out when all modules have stepped, in module order, so within a tick everybody sees the same entities.
/// </summary>
public interface ITickBoundary
{
    /// <summary>Before any module steps: forgets what the last tick added and removed, which is for the presentation only.</summary>
    void BeginTick();

    /// <summary>After every module has stepped.</summary>
    void EndTick(World world);
}

/// <summary>
/// How to read each kind of module back from state text: module id → reader. <see cref="World.ImportState"/> reads the
/// modules listed in <c>world.modules</c> in that order and adds each to the world before reading the next, so a reader can
/// find the modules before it with <see cref="World.Get{T}"/>.
/// </summary>
public sealed class WorldModuleRegistry
{
    private readonly Dictionary<string, Func<ParamReader, World, IWorldModule>> _readers = new(StringComparer.Ordinal);

    /// <summary>Registered ids in ordinal order.</summary>
    public IEnumerable<string> Ids => _readers.Keys.Order(StringComparer.Ordinal);

    public void Register(string id, Func<ParamReader, World, IWorldModule> read)
    {
        if (!IdAttribute.IsValid(id))
            throw new ArgumentException($"invalid module id '{id}': expected a D17 id such as module.name", nameof(id));
        if (!_readers.TryAdd(id, read))
            throw new ArgumentException($"module '{id}' is registered twice", nameof(id));
    }

    /// <summary>Registers the engine's own modules: <see cref="CreatureField"/>, <see cref="WeatherField"/>, <see cref="DayField"/> and <see cref="WorldStream"/>. Returns this registry.</summary>
    public WorldModuleRegistry RegisterEngineModules()
    {
        Register(CreatureField.ModuleId, (reader, _) => CreatureField.Read(reader));
        Register(WeatherField.ModuleId, (reader, _) => WeatherField.Read(reader));
        Register(DayField.ModuleId, (reader, _) => DayField.Read(reader));
        Register(WorldStream.ModuleId, (reader, _) => WorldStream.Read(reader));
        return this;
    }

    /// <summary>Registers the <see cref="EntityStore{T}"/> with module id <paramref name="id"/>. Returns this registry.</summary>
    public WorldModuleRegistry RegisterEntities<T>(string id) where T : struct, IStateText<T>
    {
        Register(id, (reader, _) => EntityStore<T>.Read(reader, id));
        return this;
    }

    public bool Contains(string id) => _readers.ContainsKey(id);

    /// <summary>Reads module <paramref name="id"/> from <paramref name="reader"/>; throws <see cref="FormatException"/> for an unknown id.</summary>
    public IWorldModule Read(string id, ParamReader reader, World world)
    {
        if (!_readers.TryGetValue(id, out var read))
            throw new FormatException($"state: world.modules names unknown module '{id}'");
        var module = read(reader, world);
        if (module.Id != id)
            throw new InvalidOperationException($"the reader registered for '{id}' returned module '{module.Id}'");
        return module;
    }
}
