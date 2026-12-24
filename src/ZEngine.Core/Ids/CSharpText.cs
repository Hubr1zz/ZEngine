namespace ZEngine.Core.Ids;

public enum CSharpRegionKind
{
    Comment,

    /// <summary>A string or char literal, including its prefix and quotes (an interpolated string includes its holes).</summary>
    Literal,
}

public readonly record struct CSharpRegion(int Start, int End, CSharpRegionKind Kind)
{
    public int Length => End - Start;
}

/// <summary>
/// Minimal C# lexer for the id tools: finds comments and string/char literals (regular, verbatim, interpolated, raw), so
/// text in them is told apart from code. Preprocessor directives are not evaluated: text in an inactive <c>#if</c> branch
/// counts as code.
/// </summary>
public static class CSharpText
{
    /// <summary>Comments and literals in source order; everything between them is code.</summary>
    public static List<CSharpRegion> Regions(string text)
    {
        var regions = new List<CSharpRegion>();
        var i = 0;
        while (i < text.Length)
        {
            var end = SkipCommentOrLiteral(text, i, out var kind);
            if (end == i)
            {
                i++;
                continue;
            }
            regions.Add(new CSharpRegion(i, end, kind));
            i = end;
        }
        return regions;
    }

    /// <summary>A copy of <paramref name="text"/> with every comment and literal replaced by spaces (newlines kept), same length.</summary>
    public static string MaskNonCode(string text, IReadOnlyList<CSharpRegion> regions)
    {
        var chars = text.ToCharArray();
        foreach (var region in regions)
        {
            for (var i = region.Start; i < region.End; i++)
            {
                if (chars[i] is not '\n' and not '\r')
                    chars[i] = ' ';
            }
        }
        return new string(chars);
    }

    /// <summary>True for a plain <c>"..."</c> literal (not verbatim, interpolated or raw).</summary>
    public static bool IsRegularString(string text, CSharpRegion region)
    {
        if (region.Kind != CSharpRegionKind.Literal || region.Length < 2 || text[region.Start] != '"')
            return false;
        return region.Length == 2 || text[region.Start + 1] != '"';
    }

    /// <summary>Value of a regular string literal with the simple escapes resolved.</summary>
    public static string RegularStringValue(string text, CSharpRegion region)
    {
        var raw = text.AsSpan(region.Start + 1, region.Length - 2);
        if (raw.IndexOf('\\') < 0)
            return raw.ToString();
        var builder = new System.Text.StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
                i++;
            builder.Append(raw[i]);
        }
        return builder.ToString();
    }

    // Returns the end of the comment or literal starting at start, or start if none starts there.
    private static int SkipCommentOrLiteral(string text, int start, out CSharpRegionKind kind)
    {
        kind = CSharpRegionKind.Comment;
        var c = text[start];
        var next = At(text, start + 1);
        if (c == '/' && next == '/')
            return LineEnd(text, start);
        if (c == '/' && next == '*')
        {
            var close = text.IndexOf("*/", start + 2, StringComparison.Ordinal);
            return close < 0 ? text.Length : close + 2;
        }
        kind = CSharpRegionKind.Literal;
        if (c == '\'')
            return SkipChar(text, start);
        return SkipString(text, start);
    }

    private static int SkipChar(string text, int start)
    {
        var i = start + 1;
        while (i < text.Length && text[i] is not '\'' and not '\n')
            i += text[i] == '\\' ? 2 : 1;
        return Math.Min(i + 1, text.Length);
    }

    // Prefixes: $* @? or @ $*, then the quotes. Returns start when no string starts here.
    private static int SkipString(string text, int start)
    {
        var i = start;
        var dollars = 0;
        var verbatim = false;
        if (At(text, i) == '@')
        {
            verbatim = true;
            i++;
        }
        while (At(text, i) == '$')
        {
            dollars++;
            i++;
        }
        if (!verbatim && At(text, i) == '@')
        {
            verbatim = true;
            i++;
        }
        if (At(text, i) != '"')
            return start;
        var quotes = CountRun(text, i, '"');
        if (!verbatim && quotes >= 3)
            return SkipRaw(text, i, quotes);
        i++;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                if (verbatim && At(text, i + 1) == '"')
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            if (c == '\\' && !verbatim)
            {
                i += 2;
                continue;
            }
            if (c == '\n' && !verbatim)
                return i;
            if (c == '{' && dollars > 0)
            {
                if (At(text, i + 1) == '{')
                {
                    i += 2;
                    continue;
                }
                i = SkipHole(text, i + 1);
                continue;
            }
            i++;
        }
        return text.Length;
    }

    // Raw string: opened by n >= 3 quotes, closed by the next run of n quotes. Holes are not lexed.
    private static int SkipRaw(string text, int openQuote, int quotes)
    {
        var i = openQuote + quotes;
        while (i < text.Length)
        {
            if (text[i] != '"')
            {
                i++;
                continue;
            }
            var run = CountRun(text, i, '"');
            if (run >= quotes)
                return i + run;
            i += run;
        }
        return text.Length;
    }

    // Interpolation hole: code up to the matching '}', skipping nested comments and literals.
    private static int SkipHole(string text, int start)
    {
        var depth = 1;
        var i = start;
        while (i < text.Length)
        {
            var end = SkipCommentOrLiteral(text, i, out _);
            if (end != i)
            {
                i = end;
                continue;
            }
            if (text[i] == '{')
                depth++;
            if (text[i] == '}' && --depth == 0)
                return i + 1;
            i++;
        }
        return text.Length;
    }

    private static int LineEnd(string text, int start)
    {
        var newline = text.IndexOf('\n', start);
        return newline < 0 ? text.Length : newline;
    }

    private static int CountRun(string text, int start, char c)
    {
        var i = start;
        while (i < text.Length && text[i] == c)
            i++;
        return i - start;
    }

    private static char At(string text, int index) => index < text.Length ? text[index] : '\0';
}
