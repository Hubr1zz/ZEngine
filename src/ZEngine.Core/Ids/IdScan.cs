using System.Text.RegularExpressions;
using ZEngine.Core.Scenes;

namespace ZEngine.Core.Ids;

/// <summary>
/// An <c>[Id("...")]</c>, or a component name <c>[Component("light")]</c> (id <c>component.light</c>) or
/// <c>[Field("range")]</c> (id <c>component.light.range</c>), in C# source. <see cref="SpanEnd"/> is the first ';' or '{'
/// after it (end of the member head).
/// <see cref="Conditional"/>: inside an <c>#if</c> block, which ids must not be (ZE0016).
/// </summary>
public sealed record IdDeclaration(string Id, string Path, int Line, int LiteralStart, int SpanEnd, bool Conditional = false)
{
    public string Location => $"{Path}:{Line}";
}

/// <summary>A textual occurrence of an id.</summary>
public readonly record struct IdOccurrence(string Path, int Line, string LineText)
{
    public override string ToString() => $"{Path}:{Line}: {LineText}";
}

/// <summary>
/// Where an id is written: usually the whole id; for component ids in scene keys and attributes only the last segment
/// (<see cref="LastSegment"/>), e.g. <c>range</c> for <c>component.light.range</c>.
/// </summary>
public readonly record struct IdSpan(int Start, int Length, bool LastSegment = false);

/// <summary>Text scanning shared by the id tools: declarations in C#, whole-id occurrences, replay action names, scene keys.</summary>
public static partial class IdScan
{
    public const string ReplayExtension = ".replay";

    /// <summary>Module of the ids of scene components and their fields.</summary>
    public const string ComponentModule = "component";

    /// <summary>Text files besides C# whose content may reference ids; occurrences anywhere in them count.</summary>
    public static readonly string[] DataExtensions = [".params", ".replay", ".state", WorldFile.Extension];

    public static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static bool IsData(string path) => DataExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>Scene and prefab text: ids are found by their place in the key (<see cref="SceneIds"/>).</summary>
    public static bool IsScene(string path) => path.EndsWith(SceneFile.SceneExtension, StringComparison.OrdinalIgnoreCase) || IsPrefab(path);

    public static bool IsPrefab(string path) => path.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Markdown: mentions are reported to a person, never rewritten or counted as references.</summary>
    public static bool IsDocument(string path) => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>[Id("x")]</c> attributes outside comments and literals, as ZEngine.Analyzers requires them to be written (ZE0013):
    /// name <c>Id</c> or <c>IdAttribute</c>, optionally qualified with <c>ZEngine.</c>, and one plain string literal. Also
    /// <c>[Component("x")]</c> and the <c>[Field("y")]</c>s after it, written as ZE0023 requires.
    /// </summary>
    public static List<IdDeclaration> Declarations(string path, string text, IReadOnlyList<CSharpRegion> regions)
    {
        var declarations = new List<IdDeclaration>();
        var masked = CSharpText.MaskNonCode(text, regions);
        var lines = new LineIndex(text);
        var conditionalLines = ConditionalLines(masked);
        string? component = null;
        foreach (var region in regions)
        {
            if (!CSharpText.IsRegularString(text, region))
                continue;
            var windowStart = Math.Max(0, region.Start - 160);
            var head = masked[windowStart..region.Start];
            var isId = AttributeHead().IsMatch(head);
            var componentHead = ComponentHead().Match(head);
            if (!isId && !componentHead.Success)
                continue;
            var after = region.End;
            while (after < masked.Length && char.IsWhiteSpace(masked[after]))
                after++;
            if (after >= masked.Length || (masked[after] != ')' && (isId || masked[after] != ',')))
                continue;
            var spanEnd = masked.IndexOfAny([';', '{'], after);
            if (spanEnd < 0)
                spanEnd = text.Length;
            var line = lines.LineOf(region.Start);
            var id = CSharpText.RegularStringValue(text, region);
            if (!isId && componentHead.Groups[1].Value == "Field")
                id = $"{component}.{id}";
            else if (!isId)
                id = component = $"{ComponentModule}.{id}";
            declarations.Add(new IdDeclaration(id, path, line, region.Start, spanEnd, conditionalLines.Contains(line)));
        }
        return declarations;
    }

    /// <summary>
    /// Start indices of <paramref name="id"/> in [<paramref name="start"/>, <paramref name="end"/>) as a whole id: no letter,
    /// digit or '_' on either side, and no further segment after it. A dot may come before it, so
    /// <c>input.000001.player.jump</c> contains <c>player.jump</c>; <c>player.jumps</c> and <c>player.jump.high</c> do not.
    /// </summary>
    public static IEnumerable<int> FindTokens(string text, string id, int start, int end)
    {
        var i = start;
        while (i <= end - id.Length)
        {
            var found = text.IndexOf(id, i, end - i, StringComparison.Ordinal);
            if (found < 0)
                yield break;
            var before = found == 0 || !IsWordChar(text[found - 1]);
            if (before && EndsId(text, found + id.Length))
                yield return found;
            i = found + 1;
        }
    }

