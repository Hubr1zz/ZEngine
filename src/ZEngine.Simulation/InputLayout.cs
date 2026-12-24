using System.Collections.Immutable;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// The actions a simulation accepts. Actions are kept in ordinal id order, so indices depend only on the declarations.
/// Each action owns one value slot of an <see cref="InputFrame"/>, an <see cref="InputKind.Axis2D"/> action two (x, then y).
/// </summary>
public sealed class InputLayout
{
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly int[] _firstSlots;
    private readonly int[] _slotActions;

    public InputLayout(IEnumerable<InputAction> actions)
    {
        Actions = [.. actions.OrderBy(action => action.Id, StringComparer.Ordinal)];
        _firstSlots = new int[Actions.Length];
        var slotActions = new List<int>();
        for (var i = 0; i < Actions.Length; i++)
        {
            var id = Actions[i].Id;
            if (!IsValidId(id))
                throw new ArgumentException($"invalid input action id '{id}': expected lower-case segments joined by '.', at least two (module prefix)", nameof(actions));
            if (!_indices.TryAdd(id, i))
                throw new ArgumentException($"duplicate input action id '{id}'", nameof(actions));
            _firstSlots[i] = slotActions.Count;
            slotActions.Add(i);
            if (Actions[i].Kind == InputKind.Axis2D)
                slotActions.Add(i);
        }
        _slotActions = [.. slotActions];
    }

    public ImmutableArray<InputAction> Actions { get; }

    public int Count => Actions.Length;

    /// <summary>Values in one <see cref="InputFrame"/>: one per action, two per <see cref="InputKind.Axis2D"/> action.</summary>
    public int SlotCount => _slotActions.Length;

    /// <summary>Index of the action, or -1.</summary>
    public int IndexOf(string id) => _indices.GetValueOrDefault(id, -1);

    /// <summary>First value slot of action <paramref name="index"/>.</summary>
    public int SlotOf(int index) => _firstSlots[index];

    /// <summary>The action value slot <paramref name="slot"/> belongs to.</summary>
    public InputAction ActionOfSlot(int slot) => Actions[_slotActions[slot]];

    /// <summary>Same rule as <see cref="IdAttribute.IsValid"/>: two or more segments joined by '.', e.g. <c>player.move_x</c>.</summary>
    public static bool IsValidId(string id) => IdAttribute.IsValid(id);
}
