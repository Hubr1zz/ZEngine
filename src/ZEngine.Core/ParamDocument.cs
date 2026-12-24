namespace ZEngine.Core;

/// <summary>One key of a <see cref="ParamDocument"/>; Line is 1-based.</summary>
public readonly record struct ParamEntry(string Key, string Value, bool Tuned, int Line);

/// <summary>
/// Line-preserving, editable view of a parameter file text.
/// <see cref="Set"/>, <see cref="Add"/> and <see cref="Remove"/> touch only the line of one key, so comments, blank lines and
/// line endings survive.
/// </summary>
public sealed class ParamDocument
{
    private readonly List<string> _lines;
    private readonly List<ParamEntry> _entries;
    private readonly Dictionary<string, int> _entryIndex;

    private ParamDocument(List<string> lines, List<ParamEntry> entries, Dictionary<string, int> entryIndex)
    {
        _lines = lines;
        _entries = entries;
        _entryIndex = entryIndex;
    }

    /// <summary>Entries in file order.</summary>
    public IReadOnlyList<ParamEntry> Entries => _entries;

    /// <summary>The full text, identical to the parsed input until a line is changed.</summary>
    public string Text => string.Join('\n', _lines);

    /// <summary>Parses text with the same rules and errors as <see cref="ParamFile.TryParse"/>.</summary>
    public static bool TryParse(string text, out ParamDocument document, out string error)
    {
        var lines = new List<string>(text.Split('\n'));
        var entries = new List<ParamEntry>();
        var entryIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        document = new ParamDocument(lines, entries, entryIndex);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!ParamFile.TryParseLine(lines[i], i + 1, out var line, out error))
                return false;
            if (line.Key.Length == 0)
                continue;
            if (!entryIndex.TryAdd(line.Key, entries.Count))
            {
                error = $"line {i + 1}: duplicate key '{line.Key}'";
                return false;
            }
            entries.Add(new ParamEntry(line.Key, line.Value, line.Tuned, i + 1));
        }
        error = "";
        return true;
    }

    /// <summary>Parses text; throws <see cref="FormatException"/> on the first malformed line.</summary>
    public static ParamDocument Parse(string text)
    {
        if (!TryParse(text, out var document, out var error))
            throw new FormatException(error);
        return document;
    }

    /// <summary>
    /// True when <paramref name="value"/> can be written: non-empty, no leading or trailing whitespace,
    /// no <c>#</c>, CR or LF, and not itself ending in a tuned marker.
    /// </summary>
    public static bool IsValidValue(string value)
    {
        if (value.Length == 0)
            return false;
        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
            return false;
        if (value.AsSpan().IndexOfAny('#', '\r', '\n') >= 0)
            return false;
        return !IsMarkerSuffix(value);
    }

    /// <summary>Looks up the entry of <paramref name="key"/>.</summary>
    public bool TryGet(string key, out ParamEntry entry)
    {
        entry = default;
        if (!_entryIndex.TryGetValue(key, out var index))
            return false;
        entry = _entries[index];
        return true;
    }

    /// <summary>
    /// Rewrites only the line of <paramref name="key"/>, keeping its prefix, comment, indentation and line ending.
    /// Does nothing when value and tag are unchanged.
    /// </summary>
    public void Set(string key, string value, bool tuned)
    {
        if (!_entryIndex.TryGetValue(key, out var index))
            throw new KeyNotFoundException($"key '{key}' not found");
        if (!IsValidValue(value))
            throw new ArgumentException($"invalid value '{value}' for '{key}'", nameof(value));
        var entry = _entries[index];
        if (entry.Tuned == tuned && string.Equals(entry.Value, value, StringComparison.Ordinal))
            return;
        var rawLine = _lines[entry.Line - 1];
        ParamFile.TryParseLine(rawLine, entry.Line, out var parsed, out _);
        var marker = tuned ? " " + ParamFile.TunedMarker : "";
        var rewritten = rawLine[..parsed.ValueStart] + value + marker + rawLine[parsed.TailStart..];
        ParamFile.TryParseLine(rewritten, entry.Line, out var reparsed, out _);
        _lines[entry.Line - 1] = rewritten;
        _entries[index] = new ParamEntry(key, reparsed.Value, reparsed.Tuned, entry.Line);
    }

    /// <summary>Writes a new key on a line of its own: after the last one of the same group (<c>fog.</c>), else at the end.</summary>
    public void Add(string key, string value, bool tuned)
    {
        if (_entryIndex.ContainsKey(key))
            throw new ArgumentException($"key '{key}' exists", nameof(key));
        if (!IsValidValue(value))
            throw new ArgumentException($"invalid value '{value}' for '{key}'", nameof(value));
        var line = $"{key} = {value}{(tuned ? " " + ParamFile.TunedMarker : "")}";
        if (!ParamFile.TryParseLine(line, 1, out var parsed, out var error) || parsed.Key != key)
            throw new ArgumentException($"invalid key '{key}': {error}", nameof(key));
        var group = key[..(key.IndexOf('.') + 1)];
        var after = -1;
        foreach (var entry in _entries)
        {
            if (group.Length > 0 && entry.Key.StartsWith(group, StringComparison.Ordinal))
                after = Math.Max(after, entry.Line);
        }
        if (after < 0)
        {
            // The last line has no end; an empty one means that the text ends with a line break.
            after = _lines.Count;
            if (_lines[^1].Length == 0)
                after--;
        }
        var hasReturn = _lines.Count > 1 && _lines[0].EndsWith('\r');
        if (after == _lines.Count && hasReturn)
            _lines[^1] += '\r';
        else if (hasReturn)
            line += '\r';
        _lines.Insert(after, line);
        Index();
    }

    /// <summary>Deletes the line of <paramref name="key"/> with its comment; false when there is none.</summary>
    public bool Remove(string key)
    {
        if (!_entryIndex.TryGetValue(key, out var index))
            return false;
        _lines.RemoveAt(_entries[index].Line - 1);
        if (_lines.Count == 0)
            _lines.Add("");
        Index();
        return true;
    }

    private void Index()
    {
        _entries.Clear();
        _entryIndex.Clear();
        for (var i = 0; i < _lines.Count; i++)
        {
            ParamFile.TryParseLine(_lines[i], i + 1, out var line, out _);
            if (line.Key.Length == 0)
                continue;
            _entryIndex.Add(line.Key, _entries.Count);
            _entries.Add(new ParamEntry(line.Key, line.Value, line.Tuned, i + 1));
        }
    }

    /// <summary>Builds a <see cref="ParamFile"/> from the values and tuned keys currently in the document.</summary>
    public ParamFile ToParamFile()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var tuned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            values[entry.Key] = entry.Value;
            if (entry.Tuned)
                tuned.Add(entry.Key);
        }
        return new ParamFile(values, tuned);
    }

    public override string ToString() => Text;

    private static bool IsMarkerSuffix(string value)
    {
        if (!value.EndsWith(ParamFile.TunedMarker, StringComparison.Ordinal))
            return false;
        if (value.Length == ParamFile.TunedMarker.Length)
            return true;
        return char.IsWhiteSpace(value[value.Length - ParamFile.TunedMarker.Length - 1]);
    }
}
