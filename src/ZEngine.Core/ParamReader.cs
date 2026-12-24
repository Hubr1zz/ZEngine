using System.Globalization;

namespace ZEngine.Core;

/// <summary>
/// Strict typed reads from the keys of a <see cref="ParamFile"/> that start with a prefix. Missing or malformed values
/// throw <see cref="FormatException"/> naming the full key; <see cref="EnsureAllRead"/> rejects keys nobody read, so a
/// typo or a field from another format version cannot be silently ignored.
/// </summary>
public sealed class ParamReader
{
    private readonly ParamFile _file;
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    public ParamReader(ParamFile file, string prefix = "")
    {
        _file = file;
        Prefix = prefix;
    }

    public string Prefix { get; }

    /// <summary>Keys under the prefix, with the prefix removed, in ordinal order.</summary>
    public IEnumerable<string> Keys => _file.Keys.Where(key => key.StartsWith(Prefix, StringComparison.Ordinal)).Select(key => key[Prefix.Length..]).Order(StringComparer.Ordinal);

    public bool Has(string key) => _file.TryGetString(Prefix + key, out _);

    public string GetString(string key)
    {
        var fullKey = Prefix + key;
        if (!_file.TryGetString(fullKey, out var value))
            throw new FormatException($"missing key '{fullKey}'");
        _read.Add(fullKey);
        return value;
    }

    public long GetInt64(string key)
    {
        if (!long.TryParse(GetString(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw Malformed(key, "an integer");
        return value;
    }

    public int GetInt32(string key)
    {
        if (!int.TryParse(GetString(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw Malformed(key, "a 32-bit integer");
        return value;
    }

    public short GetInt16(string key)
    {
        if (!short.TryParse(GetString(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw Malformed(key, "a 16-bit integer");
        return value;
    }

    /// <summary>Decimal, or <c>0x</c> followed by hex digits.</summary>
    public ulong GetUInt64(string key)
    {
        var raw = GetString(key);
        if (raw.StartsWith("0x", StringComparison.Ordinal) && ulong.TryParse(raw.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
            return hex;
        if (ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return value;
        throw Malformed(key, "an unsigned integer (decimal or 0x hex)");
    }

    public float GetFloat(string key)
    {
        if (!float.TryParse(GetString(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            throw Malformed(key, "a number");
        return value;
    }

    /// <summary>Throws if a key under the prefix was never read.</summary>
    public void EnsureAllRead()
    {
        foreach (var key in Keys)
        {
            if (!_read.Contains(Prefix + key))
                throw new FormatException($"unknown key '{Prefix + key}'");
        }
    }

    private FormatException Malformed(string key, string expected) => new($"key '{Prefix + key}' must be {expected}");
}
