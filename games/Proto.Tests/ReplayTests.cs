using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

public sealed class ReplayTests
{
    private static List<InputFrame> Script(long startTick, int count, int salt = 0)
    {
        var frames = new List<InputFrame>();
        for (var i = 0; i < count; i++)
            frames.Add(SimTestInputs.At(startTick + i, salt));
        return frames;
    }

    private static string ValidSeedReplayText()
    {
        var neutral = InputFrame.Neutral(TestGame.Layout);
        var jump = neutral.WithButton(PlaceholderActions.Jump, true);
        return Replay.FromSeed(TestGame.Game, 7, 60, [neutral, jump, jump]).ToText();
    }

    private static string ReplaceLine(string text, string oldLine, string newLine)
    {
        Assert.Contains(oldLine + "\n", text);
        var replacement = newLine.Length == 0 ? "" : newLine + "\n";
        return text.Replace(oldLine + "\n", replacement, StringComparison.Ordinal);
    }

    private static string InlineReplayText()
    {
        var world = SimTestInputs.Run(TestGame.NewWorld(5), 200);
        return Replay.FromState(TestGame.Game, world.ExportState(), Script(200, 300), 0xDEADBEEFUL).ToText();
    }

    [Fact]
    public void SeedReplayRoundTripsByteExact()
    {
        var replay = Replay.FromSeed(TestGame.Game, 99, 60, Script(0, 500));
        var text = replay.ToText();
        var parsed = Replay.Parse(TestGame.Game, text);
        Assert.Equal(text, parsed.ToText());
        Assert.Equal(replay.Inputs.ToArray(), parsed.Inputs.ToArray());
        Assert.Equal(replay.Seed, parsed.Seed);
        Assert.Equal(replay.TickRate, parsed.TickRate);
        Assert.Null(parsed.StartState);
        Assert.Null(parsed.EndHash);
    }

    [Fact]
    public void InlineReplayRoundTripsByteExact()
    {
        var world = SimTestInputs.Run(TestGame.NewWorld(5), 200);
        var state = world.ExportState();
        var replay = Replay.FromState(TestGame.Game, state, Script(200, 300), 0xDEADBEEFUL);
        var text = replay.ToText();
        var parsed = Replay.Parse(TestGame.Game, text);
        Assert.Equal(text, parsed.ToText());
        Assert.Equal(state, parsed.StartState);
        Assert.Equal(0xDEADBEEFUL, parsed.EndHash);
        Assert.Contains("replay.start = inline", text);
        Assert.Contains("start.world.tick = 200", text);
        Assert.Contains("replay.end_hash = 0x00000000DEADBEEF", text);
    }

    [Fact]
    public void TextFormatShape()
    {
        var neutral = InputFrame.Neutral(TestGame.Layout);
        var jump = neutral.WithButton(PlaceholderActions.Jump, true);
        var text = Replay.FromSeed(TestGame.Game, 1, 60, [neutral, jump, jump, neutral]).ToText();
        Assert.StartsWith("#", text);
        Assert.Contains("replay.format = 1", text);
        Assert.Contains("replay.seed = 1", text);
        Assert.Contains("replay.start = seed", text);
        Assert.Contains("replay.tick_rate = 60", text);
        Assert.Contains("replay.ticks = 4", text);
        Assert.Contains("input.000001.player.jump = 1", text);
        Assert.Contains("input.000003.player.jump = 0", text);
        Assert.DoesNotContain("input.000002", text);
        Assert.DoesNotContain("input.000000", text);
    }

    [Fact]
    public void RunMatchesDirectStepping()
    {
        var replay = Replay.FromSeed(TestGame.Game, 3, 60, Script(0, 400));
        Assert.Equal(SimTestInputs.Run(TestGame.NewWorld(3), 400).ComputeHash(), replay.Run(TestGame.Game).ComputeHash());
    }

    [Fact]
    public void ParseRejectsBadFiles()
    {
        var text = ValidSeedReplayText();
        Assert.Equal(3, Replay.Parse(TestGame.Game, text).Inputs.Length);

        var missingSeed = Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.seed = 7", "")));
        Assert.Contains("replay.seed", missingSeed.Message);

        var unknownAction = Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "input.000000.player.fly = 1\n"));
        Assert.Contains("player.fly", unknownAction.Message);

        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "input.000009.player.jump = 1\n"));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "input.000001.player.jump = 1", "input.000001.player.jump = 2")));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "input.000000.player.move_x = 40000\n"));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.start = seed", "replay.start = file")));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "foo.bar = 1\n"));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.format = 1", "replay.format = 2")));
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "start.world.tick = 0\n"));
        var duplicate = Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, text + "input.1.player.jump = 1\n"));
        Assert.Contains("more than once", duplicate.Message);
        // A damaged tick count is refused before anything is allocated for it.
        var tooLong = Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.ticks = 3", "replay.ticks = 2147483647")));
        Assert.Contains("replay.ticks", tooLong.Message);
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.ticks = 3", $"replay.ticks = {Replay.MaxTicks + 1}")));
    }

    [Fact]
    public void InlineHeaderMustMatchStartState()
    {
        var text = InlineReplayText();
        Assert.Equal(300, Replay.Parse(TestGame.Game, text).Inputs.Length);
        Assert.Throws<FormatException>(() => Replay.Parse(TestGame.Game, ReplaceLine(text, "replay.seed = 5", "replay.seed = 777777")));
    }
}
