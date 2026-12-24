using System.Globalization;

namespace ZEngine.Tools;

/// <summary>
/// Drag speed and written precision of a numeric parameter, derived from its value in the file (the type is not known
/// from the text: <c>light.exposure = 1</c> is a float, <c>shadow.size = 2048</c> an int). Dragging moves about 1 % of
/// the magnitude per pixel and rounds to the matching decimals, so large values stay whole and small ones keep detail.
/// Written values drop trailing zeros (<c>1.50</c> → <c>1.5</c>, <c>2048.0</c> → <c>2048</c>).
/// </summary>
internal static class ParamValueFormat
{
    private const float MinSpeed = 0.001f;
    private const int MaxDecimals = 6;

    /// <summary>Drag speed per pixel for the value text (number or triple): 1 % of the largest magnitude, at least 0.001.</summary>
    public static float Speed(string text) => MathF.Max(MaxMagnitude(text) * 0.01f, MinSpeed);

    /// <summary>Decimals shown and written: enough for the drag speed, at least as many as the text has, at most 6.</summary>
    public static int Decimals(string text)
    {
        var fromSpeed = (int)MathF.Ceiling(-MathF.Log10(Speed(text)));
        var fromText = 0;
        foreach (var part in Parts(text))
        {
            var dot = part.IndexOf('.');
            if (dot < 0 || part.Contains('e', StringComparison.OrdinalIgnoreCase))
                continue;
            fromText = Math.Max(fromText, part.Length - dot - 1);
        }
        return Math.Clamp(Math.Max(fromSpeed, fromText), 0, MaxDecimals);
    }

    /// <summary>Invariant text with <paramref name="decimals"/> decimals and trailing zeros removed.</summary>
    public static string Format(float value, int decimals)
    {
        var text = value.ToString("F" + decimals, CultureInfo.InvariantCulture);
        if (text.Contains('.'))
            text = text.TrimEnd('0').TrimEnd('.');
        if (text == "-0")
            return "0";
        return text;
    }

    private static float MaxMagnitude(string text)
    {
        var max = 0f;
        foreach (var part in Parts(text))
        {
            if (float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value))
                max = MathF.Max(max, MathF.Abs(value));
        }
        return max;
    }

    private static string[] Parts(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
