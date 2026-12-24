using System.Globalization;
using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>
/// Text form of component field values, called by the generated component code. Numbers are invariant and finite, floats
/// are written in the shortest form that reads back to the same bits, vectors are separated by spaces, bool is 0 or 1, an
/// empty string is <c>none</c>.
/// </summary>
public static class FieldText
{
    public static string Format(bool value) => value ? "1" : "0";

    public static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Format(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Format(float value) => ParamWriter.FormatFloat(value);

    public static string Format(Vector2 value) => $"{Format(value.X)} {Format(value.Y)}";

    public static string Format(Vector3 value) => $"{Format(value.X)} {Format(value.Y)} {Format(value.Z)}";

    public static string Format(Vector4 value) => $"{Format(value.X)} {Format(value.Y)} {Format(value.Z)} {Format(value.W)}";

    /// <summary>The 16 values in row order, for content hashes (<see cref="Matrix4x4.ToString"/> follows the culture).</summary>
    public static string Format(in Matrix4x4 value) => $"{Format(new Vector4(value.M11, value.M12, value.M13, value.M14))} {Format(new Vector4(value.M21, value.M22, value.M23, value.M24))} {Format(new Vector4(value.M31, value.M32, value.M33, value.M34))} {Format(new Vector4(value.M41, value.M42, value.M43, value.M44))}";

    public static string Format(string? value) => string.IsNullOrEmpty(value) ? EntityRef.None : value;

    public static string Format(EntityRef value) => value.ToString();

    public static bool TryParse(string text, out bool value)
    {
        value = text == "1";
        return value || text == "0";
    }

    public static bool TryParse(string text, out int value) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    public static bool TryParse(string text, out ulong value) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    public static bool TryParse(string text, out float value) => TryParseFloat(text, out value);

    public static bool TryParse(string text, out Vector2 value)
    {
        Span<float> parts = stackalloc float[2];
        var valid = TryParseFloats(text, parts);
        value = new Vector2(parts);
        return valid;
    }

    public static bool TryParse(string text, out Vector3 value)
    {
        Span<float> parts = stackalloc float[3];
        var valid = TryParseFloats(text, parts);
        value = new Vector3(parts);
        return valid;
    }

    public static bool TryParse(string text, out Vector4 value)
    {
        Span<float> parts = stackalloc float[4];
        var valid = TryParseFloats(text, parts);
        value = new Vector4(parts);
        return valid;
    }

    public static bool TryParse(string text, out string value)
    {
        value = text == EntityRef.None ? "" : text;
        return true;
    }

    public static bool TryParse(string text, out EntityRef value)
    {
        value = default;
        if (text == EntityRef.None)
            return true;
        value = new EntityRef(text);
        return SceneNames.IsEntityId(text);
    }

    private static bool TryParseFloats(string text, Span<float> values)
    {
        var count = 0;
        foreach (var range in text.AsSpan().Split(' '))
        {
            var part = text.AsSpan(range);
            if (part.IsEmpty)
                continue;
            if (count == values.Length || !TryParseFloat(part, out values[count]))
                return false;
            count++;
        }
        return count == values.Length;
    }

    private static bool TryParseFloat(ReadOnlySpan<char> text, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
