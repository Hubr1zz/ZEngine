using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Editor;

/// <summary>One creature of the running game as <see cref="PlayView"/> shows it.</summary>
/// <param name="Index">Its slot; another creature may have it later.</param>
/// <param name="Handle">What refers to this very creature; none for an empty slot, whose form is <see cref="CreatureForm.Gone"/>.</param>
/// <param name="Plan">Name of its body plan, empty for an empty slot.</param>
/// <param name="Position">Its middle, or its place on the graph of the abstract form.</param>
/// <param name="Travel">Where on the graph it is; meaningful only without a body.</param>
public readonly record struct PlayCreature(int Index, Handle Handle, CreatureForm Form, string Plan, Vector3 Position, OffscreenTravel Travel);

/// <summary>
/// The running game as extensions may see it (<see cref="EditorContext.Play"/>): values and immutable descriptions only, so
/// a panel can show what the simulation does and cannot change it. What it returns is true for the tick just run.
/// </summary>
/// <example><code>
/// if (editor.Play is { Offscreen: { } offscreen } play)
///     ui.Text($"{play.CreatureCount} 只生物，{offscreen.Graph.Nodes.Length} 个节点");
/// </code></example>
public sealed class PlayView
{
    private static readonly IReadOnlyDictionary<CellId, CellState> _noCells = new Dictionary<CellId, CellState>();

    private readonly IPlaySession _session;

    internal PlayView(IPlaySession session)
    {
        _session = session;
    }

    public long Tick => _session.World.Tick;

    public int TickRate => _session.World.TickRate;

    public bool Paused => _session.Paused;

    /// <summary>The point the world is kept loaded around and bodies are kept near (<see cref="IGame.Focus"/>).</summary>
    public Vector3? Focus => _session.Game.Focus(_session.World);

    /// <summary>
    /// The graph of the abstract form and its numbers (radius inside which a creature gets a body, radius outside which it
    /// gives it up, ticks between turns), or null in a game without it.
    /// </summary>
    public OffscreenSetup? Offscreen => Field?.Offscreen;

    /// <summary>Slots [0, CreatureCount) are all that were ever used: ask <see cref="Creature"/> for each of them.</summary>
    public int CreatureCount => Field?.Creatures.Length ?? 0;

    public PlayCreature Creature(int index)
    {
        var field = Field ?? throw new InvalidOperationException("the running game has no creatures");
        var handle = field.HandleAt(index);
        if (!field.TryGet(handle, out var creature))
            return new PlayCreature(index, Handle.None, CreatureForm.Gone, "", default, default);
        return new PlayCreature(index, handle, field.FormOf(index), creature.Plan.Name, field.PositionOf(index), field.TravelOf(index));
    }

    /// <summary>Cell size and radii of a streamed world, or null for a single scene.</summary>
    public WorldStreamSettings? Stream => _session.World.Get<WorldStream>()?.Source?.Settings;

    /// <summary>The cells the simulation knows of and their phase; none in a single scene.</summary>
    public IReadOnlyDictionary<CellId, CellState> Cells => _session.World.Get<WorldStream>()?.Cells ?? _noCells;

    /// <summary>
    /// What a module of the game lets tools read: <typeparamref name="T"/> must be an interface of the game's own, which
    /// it declares with nothing but getters and queries (species, needs, events). Interfaces of the engine and of .NET
    /// are refused: stepping or disposing a module is not reading. Null when no module has it.
    /// </summary>
    public T? Read<T>() where T : class
    {
        var type = typeof(T);
        if (!type.IsInterface || type.Assembly == typeof(World).Assembly || type.Assembly == typeof(object).Assembly)
            throw new ArgumentException($"{type.Name} is not an interface a game declares for reading: extensions cannot get at the modules themselves");
        return _session.World.Get<T>();
    }

    private CreatureField? Field => _session.World.Get<CreatureField>();
}
