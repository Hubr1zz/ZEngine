using System.Globalization;
using System.Numerics;

namespace ZEngine.Core;

/// <summary>One parsed line. For blank or comment-only lines Key is "".</summary>
internal readonly record struct ParamLine(string Key, string Value, bool Tuned, int ValueStart, int TailStart);

/// <summary>
/// Plain-text parameter file: one <c>key = value</c> per line, <c>#</c> starts a comment.
/// A value is a number (<c>4</c>), a triple (<c>1 0.5 0.2</c>) or a string (anything else).
/// A value may be followed by the <see cref="TunedMarker"/> token, meaning a human tuned or confirmed it.
/// </summary>
public sealed class ParamFile
{
    /// <summary>Token after a value marking it as tuned by a human; it is data, not a comment.</summary>
    public const string TunedMarker = "@tuned";

    private readonly Dictionary<string, string> _values;
    private readonly HashSet<string> _tuned;
    private readonly Dictionary<string, int> _lines;

    internal ParamFile(Dictionary<string, string> values, HashSet<string> tuned, Dictionary<string, int>? lines = null)
    {
        _values = values;
        _tuned = tuned;
        _lines = lines ?? [];
    }

    public static ParamFile Empty { get; } = new(new Dictionary<string, string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

    public IReadOnlyCollection<string> Keys => _values.Keys;

    /// <summary>Keys whose value carries the <see cref="TunedMarker"/>.</summary>
    public IReadOnlyCollection<string> TunedKeys => _tuned;

    /// <summary>True when the value of <paramref name="key"/> carries the <see cref="TunedMarker"/>.</summary>
    public bool IsTuned(string key) => _tuned.Contains(key);

    /// <summary>1-based line of <paramref name="key"/> in the parsed text, for error messages; 0 when unknown.</summary>
    public int LineOf(string key) => _lines.GetValueOrDefault(key);

    /// <summary>Loads and parses a file; throws <see cref="FormatException"/> on the first malformed line.</summary>
    public static ParamFile Load(string path)
    {
        if (!TryParse(File.ReadAllText(path), out var file, out var error))
            throw new FormatException($"{path}: {error}");
        return file;
    }

    /// <summary>Parses text. On failure <paramref name="error"/> names the line and the problem.</summary>
    public static bool TryParse(string text, out ParamFile file, out string error)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var tuned = new HashSet<string>(StringComparer.Ordinal);
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        file = Empty;
        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            if (!TryParseLine(rawLine, lineNumber, out var line, out error))
                return false;
            if (line.Key.Length == 0)
                continue;
            if (!values.TryAdd(line.Key, line.Value))
            {
                error = $"line {lineNumber}: duplicate key '{line.Key}'";
                return false;
            }
            lines.Add(line.Key, lineNumber);
            if (line.Tuned)
                tuned.Add(line.Key);
        }
        file = new ParamFile(values, tuned, lines);
        error = "";
        return true;
    }

    /// <summary>
    /// Parses one line (without <c>\n</c>, a trailing <c>\r</c> is allowed). Duplicate keys are not checked here.
    /// </summary>
    internal static bool TryParseLine(string rawLine, int lineNumber, out ParamLine line, out string error)
    {
        line = default;
        error = "";
        var end = rawLine.IndexOf('#');
        if (end < 0)
            end = rawLine.Length;
        var start = 0;
        while (start < end && char.IsWhiteSpace(rawLine[start]))
            start++;
        while (end > start && char.IsWhiteSpace(rawLine[end - 1]))
            end--;
        if (start == end)
        {
            line = new ParamLine("", "", false, 0, 0);
            return true;
        }
        var equals = rawLine.IndexOf('=', start, end - start);
        if (equals < 0)
        {
            error = $"line {lineNumber}: expected 'key = value'";
            return false;
        }
        var key = rawLine[start..equals].Trim();
        if (key.Length == 0 || key.Any(char.IsWhiteSpace))
        {
            error = $"line {lineNumber}: invalid key '{key}'";
            return false;
        }
        var valueStart = equals + 1;
        while (valueStart < end && char.IsWhiteSpace(rawLine[valueStart]))
            valueStart++;
        if (valueStart == end)
        {
            error = $"line {lineNumber}: missing value for '{key}'";
            return false;
        }
        var value = rawLine[valueStart..end];
        var tuned = false;
        if (value.EndsWith(TunedMarker, StringComparison.Ordinal))
        {
            if (value.Length == TunedMarker.Length)
            {
                error = $"line {lineNumber}: missing value for '{key}'";
                return false;
            }
            if (char.IsWhiteSpace(value[value.Length - TunedMarker.Length - 1]))
            {
                tuned = true;
                value = value[..^TunedMarker.Length].TrimEnd();
            }
        }
        line = new ParamLine(key, value, tuned, valueStart, end);
        return true;
    }

    public bool TryGetString(string key, out string value) => _values.TryGetValue(key, out value!);

    public bool TryGetFloat(string key, out float value)
    {
        value = 0f;
        if (!_values.TryGetValue(key, out var raw))
            return false;
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public bool TryGetVec3(string key, out Vector3 value)
    {
        value = default;
        if (!_values.TryGetValue(key, out var raw))
            return false;
        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
            return false;
        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;
        if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
            return false;
        value = new Vector3(x, y, z);
        return true;
    }

    public float GetFloat(string key, float fallback) => TryGetFloat(key, out var value) ? value : fallback;

    public Vector3 GetVec3(string key, Vector3 fallback) => TryGetVec3(key, out var value) ? value : fallback;
}
