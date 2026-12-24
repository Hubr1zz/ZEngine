using System.Globalization;
using System.Numerics;

namespace ZEngine.Core;

/// <summary>
/// OKLab (Björn Ottosson, 2020) conversions for linear sRGB, plus sRGB transfer and <c>RRGGBB</c> hex helpers.
/// Mirrored by the WGSL functions of the same names in Shaders/lighting.wgsl; keep both in step.
/// Vectors are (L, a, b) for OKLab and (r, g, b) for colors.
/// </summary>
public static class OkLab
{
    /// <summary>Bisection steps of <see cref="GamutClip"/> (the shader uses the same count).</summary>
    public const int GamutClipSteps = 8;

    public static Vector3 FromLinearSrgb(Vector3 c)
    {
        var l = 0.4122214708f * c.X + 0.5363325363f * c.Y + 0.0514459929f * c.Z;
        var m = 0.2119034982f * c.X + 0.6806995451f * c.Y + 0.1073969566f * c.Z;
        var s = 0.0883024619f * c.X + 0.2817188376f * c.Y + 0.6299787005f * c.Z;
        l = MathF.Cbrt(l);
        m = MathF.Cbrt(m);
        s = MathF.Cbrt(s);
        return new Vector3(
            0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
            1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
            0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);
    }

    public static Vector3 ToLinearSrgb(Vector3 lab)
    {
        var l = lab.X + 0.3963377774f * lab.Y + 0.2158037573f * lab.Z;
        var m = lab.X - 0.1055613458f * lab.Y - 0.0638541728f * lab.Z;
        var s = lab.X - 0.0894841775f * lab.Y - 1.2914855480f * lab.Z;
        l = l * l * l;
        m = m * m * m;
        s = s * s * s;
        return new Vector3(
            4.0767416621f * l - 3.3077115913f * m + 0.2309699292f * s,
            -1.2684380046f * l + 2.6097574011f * m - 0.3413193965f * s,
            -0.0041960863f * l - 0.7034186147f * m + 1.7076147010f * s);
    }

    /// <summary>
    /// D21 saturation clip: keeps L (clamped to 0..1) and hue, and bisects the chroma scale <see cref="GamutClipSteps"/>
    /// times so the color fits in linear sRGB [0, 1]. Returns linear sRGB, clamped against rounding.
    /// </summary>
    public static Vector3 GamutClip(Vector3 lab)
    {
        var lightness = Math.Clamp(lab.X, 0f, 1f);
        var chroma = new Vector2(lab.Y, lab.Z);
        var rgb = ToLinearSrgb(new Vector3(lightness, chroma.X, chroma.Y));
        if (InGamut(rgb))
            return rgb;
        var low = 0f;
        var high = 1f;
        for (var i = 0; i < GamutClipSteps; i++)
        {
            var mid = 0.5f * (low + high);
            if (InGamut(ToLinearSrgb(new Vector3(lightness, chroma.X * mid, chroma.Y * mid))))
                low = mid;
            else
                high = mid;
        }
        rgb = ToLinearSrgb(new Vector3(lightness, chroma.X * low, chroma.Y * low));
        return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
    }

    public static float Chroma(Vector3 lab) => MathF.Sqrt(lab.Y * lab.Y + lab.Z * lab.Z);

    /// <summary>Scales the chroma (a, b) by <paramref name="factor"/>, keeping L and hue.</summary>
    public static Vector3 ScaleChroma(Vector3 lab, float factor) => new(lab.X, lab.Y * factor, lab.Z * factor);

    public static float SrgbToLinear(float encoded)
    {
        if (encoded <= 0.04045f)
            return encoded / 12.92f;
        return MathF.Pow((encoded + 0.055f) / 1.055f, 2.4f);
    }

    public static float LinearToSrgb(float linear)
    {
        var c = Math.Clamp(linear, 0f, 1f);
        if (c <= 0.0031308f)
            return c * 12.92f;
        return 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    public static Vector3 SrgbToLinear(Vector3 encoded) => new(SrgbToLinear(encoded.X), SrgbToLinear(encoded.Y), SrgbToLinear(encoded.Z));

    public static Vector3 LinearToSrgb(Vector3 linear) => new(LinearToSrgb(linear.X), LinearToSrgb(linear.Y), LinearToSrgb(linear.Z));

    /// <summary>
    /// Parses an sRGB color written as six hex digits <c>RRGGBB</c> (no <c>#</c>: in the shared text format <c>#</c>
    /// starts a comment). Returns encoded sRGB 0..1.
    /// </summary>
    public static bool TryParseHex(string text, out Vector3 srgb)
    {
        srgb = default;
        if (text.Length != 6)
            return false;
        if (!int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            return false;
        srgb = new Vector3((value >> 16) & 0xFF, (value >> 8) & 0xFF, value & 0xFF) / 255f;
        return true;
    }

    /// <summary>Writes encoded sRGB 0..1 as <c>RRGGBB</c> (upper-case, rounded, clamped).</summary>
    public static string FormatHex(Vector3 srgb)
    {
        var r = (int)MathF.Round(Math.Clamp(srgb.X, 0f, 1f) * 255f);
        var g = (int)MathF.Round(Math.Clamp(srgb.Y, 0f, 1f) * 255f);
        var b = (int)MathF.Round(Math.Clamp(srgb.Z, 0f, 1f) * 255f);
        return string.Create(CultureInfo.InvariantCulture, $"{r:X2}{g:X2}{b:X2}");
    }

    private static bool InGamut(Vector3 rgb) => rgb.X >= 0f && rgb.Y >= 0f && rgb.Z >= 0f && rgb.X <= 1f && rgb.Y <= 1f && rgb.Z <= 1f;
}
