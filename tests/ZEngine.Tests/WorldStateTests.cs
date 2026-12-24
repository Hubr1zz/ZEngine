using System.Text;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>The world as a module host: state text, hashing, module order and strict reading (through <see cref="FakeGame"/>).</summary>
public sealed class WorldStateTests
{
    public static TheoryData<ulong, int> SeedsAndTicks()
    {
        var data = new TheoryData<ulong, int>();
        foreach (var seed in new ulong[] { 0, 1, 12345, ulong.MaxValue })
        {
            foreach (var ticks in new[] { 0, 1, 137 })
                data.Add(seed, ticks);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SeedsAndTicks))]
    public void ExportImportExportIsByteIdentical(ulong seed, int ticks)
    {
        using var world = FakeGame.Run(FakeGame.NewWorld(seed), ticks);
        var text1 = world.ExportState();
        using var imported = FakeGame.Import(text1);
        var text2 = imported.ExportState();
        Assert.Equal(Encoding.UTF8.GetBytes(text1), Encoding.UTF8.GetBytes(text2));
    }

    [Fact]
    public void ExportHasNamespacedSortedKeysAndListsTheModules()
    {
        using var world = FakeGame.Run(FakeGame.NewWorld(42, 50), 10);
        var lines = world.ExportState().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var keys = lines.Select(line => line[..line.IndexOf(" = ", StringComparison.Ordinal)]).ToArray();
        Assert.Equal(keys.Order(StringComparer.Ordinal).ToArray(), keys);
        Assert.Contains($"state.format = {World.StateFormat}", lines);
        Assert.Contains("world.modules = fake.counter", lines);
        Assert.Contains("world.seed = 42", lines);
        Assert.Contains("world.tick = 10", lines);
        Assert.Contains("world.tick_rate = 50", lines);
        Assert.All(keys, key => Assert.Contains('.', key));
        Assert.Contains(lines, line => line.StartsWith("world.rng = 0x", StringComparison.Ordinal));
    }

    [Fact]
    public void AWorldWithoutModulesSaysSoAndRoundTrips()
    {
        using var world = new World(3, FixedTimestep.DefaultTickRate, FakeGame.Instance.Input);
        world.Step(InputFrame.Neutral(world.Layout));
        var text = world.ExportState();
        Assert.Contains($"world.modules = {World.NoModules}\n", text);
        using var imported = FakeGame.Import(text);
        Assert.Empty(imported.Modules);
        Assert.Equal(text, imported.ExportState());
    }

    [Fact]
    public void HashIsFnvOfExportedTextAndFollowsEveryInput()
    {
        using var world = FakeGame.Run(FakeGame.NewWorld(5), 100);
        Assert.Equal(Fnv1a64.Hash(world.ExportState()), world.ComputeHash());
        using var other = FakeGame.Run(FakeGame.NewWorld(6), 100);
        Assert.NotEqual(world.ComputeHash(), other.ComputeHash());
        using var salted = FakeGame.Run(FakeGame.NewWorld(5), 100, 1);
        Assert.NotEqual(world.ComputeHash(), salted.ComputeHash());
        var before = world.ComputeHash();
        FakeGame.Run(world, 1);
        Assert.NotEqual(before, world.ComputeHash());
    }

    [Fact]
    public void ModulesAreUniqueAndFoundByType()
    {
        using var world = FakeGame.NewWorld(1);
        Assert.NotNull(world.Get<FakeCounter>());
        Assert.Null(world.Get<CreatureField>());
        Assert.Throws<ArgumentException>(() => world.AddModule(new FakeCounter()));
        var registry = new WorldModuleRegistry();
        registry.Register(FakeCounter.ModuleId, (reader, _) => FakeCounter.Read(reader));
        Assert.Throws<ArgumentException>(() => registry.Register(FakeCounter.ModuleId, (reader, _) => FakeCounter.Read(reader)));
        Assert.Throws<ArgumentException>(() => registry.Register("NotAnId", (reader, _) => FakeCounter.Read(reader)));
    }

    [Fact]
    public void ImportRejectsBadState()
    {
        using var world = FakeGame.Run(FakeGame.NewWorld(9), 50);
        var text = world.ExportState();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

        var withoutRng = string.Join("\n", lines.Where(line => !line.StartsWith("world.rng", StringComparison.Ordinal))) + "\n";
        var missing = Assert.Throws<FormatException>(() => FakeGame.Import(withoutRng));
        Assert.Contains("world.rng", missing.Message);

        var extra = Assert.Throws<FormatException>(() => FakeGame.Import(text + "world.extra = 1\n"));
        Assert.Contains("world.extra", extra.Message);

        Assert.Throws<FormatException>(() => FakeGame.Import(text.Replace($"state.format = {World.StateFormat}", "state.format = 4", StringComparison.Ordinal)));

        var unknown = Assert.Throws<FormatException>(() => FakeGame.Import(text.Replace("world.modules = fake.counter", "world.modules = fake.counter,fake.other", StringComparison.Ordinal)));
        Assert.Contains("fake.other", unknown.Message);
        Assert.Throws<FormatException>(() => FakeGame.Import(text.Replace("world.modules = fake.counter", "world.modules = fake.counter,fake.counter", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => FakeGame.Import(text.Replace("world.modules = fake.counter", "world.modules = none", StringComparison.Ordinal)));

        var badSum = lines.Select(line => line.StartsWith("fake.sum ", StringComparison.Ordinal) ? "fake.sum = abc" : line);
        Assert.Throws<FormatException>(() => FakeGame.Import(string.Join("\n", badSum) + "\n"));
    }

    [Fact]
    public void StepRejectsAFrameOfAnotherLayout()
    {
        using var world = FakeGame.NewWorld(1);
        Assert.Throws<ArgumentException>(() => world.Step(InputFrame.Neutral(new InputLayout(FakeGame.Instance.Input.Actions))));
    }

    [Fact]
    public void TickRateChangesSimulation()
    {
        using var fast = FakeGame.Run(FakeGame.NewWorld(7, 60), 30);
        using var slow = FakeGame.Run(FakeGame.NewWorld(7, 30), 30);
        Assert.NotEqual(fast.ComputeHash(), slow.ComputeHash());
        Assert.Throws<ArgumentOutOfRangeException>(() => FakeGame.NewWorld(1, 0));
    }
}
