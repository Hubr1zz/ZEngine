using System.Numerics;
using ZEngine.Simulation;

namespace ZEngine.Tests;

public sealed class FeedbackEntryTests
{
    private static FeedbackEntry Sample(string note = "方块 卡进 墙角 after jump") => new()
    {
        Created = "2026-12-16T21:05:33+08:00",
        Commit = "0123456789abcdef0123456789abcdef01234567",
        CommitDirty = true,
        Note = note,
        Replay = "clip.replay",
        Screenshot = "screenshot.png",
        Scene = "shadowbox",
        Params = "testbed/assets/testbed.params",
        Camera = "4,3,6,-30.5,-20",
        Tick = 1234,
        ClipStartTick = 900,
        ClipTicks = 334,
        PlayerPosition = new Vector3(1.25f, 0.375f, -3.1415927f),
    };

    private static string ReplaceLine(string text, string oldLine, string newLine)
    {
        Assert.Contains(oldLine + "\n", text);
        var replacement = newLine.Length == 0 ? "" : newLine + "\n";
        return text.Replace(oldLine + "\n", replacement, StringComparison.Ordinal);
    }

    [Fact]
    public void RoundTripsByteExact()
    {
        var entry = Sample();
        var text = entry.ToText();
        var parsed = FeedbackEntry.Parse(text);
        Assert.Equal(entry, parsed);
        Assert.Equal(text, parsed.ToText());
        Assert.StartsWith("# ZEngine playtest feedback.", text);
        Assert.Contains("feedback.commit_dirty = 1\n", text);
        Assert.Contains("feedback.note = 方块 卡进 墙角 after jump\n", text);
    }

    [Fact]
    public void UnfilledNoteRoundTrips()
    {
        var entry = Sample(FeedbackEntry.NoteUnfilled) with { CommitDirty = false, Screenshot = FeedbackEntry.None, Params = FeedbackEntry.None };
        var text = entry.ToText();
        var parsed = FeedbackEntry.Parse(text);
        Assert.Equal("(待填)", parsed.Note);
        Assert.False(parsed.CommitDirty);
        Assert.Equal(text, parsed.ToText());
    }

    [Fact]
    public void RejectsUnknownKey()
    {
        var text = Sample().ToText() + "feedback.extra = 1\n";
        Assert.Throws<FormatException>(() => FeedbackEntry.Parse(text));
    }

    [Fact]
    public void RejectsKeyOutsidePrefix()
    {
        var text = Sample().ToText() + "other.key = 1\n";
        Assert.Throws<FormatException>(() => FeedbackEntry.Parse(text));
    }

    [Fact]
    public void RejectsMissingKey()
    {
        var entry = Sample();
        var text = ReplaceLine(entry.ToText(), $"feedback.commit = {entry.Commit}", "");
        Assert.Throws<FormatException>(() => FeedbackEntry.Parse(text));
    }

    [Fact]
    public void RejectsUnsupportedFormat()
    {
        var text = ReplaceLine(Sample().ToText(), "feedback.format = 1", "feedback.format = 2");
        Assert.Throws<FormatException>(() => FeedbackEntry.Parse(text));
    }

    [Fact]
    public void RejectsCommitDirtyOutsideZeroOrOne()
    {
        var text = ReplaceLine(Sample().ToText(), "feedback.commit_dirty = 1", "feedback.commit_dirty = 2");
        Assert.Throws<FormatException>(() => FeedbackEntry.Parse(text));
    }
}
