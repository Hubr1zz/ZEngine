using System.Buffers;
using System.Text;

namespace ZEngine.UI;

/// <summary>
/// Breaks a text into lines: at spaces between words, between any two Chinese characters, never before closing or after
/// opening punctuation. A word longer than the line is cut where it stops fitting. Allocates only when the list grows.
/// </summary>
internal static class TextBreaker
{
    // Punctuation that may not start a line, and punctuation that may not end one.
    private const string NotFirst = "，。、；：？！）】》」』”’％…—·,.;:?!)]}%";
    private const string NotLast = "（【《「『“‘([{";

    public static void Break(ReadOnlySpan<char> text, IUiFonts fonts, bool strong, int size, float maxWidth, List<UiLine> lines)
    {
        lines.Clear();
        var start = 0;
        while (true)
        {
            var end = text[start..].IndexOf('\n');
            var length = end < 0 ? text.Length - start : end;
            BreakParagraph(text, start, length, fonts, strong, size, maxWidth, lines);
            if (end < 0)
                return;
            start += length + 1;
        }
    }

    /// <summary>One line, cut where it stops fitting with room for an ellipsis.</summary>
    public static UiLine Fit(ReadOnlySpan<char> text, IUiFonts fonts, bool strong, int size, float maxWidth, out bool cut)
    {
        var width = Measure(text, fonts, strong, size);
        cut = width > maxWidth;
        if (!cut)
            return new UiLine(0, text.Length, width);
        var room = maxWidth - fonts.Advance(strong, size, Ellipsis, 0);
        var pen = 0f;
        var previous = 0;
        for (var i = 0; i < text.Length;)
        {
            var next = i + Decode(text, i, out var rune);
            var advance = fonts.Advance(strong, size, rune, previous);
            if (pen + advance > room)
                return new UiLine(0, i, pen);
            pen += advance;
            previous = rune;
            i = next;
        }
        return new UiLine(0, text.Length, pen);
    }

    public const int Ellipsis = '…';

    public static float Measure(ReadOnlySpan<char> text, IUiFonts fonts, bool strong, int size)
    {
        var width = 0f;
        var previous = 0;
        for (var i = 0; i < text.Length;)
        {
            i += Decode(text, i, out var rune);
            width += fonts.Advance(strong, size, rune, previous);
            previous = rune;
        }
        return width;
    }

    /// <summary>Reads the character at <paramref name="index"/> and returns how many chars it takes; broken surrogates read as U+FFFD.</summary>
    public static int Decode(ReadOnlySpan<char> text, int index, out int rune)
    {
        var status = Rune.DecodeFromUtf16(text[index..], out var decoded, out var length);
        rune = status == OperationStatus.Done ? decoded.Value : Rune.ReplacementChar.Value;
        return Math.Max(length, 1);
    }

    private static void BreakParagraph(ReadOnlySpan<char> text, int start, int length, IUiFonts fonts, bool strong, int size, float maxWidth, List<UiLine> lines)
    {
        var end = start + length;
        var lineStart = start;
        var pen = 0f;
        var previous = 0;
        // The last place the line may end, and its width there (spaces at the end do not count).
        var breakAt = -1;
        var breakWidth = 0f;
        var inkWidth = 0f;
        for (var i = start; i < end;)
        {
            var next = i + Decode(text, i, out var rune);
            if (i > lineStart && CanBreak(previous, rune))
            {
                breakAt = i;
                breakWidth = inkWidth;
            }
            var advance = fonts.Advance(strong, size, rune, previous);
            if (rune != ' ' && pen + advance > maxWidth && i > lineStart)
            {
                if (breakAt <= lineStart)
                {
                    breakAt = i;
                    breakWidth = inkWidth;
                }
                lines.Add(new UiLine(lineStart, breakAt - lineStart, breakWidth));
                // The character is measured again on the new line.
                i = lineStart = breakAt;
                pen = inkWidth = 0f;
                previous = 0;
                breakAt = -1;
                continue;
            }
            pen += advance;
            if (rune != ' ')
                inkWidth = pen;
            previous = rune;
            i = next;
        }
        lines.Add(new UiLine(lineStart, end - lineStart, inkWidth));
    }

    private static bool CanBreak(int previous, int next)
    {
        if (previous == ' ')
            return next != ' ';
        if (next == ' ' || previous < 0x10000 && NotLast.Contains((char)previous) || next < 0x10000 && NotFirst.Contains((char)next))
            return false;
        return IsWide(previous) || IsWide(next);
    }

    // Chinese, Japanese and Korean characters and full-width punctuation break anywhere.
    private static bool IsWide(int rune) => rune is >= 0x2E80 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE4F or >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x3FFFF;
}