    /// <summary>Action names of <c>input.&lt;tick&gt;.&lt;action&gt;</c> keys in replay text, with their line numbers.</summary>
    public static IEnumerable<(string Id, int Line)> ReplayActions(string text)
    {
        const string prefix = "input.";
        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var line = rawLine;
            var hash = line.IndexOf('#');
            if (hash >= 0)
                line = line[..hash];
            var equals = line.IndexOf('=');
            if (equals < 0)
                continue;
            var key = line[..equals].Trim();
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var dot = key.IndexOf('.', prefix.Length);
            if (dot > 0)
                yield return (key[(dot + 1)..], lineNumber);
        }
    }

    /// <summary>
    /// The ids in scene text with their places: entity names in keys and values, component and field names in keys, prefab
    /// names. The entity names of a prefab file are its own and are left out (<paramref name="isPrefab"/>).
    /// </summary>
    public static List<(string Id, IdSpan Span)> SceneIds(string text, bool isPrefab)
    {
        var ids = new List<(string, IdSpan)>();
        var lineStart = 0;
        foreach (var line in text.Split('\n'))
        {
            AddSceneIds(line, lineStart, isPrefab, ids);
            lineStart += line.Length + 1;
        }
        return ids;
    }

    private static void AddSceneIds(string line, int lineStart, bool isPrefab, List<(string, IdSpan)> ids)
    {
        if (!ParamFile.TryParseLine(line, 1, out var parsed, out _) || !parsed.Key.StartsWith(SceneNames.EntityPrefix, StringComparison.Ordinal))
            return;
        var keyStart = lineStart + line.IndexOf(parsed.Key, StringComparison.Ordinal);
        var entity = SceneNames.FileEntityOf(parsed.Key);
        if (!isPrefab)
            ids.Add((entity, new IdSpan(keyStart, entity.Length)));
        var valueStart = lineStart + parsed.ValueStart;
        if (parsed.Value.StartsWith(SceneNames.EntityPrefix, StringComparison.Ordinal) && !isPrefab)
            ids.Add((SceneNames.FileEntityOf(parsed.Value), new IdSpan(valueStart, SceneNames.FileEntityOf(parsed.Value).Length)));
        if (parsed.Value.StartsWith(SceneNames.PrefabPrefix, StringComparison.Ordinal))
            ids.Add((parsed.Value, new IdSpan(valueStart, parsed.Value.Length)));
        var segments = parsed.Key.Split('.');
        if (segments.Length < 4 || segments[2] == SceneNames.RemovedKey)
            return;
        var component = $"{ComponentModule}.{segments[^2]}";
        var fieldStart = keyStart + parsed.Key.Length - segments[^1].Length;
        ids.Add((component, new IdSpan(fieldStart - 1 - segments[^2].Length, segments[^2].Length, true)));
        ids.Add(($"{component}.{segments[^1]}", new IdSpan(fieldStart, segments[^1].Length, true)));
    }

    // 1-based lines inside #if ... #endif. Directives are read from the masked text, so a '#' line inside a literal is not one.
    private static HashSet<int> ConditionalLines(string masked)
    {
        var inside = new HashSet<int>();
        var depth = 0;
        var lineNumber = 0;
        foreach (var line in masked.Split('\n'))
        {
            lineNumber++;
            var directive = Directive().Match(line);
            if (directive.Success && directive.Groups[1].Value == "if")
                depth++;
            else if (directive.Success && depth > 0)
                depth--;
            else if (depth > 0)
                inside.Add(lineNumber);
        }
        return inside;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    // End of text, or a character that neither continues the last segment nor starts another one (".x").
    private static bool EndsId(string text, int index)
    {
        if (index >= text.Length)
            return true;
        if (IsWordChar(text[index]))
            return false;
        return text[index] != '.' || index + 1 >= text.Length || !IsWordChar(text[index + 1]);
    }

    // '[' or ',' then an optional target ("field:"), the attribute name and '(' right before the literal.
    [GeneratedRegex(@"[\[,]\s*(?:[A-Za-z_]\w*\s*:\s*)?(?:global::)?(?:ZEngine\s*\.\s*)?Id(?:Attribute)?\s*\(\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeHead();

    [GeneratedRegex(@"\[\s*(Component|Field)\s*\(\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentHead();

    [GeneratedRegex(@"^\s*#\s*(if|endif)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Directive();
}

/// <summary>Maps character offsets to 1-based line numbers.</summary>
public sealed class LineIndex
{
    private readonly List<int> _starts = [0];
    private readonly string _text;

    public LineIndex(string text)
    {
        _text = text;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                _starts.Add(i + 1);
        }
    }

    public int LineOf(int offset)
    {
        var index = _starts.BinarySearch(offset);
        return index >= 0 ? index + 1 : ~index;
    }

    /// <summary>The line containing <paramref name="offset"/>, trimmed.</summary>
    public string LineText(int offset)
    {
        var start = _starts[LineOf(offset) - 1];
        var end = _text.IndexOf('\n', start);
        if (end < 0)
            end = _text.Length;
        return _text[start..end].Trim();
    }
}
