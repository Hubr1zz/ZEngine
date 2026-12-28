using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// A navigation grid besides the main one (S8): the same level sampled with voxels of <paramref name="Cell"/> meters, for
/// bodies the main grid is too fine for. Creatures choose it by <paramref name="Name"/> (<c>creature.nav.grid</c>).
/// </summary>
public sealed record NavGridParams(string Name, float Cell, int Portal)
{
    /// <summary>The build of this grid: that of the main grid with its own voxels.</summary>
    internal NavBuildParams Over(NavBuildParams main)
    {
        // A drop is at least one voxel; grids build none yet.
        var minDrop = MathF.Max(main.MinDrop, Cell);
        return main with { Cell = Cell, Portal = Portal, MinDrop = minDrop, MaxDrop = MathF.Max(main.MaxDrop, minDrop) };
    }

    internal static bool IsValidName(string name) => name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
}

/// <summary>
/// One navigation grid of a <see cref="NavSystem"/> (S8): its build parameters and the graph of the chunks the simulation
/// reads at the moment. A node only means something in the grid it belongs to; a creature's is that of its body plan
/// (<see cref="NavSystem.GridOf"/>).
/// </summary>
public sealed class NavGrid
{
    /// <summary>Name of the grid the scene's <c>navigation</c> component describes.</summary>
    public const string MainName = "main";

    internal NavGrid(string name, NavBuildParams build)
    {
        Name = name;
        Build = build;
        Graph = new NavGraph(build.Cell, build.ChunkVoxels);
    }

    public string Name { get; }

    /// <summary>In a streamed world <see cref="NavBuildParams.Chunk"/> is the stream's cell once the world is connected.</summary>
    public NavBuildParams Build { get; internal set; }

    /// <summary>The chunks the simulation reads now. Empty in a streamed world before its first step.</summary>
    public NavGraph Graph { get; internal set; }

    /// <summary>Radius of the largest body that can be told apart here, meters; a bigger one needs a coarser grid.</summary>
    public float MaxRadius => NavChunkBuilder.MaxClearance * Build.Cell / NavChunkBuilder.ClearancePerVoxel;

    internal INavGeometry? Geometry { get; set; }

    /// <summary>Chunks being built ahead for cells that are requested. Not state.</summary>
    internal Dictionary<CellId, Task<NavChunk>> Building { get; } = [];

    /// <summary>Cells whose chunk has no node; a pure function of the level, so not state. They take no slot.</summary>
    internal HashSet<CellId> Empty { get; } = [];

    /// <summary>The slot table read from a state whose chunks are not built yet.</summary>
    internal List<(int Slot, CellId Cell, ulong Hash)>? RecordedSlots { get; set; }
}
