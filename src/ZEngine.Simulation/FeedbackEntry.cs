using System.Numerics;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// A playtest feedback entry (D18): what was recorded, where and on which commit. Pure text model, no IO and no clock;
/// the host supplies every value. Text form is documented in <c>docs/模拟状态与回放格式.md</c> section 11;
/// <see cref="ToText"/> and <see cref="Parse"/> round-trip byte-exactly.
/// </summary>
public sealed record FeedbackEntry
{
    public const int Format = 1;

    /// <summary>Note written at record time, replaced by a human afterwards.</summary>
    public const string NoteUnfilled = "(待填)";

    /// <summary>Value of <see cref="Screenshot"/> and <see cref="Params"/> when there is none.</summary>
    public const string None = "none";

    private const string Prefix = "feedback.";

    /// <summary>Full key of the note line in the entry text.</summary>
    public const string NoteKey = Prefix + "note";

    private const string Comment = "# ZEngine playtest feedback. Format: docs/模拟状态与回放格式.md\n";

    /// <summary>Local time with offset (ISO-8601), for humans only.</summary>
    public required string Created { get; init; }

    public required string Commit { get; init; }

    /// <summary>True when the working tree had uncommitted changes (or git info was unavailable).</summary>
    public required bool CommitDirty { get; init; }

    public required string Note { get; init; }

    /// <summary>Replay file name, next to the entry.</summary>
    public required string Replay { get; init; }

    /// <summary>Screenshot file name next to the entry, or <see cref="None"/>.</summary>
    public required string Screenshot { get; init; }

    public required string Scene { get; init; }

    /// <summary>Params path relative to the repository root, or <see cref="None"/>.</summary>
    public required string Params { get; init; }

    /// <summary>Camera in ZTestbed <c>--cam</c> syntax: <c>px,py,pz,yawDeg,pitchDeg</c>.</summary>
    public required string Camera { get; init; }

    public required long Tick { get; init; }

    public required long ClipStartTick { get; init; }

    public required long ClipTicks { get; init; }

    public required Vector3 PlayerPosition { get; init; }

    public string ToText()
    {
        var writer = new ParamWriter();
        writer.Set("format", Format);
        writer.Set("created", Created);
        writer.Set("commit", Commit);
        writer.Set("commit_dirty", CommitDirty ? 1 : 0);
        writer.Set("note", Note);
        writer.Set("replay", Replay);
        writer.Set("screenshot", Screenshot);
        writer.Set("scene", Scene);
        writer.Set("params", Params);
        writer.Set("camera", Camera);
        writer.Set("tick", Tick);
        writer.Set("clip_start_tick", ClipStartTick);
        writer.Set("clip_ticks", ClipTicks);
        writer.Set("player.position.x", PlayerPosition.X);
        writer.Set("player.position.y", PlayerPosition.Y);
        writer.Set("player.position.z", PlayerPosition.Z);

        var builder = new StringBuilder(Comment);
        writer.AppendTo(builder, Prefix);
        return builder.ToString();
    }

    /// <summary>
    /// Makes typed text writable as a note value, or returns null when nothing is left: control characters (line
    /// breaks, tabs) become spaces, the ends are trimmed, <c>#</c> (starts a comment in the format) becomes the
    /// full-width ＃ and a trailing <c>@tuned</c> token gets a full-width ＠.
    /// </summary>
    public static string? CleanNote(string typed)
    {
        var builder = new StringBuilder(typed.Length);
        foreach (var c in typed)
        {
            if (char.IsControl(c))
                builder.Append(' ');
            else if (c == '#')
                builder.Append('＃');
            else
                builder.Append(c);
        }
        var note = builder.ToString().Trim();
        if (note.Length == 0)
            return null;
        if (!ParamDocument.IsValidValue(note))
            note = note[..^ParamFile.TunedMarker.Length] + "＠" + ParamFile.TunedMarker[1..];
        return note;
    }

    /// <summary>
    /// Returns <paramref name="entryText"/> with only the <c>feedback.note</c> line rewritten to <paramref name="note"/>
    /// (see <see cref="CleanNote"/>); every other line, comment and line ending stays byte for byte. Throws
    /// <see cref="FormatException"/> when the text is malformed or has no note line, <see cref="ArgumentException"/>
    /// when the note cannot be written as a value.
    /// </summary>
    public static string WithNote(string entryText, string note)
    {
        if (!ParamDocument.TryParse(entryText, out var document, out var error))
            throw new FormatException("feedback: " + error);
        if (!document.TryGet(NoteKey, out _))
            throw new FormatException($"feedback: no '{NoteKey}' line");
        document.Set(NoteKey, note, false);
        return document.Text;
    }

    /// <summary>Parses entry text; throws <see cref="FormatException"/> on a missing, malformed or unknown key.</summary>
    public static FeedbackEntry Parse(string text)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException("feedback: " + error);
        foreach (var key in file.Keys)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal))
                throw new FormatException($"feedback: unknown key '{key}'");
        }

        var reader = new ParamReader(file, Prefix);
        var format = reader.GetInt32("format");
        if (format != Format)
            throw new FormatException($"feedback: format {format} is not supported (expected {Format})");
        var dirty = reader.GetInt32("commit_dirty");
        if (dirty is not (0 or 1))
            throw new FormatException($"feedback: commit_dirty must be 0 or 1, got {dirty}");
        var entry = new FeedbackEntry
        {
            Created = reader.GetString("created"),
            Commit = reader.GetString("commit"),
            CommitDirty = dirty == 1,
            Note = reader.GetString("note"),
            Replay = reader.GetString("replay"),
            Screenshot = reader.GetString("screenshot"),
            Scene = reader.GetString("scene"),
            Params = reader.GetString("params"),
            Camera = reader.GetString("camera"),
            Tick = reader.GetInt64("tick"),
            ClipStartTick = reader.GetInt64("clip_start_tick"),
            ClipTicks = reader.GetInt64("clip_ticks"),
            PlayerPosition = new Vector3(reader.GetFloat("player.position.x"), reader.GetFloat("player.position.y"), reader.GetFloat("player.position.z")),
        };
        reader.EnsureAllRead();
        return entry;
    }
}
