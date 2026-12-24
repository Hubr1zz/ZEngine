using System.Globalization;

namespace ZEngine.Simulation;

/// <summary>
/// Reference to an entity of one container (<see cref="EntityStore{T}"/>, <see cref="CreatureField"/>): the slot it is in
/// plus the generation of that slot. Once the entity is gone the handle is stale for good, so it can never reach the
/// entity that reuses the slot. It does not say which container it belongs to. State text: <c>slot:generation</c> or <c>none</c>.
/// </summary>
public readonly record struct Handle(int Index, uint Generation)
{
    private const string NoneText = "none";

    /// <summary>The handle that refers to nothing; generation 0 is never alive.</summary>
    public static Handle None => default;

    /// <summary>What a new container gives out first: the first entity of the scene. Stale once that one is gone.</summary>
    public static Handle First => new(0, 1);

    public bool IsNone => Generation == 0;

    public override string ToString() => IsNone ? NoneText : string.Create(CultureInfo.InvariantCulture, $"{Index}:{Generation}");

    /// <summary>Reads what <see cref="ToString"/> writes. Whether the entity still exists only its container can tell.</summary>
    public static bool TryParse(string text, out Handle handle)
    {
        handle = None;
        if (text == NoneText)
            return true;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || !int.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var index) || !uint.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) || (generation & 1) == 0)
            return false;
        handle = new Handle(index, generation);
        return true;
    }
}
