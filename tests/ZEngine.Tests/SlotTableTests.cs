using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

public sealed class SlotTableTests
{
    private const string Prefix = "pool.";

    [Fact]
    public void AllocatesSlotsInOrder()
    {
        var table = new SlotTable(8);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(table.TryAllocate(out var handle));
            Assert.Equal(i, handle.Index);
            Assert.True(table.IsAlive(handle));
        }
        Assert.Equal(5, table.Count);
        Assert.Equal(5, table.HighWater);
        Assert.Equal(8, table.Capacity);
        Assert.Equal(Handle.First, table.HandleAt(0));
    }

    [Fact]
    public void ReusesLastFreedFirst()
    {
        var table = new SlotTable(8);
        var handles = Allocate(table, 5);
        Free(table, handles[1]);
        Free(table, handles[3]);
        Assert.Equal([3, 1, 5], Allocate(table, 3).Select(handle => handle.Index));
        Assert.Equal(6, table.HighWater);
    }

    [Fact]
    public void AStaleHandleReachesNothingAfterItsSlotIsReused()
    {
        var table = new SlotTable(4);
        var old = Allocate(table, 1)[0];
        Free(table, old);
        Assert.False(table.IsAlive(old));
        Assert.False(table.Remove(old));
        var reused = Allocate(table, 1)[0];
        Assert.Equal(old.Index, reused.Index);
        Assert.Equal(old.Generation + 2, reused.Generation);
        Assert.False(table.IsAlive(old));
        Assert.False(table.Remove(old));
        Assert.True(table.IsAlive(reused));
        Assert.False(table.IsAlive(Handle.None));
        Assert.False(table.Remove(Handle.None));
    }

    [Fact]
    public void RequestsAreCarriedOutByCommit()
    {
        var table = new SlotTable(3);
        var first = Allocate(table, 2)[0];
        Assert.True(table.Remove(first));
        Assert.False(table.Remove(first));
        Assert.True(table.TrySpawn(out var spawned));
        Assert.Equal(SlotPhase.Removing, table.PhaseAt(first.Index));
        Assert.Equal(SlotPhase.Spawning, table.PhaseAt(spawned.Index));
        Assert.True(table.IsAlive(first));
        Assert.False(table.IsAlive(spawned));
        Assert.Equal(Handle.None, table.HandleAt(spawned.Index));
        Assert.Equal(2, table.Count);
        Assert.Empty(table.Spawned.ToArray());

        Assert.True(table.Commit());
        Assert.False(table.IsAlive(first));
        Assert.True(table.IsAlive(spawned));
        Assert.Equal(2, table.Count);
        Assert.Equal([spawned], table.Spawned.ToArray());
        Assert.Equal([first], table.Removed.ToArray());

        Assert.False(table.Commit());
        Assert.Empty(table.Spawned.ToArray());
        Assert.Empty(table.Removed.ToArray());
    }

    [Fact]
    public void AnEntityThatIsStillSpawningIsGivenUpAtOnce()
    {
        var table = new SlotTable(1);
        Assert.True(table.TrySpawn(out var given));
        Assert.True(table.Remove(given));
        Assert.True(table.TrySpawn(out var again));
        Assert.Equal(given.Index, again.Index);
        Assert.NotEqual(given, again);
        table.Commit();
        Assert.Equal([again], table.Spawned.ToArray());
        Assert.Empty(table.Removed.ToArray());
    }

    [Fact]
    public void AFullTableRefusesAndDoesNotGrow()
    {
        var table = new SlotTable(3);
        var handles = Allocate(table, 3);
        Assert.False(table.TryAllocate(out var handle));
        Assert.Equal(Handle.None, handle);
        // A slot given up in this tick is free only in the next one.
        Assert.True(table.Remove(handles[1]));
        Assert.False(table.TrySpawn(out handle));
        Assert.Equal(Handle.None, handle);
        table.Commit();
        Assert.True(table.TrySpawn(out handle));
        Assert.Equal(1, handle.Index);
        Assert.Equal(3, table.Capacity);
    }

    [Fact]
    public void SceneIdsFindTheirEntityUntilItIsGone()
    {
        var table = new SlotTable(4);
        Assert.True(table.TryAllocate(out var lamp, "entity.lamp"));
        Assert.Throws<ArgumentException>(() => table.TryAllocate(out _, "entity.lamp"));
        table = Read(Text(table));
        Assert.Equal(lamp, table.Find("entity.lamp"));
        Assert.Equal("entity.lamp", table.SceneIdOf(lamp));
        Free(table, lamp);
        Assert.Equal(Handle.None, table.Find("entity.lamp"));
        Assert.Null(table.SceneIdOf(lamp));
        var other = Allocate(table, 1)[0];
        Assert.Null(table.SceneIdOf(other));
    }

    [Fact]
    public void ARoundTripInTheMiddleContinuesTheSame()
    {
        const int saveAt = 150;
        const int steps = 400;
        var original = new SlotTable(32);
        for (var step = 0; step < saveAt; step++)
            ScriptStep(original, step);

        var text = Text(original);
        // The case that matters: free slots and requests of both kinds that wait for the end of the tick.
        Assert.Contains("phase = free", text);
        Assert.Contains("phase = spawning", text);
        Assert.Contains("phase = removing", text);
        var restored = Read(text);
        Assert.Equal(text, Text(restored));
        Assert.Equal(original.Count, restored.Count);
        for (var step = saveAt; step < steps; step++)
            Assert.Equal(ScriptStep(original, step), ScriptStep(restored, step));
        Assert.Equal(Text(original), Text(restored));
    }

    [Fact]
    public void HandlesReadBackWhatTheyWrite()
    {
        foreach (var handle in new[] { Handle.None, Handle.First, new Handle(65535, uint.MaxValue) })
        {
            Assert.True(Handle.TryParse(handle.ToString(), out var read));
            Assert.Equal(handle, read);
        }
        foreach (var text in new[] { "", "3", "3:", ":1", "3:2", "3:0", "-1:1", "3:1:1", "None", " 3:1" })
            Assert.False(Handle.TryParse(text, out _), text);
    }

    [Theory]
    [InlineData("pool.slot.0.next_free = -1", "pool.slot.0.next_free = 2")]
    [InlineData("pool.slot.0.next_free = -1", "pool.slot.0.next_free = 1")]
    [InlineData("pool.slot.0.next_free = -1", "pool.slot.0.next_free = 7")]
    [InlineData("pool.free_head = 2", "pool.free_head = 0")]
    [InlineData("pool.free_head = 2", "pool.free_head = -1")]
    [InlineData("pool.capacity = 4", "pool.capacity = 2")]
    [InlineData("pool.capacity = 4", "pool.capacity = 0")]
    [InlineData("pool.capacity = 4", "pool.capacity = 70000")]
    [InlineData("pool.slot.1.generation = 1\n", "")]
    [InlineData("pool.slot.1.generation = 1", "pool.slot.1.generation = 2")]
    [InlineData("pool.slot.0.generation = 2", "pool.slot.0.generation = 0")]
    [InlineData("pool.slot.1.next_free = -1", "pool.slot.1.next_free = 0")]
    [InlineData("pool.slot.1.phase = alive", "pool.slot.1.phase = free")]
    [InlineData("pool.slot.0.scene = none", "pool.slot.0.scene = entity.gone")]
    [InlineData("pool.slot.1.scene = none", "pool.slot.1.scene = lamp")]
    public void DamagedStateIsRejected(string from, string to)
    {
        // Slots 0 and 2 of three freed, in that order: the free list is 2, 0.
        var table = new SlotTable(4);
        var handles = Allocate(table, 3);
        Free(table, handles[0]);
        Free(table, handles[2]);
        var text = Text(table);
        Assert.Equal(text, Text(Read(text)));
        Assert.Contains(from, text, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => Read(text.Replace(from, to, StringComparison.Ordinal)));
    }

    /// <summary>Everything that changes the table throws in a job, also in one so small that it runs on the calling thread.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void JobsMayNotSpawnOrRemove(int threads)
    {
        using var pool = new WorkerPool(threads);
        var table = new SlotTable(4);
        var handle = Allocate(table, 1)[0];
        var before = Text(table);
        foreach (var request in new Action[] { () => table.TrySpawn(out _), () => table.TryAllocate(out _), () => table.Remove(handle) })
        {
            Assert.Throws<InvalidOperationException>(() => pool.Run(new CallJob(request), 1, 1));
            Assert.Throws<InvalidOperationException>(() => pool.Run(new CallJob(request), 8, 1));
        }
        Assert.Equal(before, Text(table));
        Assert.True(table.TrySpawn(out _));
    }

    private readonly struct CallJob(Action call) : IRangeJob
    {
        public void Execute(int start, int end, int worker) => call();
    }

    /// <summary>A fixed mix of requests that depends only on the step and the table; a commit every eighth step.</summary>
    private static Handle ScriptStep(SlotTable table, int step)
    {
        if (step % 8 == 7)
            table.Commit();
        Handle handle;
        if ((uint)step * 2654435761u >> 28 < 7)
        {
            table.TrySpawn(out handle);
            return handle;
        }
        handle = table.HighWater == 0 ? Handle.None : table.HandleAt(step * 31 % table.HighWater);
        table.Remove(handle);
        return handle;
    }

    private static void Free(SlotTable table, Handle handle)
    {
        Assert.True(table.Remove(handle));
        Assert.True(table.Commit());
    }

    private static Handle[] Allocate(SlotTable table, int count)
    {
        var handles = new Handle[count];
        for (var i = 0; i < count; i++)
            Assert.True(table.TryAllocate(out handles[i]));
        return handles;
    }

    private static string Text(SlotTable table)
    {
        var writer = new ParamWriter();
        table.WriteState(writer, Prefix);
        return writer.ToString();
    }

    private static SlotTable Read(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        var reader = new ParamReader(file);
        var table = SlotTable.ReadState(reader, Prefix);
        reader.EnsureAllRead();
        return table;
    }
}
