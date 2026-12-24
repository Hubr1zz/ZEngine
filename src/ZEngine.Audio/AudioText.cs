using System.Globalization;
using ZEngine.Core;

namespace ZEngine.Audio;

/// <summary>
/// Strict typed reads of one audio text file (<c>key = value</c>). Every error is a <see cref="FormatException"/> of the
/// form <c>file:line: problem</c>; a missing key names the file only. <see cref="EnsureAllRead"/> rejects keys nobody read.
/// </summary>
internal sealed class AudioText
{
    private readonly ParamDocument _document;
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    public AudioText(string path, string text)
    {
        Path = path;
        if (ParamDocument.TryParse(text, out _document, out var error))
            return;
        // ParamDocument reports "line N: problem".
        throw new FormatException($"{path}:{error["line ".Length..]}");
    }

    public string Path { get; }

    public IEnumerable<string> Keys => _document.Entries.Select(entry => entry.Key);

    public string GetString(string key)
    {
        if (!_document.TryGet(key, out var entry))
            throw new FormatException($"{Path}: missing key '{key}'");
        _read.Add(key);
        return entry.Value;
    }

    public float GetFloat(string key, float min, float max)
    {
        if (!float.TryParse(GetString(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !(value >= min && value <= max))
            throw Error(key, string.Create(CultureInfo.InvariantCulture, $"must be a number from {min} to {max}"));
        return value;
    }

    public int GetInt(string key, int min, int max)
    {
        if (!int.TryParse(GetString(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw Error(key, $"must be a whole number from {min} to {max}");
        return value;
    }

    public bool GetFlag(string key) => GetInt(key, 0, 1) == 1;

    /// <summary>One of <paramref name="names"/>; returns its index.</summary>
    public int GetName(string key, ReadOnlySpan<string> names)
    {
        var index = names.IndexOf(GetString(key));
        if (index < 0)
            throw Error(key, $"must be one of: {string.Join(", ", names.ToArray())}");
        return index;
    }

    public void EnsureAllRead()
    {
        foreach (var key in Keys)
        {
            if (!_read.Contains(key))
                throw Error(key, "is not a known key here");
        }
    }

    /// <summary>An error at the line of <paramref name="key"/> (which must exist).</summary>
    public FormatException Error(string key, string problem)
    {
        _document.TryGet(key, out var entry);
        return new FormatException($"{Path}:{entry.Line}: '{key}' {problem}");
    }
}
