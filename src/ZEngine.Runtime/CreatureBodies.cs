using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Which creature each drawn body belongs to. The render scene has a fixed number of bodies (a set of bone instances) per
/// body plan: one for every creature the scene starts with, and <see cref="IGame.SpareCreatures"/> more of every plan. A
/// creature keeps its body while it is in the world, whoever has its slot next gets another; when none of its plan is
/// free it is simulated but not drawn (<see cref="Undrawn"/>).
/// </summary>
public sealed class CreatureBodies
{
    private const int None = -1;

    private readonly int[] _plans;
    private readonly Handle[] _creatures;
    private readonly bool[] _isNew;
    private readonly int[] _bySlot;

    /// <param name="plans">Body plan of every body.</param>
    /// <param name="capacity">Slots of the field (<see cref="CreatureField.Capacity"/>).</param>
    public CreatureBodies(IReadOnlyList<int> plans, int capacity)
    {
        _plans = [.. plans];
        _creatures = new Handle[_plans.Length];
        _isNew = new bool[_plans.Length];
        _bySlot = new int[capacity];
        Array.Fill(_bySlot, None);
    }

    public int Count => _plans.Length;

    /// <summary>Creatures in the world that have no body.</summary>
    public int Undrawn { get; private set; }

    /// <summary>Body of the creature in slot <paramref name="slot"/>, or -1.</summary>
    public int Of(int slot) => _bySlot[slot];

    /// <summary>No creature has the body.</summary>
    public bool IsFree(int body) => _creatures[body].IsNone;

    /// <summary>The body got its creature in the last <see cref="Follow"/>, so it did not travel to where it is now.</summary>
    public bool IsNew(int body) => _isNew[body];

    /// <summary>Takes the bodies of the creatures that went and gives them to those that came; call before drawing.</summary>
    public void Follow(CreatureField field)
    {
        Array.Clear(_isNew);
        for (var body = 0; body < _creatures.Length; body++)
        {
            if (_creatures[body].IsNone || field.IsAlive(_creatures[body]))
                continue;
            _bySlot[_creatures[body].Index] = None;
            _creatures[body] = Handle.None;
        }
        Undrawn = 0;
        for (var slot = 0; slot < field.Creatures.Length; slot++)
        {
            var creature = field.HandleAt(slot);
            if (creature.IsNone || _bySlot[slot] != None)
                continue;
            var body = FindFree(field.Creatures[slot].PlanIndex);
            if (body == None)
            {
                Undrawn++;
                continue;
            }
            _bySlot[slot] = body;
            _creatures[body] = creature;
            _isNew[body] = true;
        }
    }

    private int FindFree(int plan)
    {
        for (var body = 0; body < _plans.Length; body++)
        {
            if (_plans[body] == plan && _creatures[body].IsNone)
                return body;
        }
        return None;
    }
}
