using System.Numerics;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Writing the note typed in the feedback panel back into entry.feedback (only the note line changes).</summary>
public sealed class FeedbackNoteTests
{
    private const string PlaceholderLine = "feedback.note = (待填)";

    private static FeedbackEntry Sample() => new()
    {
        Created = "2026-12-16T21:05:33+08:00",
        Commit = "0123456789abcdef0123456789abcdef01234567",
        CommitDirty = true,
        Note = FeedbackEntry.NoteUnfilled,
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

    [Fact]
    public void WithNoteRewritesOnlyTheNoteLine()
    {
        var entry = Sample();
        var text = entry.ToText();
        var written = FeedbackEntry.WithNote(text, "方块 卡进 墙角");
        var before = text.Split('\n');
        var after = written.Split('\n');
        Assert.Equal(before.Length, after.Length);
        var changed = Enumerable.Range(0, before.Length).Where(i => before[i] != after[i]).ToArray();
        var line = Assert.Single(changed);
        Assert.Equal(PlaceholderLine, before[line]);
        Assert.Equal("feedback.note = 方块 卡进 墙角", after[line]);
        Assert.Equal(entry with { Note = "方块 卡进 墙角" }, FeedbackEntry.Parse(written));
    }

    [Fact]
    public void WithNoteKeepsCommentsOrderAndLineEndings()
    {
        // A file a human touched: CRLF, an extra comment, a trailing comment on the note line, keys out of order.
        var lines = Sample().ToText().TrimEnd('\n').Split('\n').ToList();
        var noteIndex = lines.IndexOf(PlaceholderLine);
        lines[noteIndex] = "  feedback.note   =   (待填)   # 补一句";
        lines.Insert(noteIndex, "# 人加的注释");
        (lines[^1], lines[^2]) = (lines[^2], lines[^1]);
        var text = string.Join("\r\n", lines) + "\r\n";

        var written = FeedbackEntry.WithNote(text, "跳起来穿墙了");
        Assert.Equal(text.Replace("(待填)", "跳起来穿墙了", StringComparison.Ordinal), written);
        Assert.Equal("跳起来穿墙了", FeedbackEntry.Parse(written).Note);
    }

    [Fact]
    public void WithNoteReplacesAnEarlierNote()
    {
        var first = FeedbackEntry.WithNote(Sample().ToText(), "第一版");
        var second = FeedbackEntry.WithNote(first, "第二版");
        Assert.Equal(first.Replace("第一版", "第二版", StringComparison.Ordinal), second);
        Assert.Equal(second, FeedbackEntry.WithNote(second, "第二版"));
    }

    [Fact]
    public void WithNoteRejectsBadInput()
    {
        var text = Sample().ToText();
        Assert.Throws<FormatException>(() => FeedbackEntry.WithNote(text.Replace(PlaceholderLine + "\n", "", StringComparison.Ordinal), "x"));
        Assert.Throws<FormatException>(() => FeedbackEntry.WithNote("not a param line\n", "x"));
        Assert.Throws<ArgumentException>(() => FeedbackEntry.WithNote(text, "has # comment"));
        Assert.Throws<ArgumentException>(() => FeedbackEntry.WithNote(text, ""));
    }

    [Theory]
    [InlineData("  墙角卡住了  ", "墙角卡住了")]
    [InlineData("第一行\r\n第二行\t尾", "第一行  第二行 尾")]
    [InlineData("修 #12 的坑", "修 ＃12 的坑")]
    [InlineData("值 = 3", "值 = 3")]
    [InlineData("keep @tuned", "keep ＠tuned")]
    [InlineData("@tuned", "＠tuned")]
    [InlineData("mail@tuned", "mail@tuned")]
    public void CleanNoteGivesAWritableValue(string typed, string expected)
    {
        var note = FeedbackEntry.CleanNote(typed);
        Assert.Equal(expected, note);
        var parsed = FeedbackEntry.Parse(FeedbackEntry.WithNote(Sample().ToText(), note!));
        Assert.Equal(expected, parsed.Note);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void CleanNoteOfNothingIsNull(string typed)
    {
        Assert.Null(FeedbackEntry.CleanNote(typed));
    }
}
