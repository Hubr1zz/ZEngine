using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// What every world module owes the state text, checked on whole worlds of one game (docs/模拟状态与回放格式.md 2.1 节):
/// a state read back writes the same bytes, and a run that was saved and read back on the way ends in the same state as
/// one that ran straight through. The second catches what the compiler cannot: a field marked <c>[NotState]</c> that the
/// next tick does depend on. Linked into the test project of every game; <see cref="AssertCoversRegistry"/> fails when a
/// module the game registers was in none of the checked worlds.
/// </summary>
internal sealed class StateContract(IGame game)
{
    private readonly SortedSet<string> _checked = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs the world of <paramref name="create"/> for <paramref name="ticks"/> ticks; at every tick of
    /// <paramref name="saves"/> its state is exported, imported (<paramref name="bind"/> connects what a host connects,
    /// such as the cells of a streamed world), exported again and run on to the end.
    /// </summary>
    public void Check(string name, Func<World> create, Func<long, InputFrame> input, long ticks, long[] saves, Action<World>? bind = null)
    {
        var texts = new List<string>();
        string end;
        using (var straight = create())
        {
            foreach (var module in straight.Modules)
            {
                Assert.True(game.Modules.Contains(module.Id), $"{name}: module {module.Id} is not in the registry of game {game.Name}");
                _checked.Add(module.Id);
            }
            foreach (var save in saves)
            {
                Run(straight, input, save);
                texts.Add(straight.ExportState());
            }
            Run(straight, input, ticks);
            end = straight.ExportState();
        }
        for (var i = 0; i < saves.Length; i++)
        {
            using var loaded = game.ImportState(texts[i]);
            bind?.Invoke(loaded);
            AssertSame(texts[i], loaded.ExportState(), $"{name}: the state of tick {saves[i]} read back and written again");
            Run(loaded, input, ticks);
            AssertSame(end, loaded.ExportState(), $"{name}: tick {ticks} of the run continued from the state of tick {saves[i]}");
        }
    }

    /// <summary>Every module the game can read from state text was in a checked world.</summary>
    public void AssertCoversRegistry() => Assert.Equal(game.Modules.Ids, _checked);

    private static void Run(World world, Func<long, InputFrame> input, long until)
    {
        Assert.True(world.Tick <= until, $"saves must be in increasing order and before the end, got {until} at tick {world.Tick}");
        while (world.Tick < until)
            world.Step(input(world.Tick));
    }

    // Names the first key that differs: the whole texts are thousands of lines.
    private static void AssertSame(string expected, string actual, string what)
    {
        if (expected == actual)
            return;
        var want = expected.Split('\n');
        var got = actual.Split('\n');
        var line = 0;
        while (line < want.Length && line < got.Length && want[line] == got[line])
            line++;
        Assert.Fail($"{what} differs at line {line + 1}: expected '{(line < want.Length ? want[line] : "<end>")}', got '{(line < got.Length ? got[line] : "<end>")}'");
    }
}

/// <summary>A streamed world without a single cell: enough for a <see cref="WorldStream"/> to step and to be saved.</summary>
internal sealed class NoCells : ICellSource
{
    public WorldStreamSettings Settings => WorldStreamSettings.Default;

    public bool Contains(CellId cell) => false;

    public void Request(CellId cell)
    {
    }

    public ISurfaceQuery Wait(CellId cell, long? tick) => throw new InvalidOperationException($"cell {cell} was never offered");

    public void Release(CellId cell)
    {
    }
}
