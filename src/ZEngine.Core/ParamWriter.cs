using System.Buffers;
using System.Globalization;
using System.Text;

namespace ZEngine.Core;

/// <summary>
/// Writes text in the <see cref="ParamFile"/> format: one <c>key = value</c> per line, keys in ordinal order, LF line
/// endings, no comments. The same entries always give byte-identical text, so the output can be diffed and hashed.
/// Floats are written in their shortest round-trip form, so reading a value back gives the same bits.
/// </summary>
public sealed class ParamWriter
{
    private static readonly SearchValues<char> _notInValues = SearchValues.Create("#\n\r");

    // Kept in the order they were set and sorted once the text is asked for: a state has thousands of keys, and a
    // sorted tree spent more time comparing them on every Set than everything else did together.
    private readonly List<KeyValuePair<string, string>> _values = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private bool _sorted = true;

    public int Count => _values.Count;

    public void Set(string key, string value)
    {
        if (!IsValidKey(key))
            throw new ArgumentException($"invalid key '{key}'", nameof(key));
        if (!IsValidValue(value))
            throw new ArgumentException($"invalid value '{value}' for key '{key}'", nameof(value));
        if (!_keys.Add(key))
            throw new ArgumentException($"duplicate key '{key}'", nameof(key));
        if (_values.Count > 0 && string.CompareOrdinal(_values[^1].Key, key) > 0)
            _sorted = false;
        _values.Add(new KeyValuePair<string, string>(key, value));
    }

    public void Set(string key, long value) => Set(key, value.ToString(CultureInfo.InvariantCulture));

    public void Set(string key, ulong value) => Set(key, value.ToString(CultureInfo.InvariantCulture));

    public void Set(string key, float value) => Set(key, FormatFloat(value));

    /// <summary>Writes <paramref name="value"/> as <c>0x</c> plus 16 upper-case hex digits (bit patterns, hashes).</summary>
    public void SetHex(string key, ulong value) => Set(key, FormatHex(value));

    public static string FormatFloat(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string FormatHex(ulong value) => "0x" + value.ToString("X16", CultureInfo.InvariantCulture);

    /// <summary>A key is non-empty and contains no whitespace, <c>=</c> or <c>#</c>.</summary>
    public static bool IsValidKey(string key)
    {
        foreach (var c in key)
        {
            if (char.IsWhiteSpace(c) || c is '=' or '#')
                return false;
        }
        return key.Length > 0;
    }

    /// <summary>Appends every entry in key order; <paramref name="prefix"/> is put in front of each key.</summary>
    public void AppendTo(StringBuilder builder, string prefix = "")
    {
        if (!_sorted)
            _values.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        _sorted = true;
        foreach (var (key, value) in _values)
            builder.Append(prefix).Append(key).Append(" = ").Append(value).Append('\n');
    }

    public override string ToString()
    {
        var length = 0;
        foreach (var (key, value) in _values)
            length += key.Length + value.Length + 4;
        var builder = new StringBuilder(length);
        AppendTo(builder);
        return builder.ToString();
    }

    // ParamFile trims values and cuts them at '#', so such values would not read back unchanged.
    private static bool IsValidValue(string value) => value.Length > 0 && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1]) && !value.AsSpan().ContainsAny(_notInValues);
}
