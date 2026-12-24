namespace ZEngine.Core.Scenes;

/// <summary>
/// The component types a program knows. Filled explicitly by the generated <c>&lt;Module&gt;Components.Register</c> of every
/// module (engine modules, then the game), so there is no global state and no scanning of assemblies.
/// </summary>
public sealed class ComponentRegistry
{
    private readonly SortedDictionary<string, ComponentType> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, ComponentType> _byDataType = [];

    /// <summary>All types in ordinal id order.</summary>
    public IReadOnlyCollection<ComponentType> Types => _byId.Values;

    /// <summary>Throws when another type already has the id.</summary>
    public ComponentRegistry Add(ComponentType type)
    {
        if (!_byId.TryAdd(type.Id, type))
            throw new ArgumentException($"component '{type.Id}' is already registered by {_byId[type.Id].DataType} and again by {type.DataType}", nameof(type));
        _byDataType.Add(type.DataType, type);
        return this;
    }

    public ComponentType? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The type of struct <typeparamref name="T"/>; throws when its module was not registered.</summary>
    public ComponentType<T> Get<T>() where T : struct
    {
        if (_byDataType.TryGetValue(typeof(T), out var type))
            return (ComponentType<T>)type;
        throw new InvalidOperationException($"component {typeof(T).Name} is not registered");
    }
}
