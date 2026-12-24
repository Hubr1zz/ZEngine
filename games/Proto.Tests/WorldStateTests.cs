using System.Text;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

public sealed class WorldStateTests
{
    public static TheoryData<ulong, int> SeedsAndTicks()
    {
        var data = new TheoryData<ulong, int>();
        foreach (var seed in new ulong[] { 0, 1, 12345, ulong.MaxValue })
        {
            foreach (var ticks in new[] { 0, 1, 137, 600 })
                data.Add(seed, ticks);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SeedsAndTicks))]
    public void ExportImportExportIsByteIdentical(ulong seed, int ticks)
    {
        var world = SimTestInputs.Run(TestGame.NewWorld(seed), ticks);
        var text1 = world.ExportState();
        var text2 = TestGame.Import(text1).ExportState();
        Assert.Equal(text1, text2);
        Assert.Equal(Encoding.UTF8.GetBytes(text1), Encoding.UTF8.GetBytes(text2));
    }

    [Fact]
    public void ExportHasNamespacedSortedKeys()
    {
        var world = SimTestInputs.Run(TestGame.NewWorld(42, 50), 10);
        var lines = world.ExportState().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var keys = lines.Select(line => line[..line.IndexOf(" = ", StringComparison.Ordinal)]).ToArray();
        Assert.Equal(keys.Order(StringComparer.Ordinal).ToArray(), keys);
        Assert.Contains($"state.format = {World.StateFormat}", lines);
        Assert.Contains("world.modules = placeholder.point,weather.field,day.field", lines);
        Assert.Contains("world.seed = 42", lines);
        Assert.Contains("world.tick = 10", lines);
        Assert.Contains("world.tick_rate = 50", lines);
        Assert.All(keys, key => Assert.Contains('.', key));
        Assert.Contains(lines, line => line.StartsWith("world.rng = 0x", StringComparison.Ordinal));
    }

    [Fact]
    public void HashIsFnvOfExportedText()
    {
        var world = SimTestInputs.Run(TestGame.NewWorld(5), 100);
        Assert.Equal(Fnv1a64.Hash(world.ExportState()), world.ComputeHash());

        var other = SimTestInputs.Run(TestGame.NewWorld(6), 100);
        Assert.NotEqual(world.ComputeHash(), other.ComputeHash());

        var before = world.ComputeHash();
        SimTestInputs.Run(world, 1);
        Assert.NotEqual(before, world.ComputeHash());
    }

    [Fact]
    public void ImportRejectsBadState()
    {
        var text = SimTestInputs.Run(TestGame.NewWorld(9), 50).ExportState();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

        var withoutRng = string.Join("\n", lines.Where(line => !line.StartsWith("world.rng", StringComparison.Ordinal))) + "\n";
        var missing = Assert.Throws<FormatException>(() => TestGame.Import(withoutRng));
        Assert.Contains("world.rng", missing.Message);

        var extra = Assert.Throws<FormatException>(() => TestGame.Import(text + "world.extra = 1\n"));
        Assert.Contains("world.extra", extra.Message);

        Assert.Contains($"state.format = {World.StateFormat}", text);
        Assert.Throws<FormatException>(() => TestGame.Import(text.Replace($"state.format = {World.StateFormat}", "state.format = 4", StringComparison.Ordinal)));

        var unknownModule = Assert.Throws<FormatException>(() => TestGame.Import(text.Replace("world.modules = placeholder.point,weather.field,day.field", "world.modules = placeholder.point,unknown.module", StringComparison.Ordinal)));
        Assert.Contains("unknown.module", unknownModule.Message);

        var badFloat = lines.Select(line => line.StartsWith("placeholder.position.x ", StringComparison.Ordinal) ? "placeholder.position.x = abc" : line);
        Assert.Throws<FormatException>(() => TestGame.Import(string.Join("\n", badFloat) + "\n"));
    }

    [Fact]
    public void PlaceholderIsDrivenByInput()
    {
        var neutral = InputFrame.Neutral(TestGame.Layout);
        var right = neutral.WithAxis(PlaceholderActions.MoveX, (short)32767);
        var idle = TestGame.NewWorld(11);
        var pushed = TestGame.NewWorld(11);
        for (var i = 0; i < 120; i++)
        {
            idle.Step(neutral);
            pushed.Step(right);
        }
        Assert.NotEqual(idle.Point.Position.X, pushed.Point.Position.X);
        Assert.True(pushed.Point.Position.X > idle.Point.Position.X);

        var jumper = TestGame.NewWorld(11);
        var held = neutral.WithButton(PlaceholderActions.Jump, true);
        var maxY = 0f;
        for (var i = 0; i < 60; i++)
        {
            jumper.Step(held);
            maxY = Math.Max(maxY, jumper.Point.Position.Y);
        }
        Assert.True(jumper.Point.Jumps >= 1);
        Assert.True(maxY > 0f);
    }

    [Fact]
    public void TickRateChangesSimulation()
    {
        var fast = SimTestInputs.Run(TestGame.NewWorld(7, 60), 30);
        var slow = SimTestInputs.Run(TestGame.NewWorld(7, 30), 30);
        Assert.NotEqual(fast.ComputeHash(), slow.ComputeHash());
        Assert.Throws<ArgumentOutOfRangeException>(() => TestGame.NewWorld(1, 0));
    }
}
