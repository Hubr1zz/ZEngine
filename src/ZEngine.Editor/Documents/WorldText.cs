using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>
/// Changes to the text of a <c>.world</c> file, line by line: what a person wrote around the changed lines stays. Every
/// method takes the text and returns the new one; <see cref="WorldFile.Parse"/> decides whether it is still a world.
/// </summary>
internal static class WorldText
{
    private const string RegionPrefix = "region.";
    private const string PassagePrefix = "passage.";

    /// <summary>A world of one region with the streaming numbers of docs/引擎MVP架构.md 2.2, which fit a player of at most 10 m/s.</summary>
    public static string Create(string region, string file) => $"""
        # ZEngine world. Format: docs/场景格式.md 第 9 节
        region.{region}.file = {file}

        stream.cell = 16
        stream.active_radius = 8
        stream.focus_speed = 10
        stream.keep_margin = 8
        stream.activation_ticks = 60

        """.ReplaceLineEndings("\n");

    public static string AddRegion(string text, string name, string file) => Insert(text, LastLine(text, RegionPrefix), [$"{RegionPrefix}{name}.file = {file}"]);

    /// <summary>Removes the line that names <paramref name="file"/>.</summary>
    public static string RemoveRegion(string text, string file)
    {
        var entry = ParamDocument.Parse(text).Entries.First(entry => entry.Key.StartsWith(RegionPrefix, StringComparison.Ordinal) && string.Equals(entry.Value, file, StringComparison.OrdinalIgnoreCase));
        return RemoveLines(text, [entry.Line]);
    }

    /// <summary>A block of its own after the other passages, or after the regions.</summary>
    public static string AddPassage(string text, in WorldPassage passage)
    {
        var after = LastLine(text, PassagePrefix);
        if (after == 0)
            after = LastLine(text, RegionPrefix);
        var prefix = $"{PassagePrefix}{passage.Name}.";
        return Insert(text, after, ["", $"{prefix}from = {passage.From}", $"{prefix}to = {passage.To}", $"{prefix}position = {Format(passage.Position)}", $"{prefix}size = {Format(passage.Size)}"]);
    }

    public static string RemovePassage(string text, string name)
    {
        var prefix = $"{PassagePrefix}{name}.";
        return RemoveLines(text, [.. ParamDocument.Parse(text).Entries.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(entry => entry.Line)]);
    }

    /// <summary>Rewrites one value; nothing happens when it is already that.</summary>
    public static string Set(string text, string key, string value, bool human = true)
    {
        var document = ParamDocument.Parse(text);
        if (document.TryGet(key, out var entry) && entry.Value == value)
            return text;
        document.Set(key, value, human || entry.Tuned);
        return document.Text;
    }

    /// <summary>Passages name regions by their entity id; after a rename they name the new one.</summary>
    public static string RenameRegion(string text, string id, string newId)
    {
        foreach (var entry in ParamDocument.Parse(text).Entries.Where(entry => entry.Value == id && entry.Key.StartsWith(PassagePrefix, StringComparison.Ordinal)).ToArray())
            text = Set(text, entry.Key, newId, human: false);
        return text;
    }

    public static string Format(Vector3 value) => string.Create(CultureInfo.InvariantCulture, $"{value.X} {value.Y} {value.Z}");

    // 1-based, 0 when there is none.
    private static int LastLine(string text, string prefix) => ParamDocument.Parse(text).Entries.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(entry => entry.Line).LastOrDefault();

    private static string Insert(string text, int afterLine, IReadOnlyList<string> added)
    {
        var lines = text.Split('\n').ToList();
        var end = text.Contains("\r\n", StringComparison.Ordinal) ? "\r" : "";
        // The last line of a text without a line end gets one, so that two entries never share a line.
        if (afterLine == lines.Count)
            lines[^1] += end;
        lines.InsertRange(afterLine, added.Select(line => line + end));
        return string.Join('\n', lines);
    }

    private static string RemoveLines(string text, IReadOnlyCollection<int> numbers)
    {
        var lines = text.Split('\n').ToList();
        foreach (var number in numbers.OrderDescending())
        {
            lines.RemoveAt(number - 1);
            // No double blank line where a block was.
            if (number >= 2 && number < lines.Count && IsBlank(lines[number - 2]) && IsBlank(lines[number - 1]))
                lines.RemoveAt(number - 1);
        }
        return string.Join('\n', lines);
    }

    private static bool IsBlank(string line) => line.AsSpan().Trim().IsEmpty;
}
