using System.Globalization;
using System.Numerics;

namespace ZEngine.Core;

/// <summary>
/// Named design values (colors, spacing, font sizes, radii, times) shared by the editor UI and the game UI. The engine's
/// set is <c>src/ZEngine.Core/Theme/editor.theme</c>, compiled into this assembly so that published games have it too.
/// A key starting with <c>color.</c> is a color (<c>rrggbb</c>), every other key a number in points or seconds.
/// </summary>
public sealed class DesignTokens
{
    private const string Resource = "ZEngine.Core.Theme.editor.theme";
    private const string ColorPrefix = "color.";

    private readonly Dictionary<string, Vector4> _colors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _numbers = new(StringComparer.Ordinal);

    /// <summary>The text of the engine's tokens as compiled in.</summary>
    public static string DefaultText { get; } = ReadDefault();

    public IReadOnlyDictionary<string, Vector4> Colors => _colors;

    public IReadOnlyDictionary<string, float> Numbers => _numbers;

    public static bool IsColor(string key) => key.StartsWith(ColorPrefix, StringComparison.Ordinal);

    /// <summary>The engine's tokens; callers add their own with <see cref="TrySet"/>.</summary>
    public static DesignTokens CreateDefault()
    {
        var tokens = new DesignTokens();
        if (!tokens.TryAdd(DefaultText, out var error))
            throw new FormatException($"{Resource}: {error}");
        return tokens;
    }

    /// <summary>Adds every key of a theme text, replacing equal keys; on failure <paramref name="error"/> names the line.</summary>
    public bool TryAdd(string text, out string error)
    {
        if (!ParamFile.TryParse(text, out var file, out error))
            return false;
        foreach (var key in file.Keys)
        {
            file.TryGetString(key, out var value);
            if (TrySet(key, value, out var problem))
                continue;
            error = $"line {file.LineOf(key)}: {problem}";
            return false;
        }
        return true;
    }

    /// <summary>Sets one token from its text.</summary>
    public bool TrySet(string key, string value, out string error)
    {
        error = "";
        if (IsColor(key))
        {
            if (TryParseColor(value, out var color))
            {
                _colors[key] = color;
                return true;
            }
            error = $"{key}: expected rrggbb, got '{value}'";
            return false;
        }
        if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number >= 0f && float.IsFinite(number))
        {
            _numbers[key] = number;
            return true;
        }
        error = $"{key}: expected a number of at least 0, got '{value}'";
        return false;
    }

    /// <summary>Parses <c>rrggbb</c> (sRGB, opaque).</summary>
    public static bool TryParseColor(ReadOnlySpan<char> text, out Vector4 color)
    {
        color = Vector4.One;
        if (text.Length != 6 || !uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            return false;
        color = new Vector4((rgb >> 16 & 255) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f, 1f);
        return true;
    }

    private static string ReadDefault()
    {
        using var stream = typeof(DesignTokens).Assembly.GetManifestResourceStream(Resource) ?? throw new FileNotFoundException($"embedded theme '{Resource}' not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
