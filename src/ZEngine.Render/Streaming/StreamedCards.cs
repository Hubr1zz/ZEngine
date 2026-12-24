using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Dressing cards of one kind that appear together, padded with empty instances to whole workgroups, and the cull cell of
/// each workgroup. <paramref name="FirstGroup"/> and the cells' first instance count within the room of the kind (<see cref="DressingRoom"/>).
/// </summary>
public readonly record struct CardRun(InstanceKind Kind, int FirstGroup, GpuDrawInstance[] Cards, GpuCullCell[] Cells)
{
    public static CardRun Create(InstanceKind kind, int firstGroup, ReadOnlySpan<GpuDrawInstance> cards)
    {
        var cells = new GpuCullCell[InstanceLayout.GroupsFor(cards.Length)];
        var padded = new GpuDrawInstance[cells.Length * InstanceLayout.GroupSize];
        cards.CopyTo(padded);
        for (var group = 0; group < cells.Length; group++)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var first = group * InstanceLayout.GroupSize;
            var count = Math.Min(cards.Length - first, InstanceLayout.GroupSize);
            foreach (var card in cards.Slice(first, count))
            {
                var sphere = InstanceTemplates.Sphere(card);
                var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
                min = Vector3.Min(min, center - new Vector3(sphere.W));
                max = Vector3.Max(max, center + new Vector3(sphere.W));
            }
            cells[group] = new GpuCullCell { Min = min, Max = max, First = (uint)(firstGroup * InstanceLayout.GroupSize + first), Count = (uint)count };
        }
        return new CardRun(kind, firstGroup, padded, cells);
    }
}

/// <summary>
/// Dressing cards in their place in the <see cref="Scene.DressingRoom"/> (<see cref="StreamedGeometry.CreateCards"/>). Showing
/// and hiding them writes only their cull cells. Render thread only.
/// </summary>
public sealed class StreamedCards : IDisposable
{
    private readonly GpuDrivenResources _resources;
    private readonly (int Group, GpuCullCell[] Cells)[] _runs;
    private bool _isShown;

    /// <param name="runs">First workgroup of each run in the whole buffer, and its cells.</param>
    internal StreamedCards(GpuDrivenResources resources, (int Group, GpuCullCell[] Cells)[] runs)
    {
        _resources = resources;
        _runs = runs;
    }

    /// <summary>Hidden at first.</summary>
    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (value == _isShown)
                return;
            _isShown = value;
            foreach (var (group, cells) in _runs)
                _resources.WriteCells(group, value ? cells : new GpuCullCell[cells.Length]);
        }
    }

    public void Dispose() => IsShown = false;
}
