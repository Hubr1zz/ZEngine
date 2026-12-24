using System.Globalization;

namespace ZEngine.Simulation;

/// <summary>The three layers of the navigation graph (S8). Only <see cref="Surface"/> has nodes so far; the other two keep their bits.</summary>
public enum NavLayer
{
    /// <summary>Exposed voxel faces: ground, walls, ceilings.</summary>
    Surface,
    /// <summary>Points of ropes and nets (phase 2).</summary>
    Line,
    /// <summary>Octree cells of air and water (phase 3).</summary>
    Space,
}

/// <summary>
/// Reference to a navigation node, 32 bits: layer (2), chunk slot (12), node within the chunk (18). The slot counts into
/// the chunks a <see cref="NavGraph"/> holds at the moment; which cell has which slot is state (<c>nav.slot.*</c>), so a
/// reference means the same in a run and in its replay. A slot is reused after its chunk left: holders drop their
/// references in the tick <see cref="NavGraph.Detached"/> lists the slot. Ordered by value: slot, then node.
/// </summary>
public readonly record struct NavNode(uint Value) : IComparable<NavNode>
{
    public const int LayerBits = 2;
    public const int SlotBits = 12;
    public const int IndexBits = 18;

    /// <summary>Most chunks a graph holds at once.</summary>
    public const int MaxSlots = 1 << SlotBits;

    /// <summary>Most nodes of one layer in a chunk.</summary>
    public const int MaxIndex = 1 << IndexBits;

    private const string NoneText = "none";

    public static NavNode None => new(uint.MaxValue);

    public NavNode(int slot, int index) : this(NavLayer.Surface, slot, index)
    {
    }

    public NavNode(NavLayer layer, int slot, int index) : this(((uint)layer << (SlotBits + IndexBits)) | ((uint)slot << IndexBits) | (uint)index)
    {
    }

    public bool IsNone => Value == uint.MaxValue;

    public NavLayer Layer => (NavLayer)(Value >> (SlotBits + IndexBits));

    public int Slot => (int)(Value >> IndexBits) & (MaxSlots - 1);

    public int Index => (int)Value & (MaxIndex - 1);

    public int CompareTo(NavNode other) => Value.CompareTo(other.Value);

    /// <summary>State text: <c>none</c> or <c>slot.node</c> (surface layer).</summary>
    public override string ToString() => IsNone ? NoneText : string.Create(CultureInfo.InvariantCulture, $"{Slot}.{Index}");

    public static bool TryParse(string text, out NavNode node)
    {
        node = None;
        if (text == NoneText)
            return true;
        var dot = text.IndexOf('.');
        if (dot < 1 || !int.TryParse(text.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || !int.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index) || slot >= MaxSlots || index >= MaxIndex)
            return false;
        node = new NavNode(slot, index);
        return true;
    }
}

/// <summary>A link out of a node: where it leads, what kind it is and its length in millimeters. <see cref="Target"/> is none for a link into a chunk that is not loaded.</summary>
public readonly record struct NavEdge(NavNode Target, LinkKind Kind, int Length);
