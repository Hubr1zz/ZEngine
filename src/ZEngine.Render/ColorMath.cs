using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of Shaders/present.wgsl: vignette (post.vignette after the post zones), tone map per channel
/// (present.tonemap), sRGB encode, then the output dither (post.dither).
/// </summary>
public static class ColorMath
{
    public static float Reinhard(float linear) => linear / (1f + linear);

    /// <summary>
    /// Shoulder tone map (present.tonemap = 2): identity up to <paramref name="shoulder"/>, above it
    /// s + (1 − s)(1 − e^(−(c − s) / (1 − s))): continuous with slope 1 at s, monotonic, approaching 1.
    /// </summary>
    public static float Shoulder(float linear, float shoulder)
    {
        if (linear <= shoulder)
            return linear;
        var k = MathF.Max(1f - shoulder, 1e-4f);
        return shoulder + k * (1f - MathF.Exp(-(linear - shoulder) / k));
    }

    /// <summary>Tone map <paramref name="mode"/> of present.tonemap (0 clamp, 1 Reinhard, 2 shoulder) of one channel.</summary>
    public static float ToneMap(float linear, int mode, float shoulder = 0.8f)
    {
        var value = MathF.Max(linear, 0f);
        if (mode == 1)
            return Reinhard(value);
        if (mode == 2)
            return Shoulder(value, shoulder);
        return value;
    }

    /// <summary>
    /// Vignette factor of the pixel center (<paramref name="x"/> + 0.5, <paramref name="y"/> + 0.5): d = distance from the
    /// picture center with the corner at 1 (so the falloff is round on any aspect), factor = 1 − strength ×
    /// smoothstep(inner, outer, d). Multiplies the linear color before the tone map.
    /// </summary>
    public static float Vignette(int x, int y, int width, int height, float strength, float inner, float outer)
    {
        var p = new Vector2((x + 0.5f) * 2f - width, (y + 0.5f) * 2f - height);
        var d = p.Length() / new Vector2(width, height).Length();
        var t = Math.Clamp((d - inner) / MathF.Max(outer - inner, 1e-4f), 0f, 1f);
        return 1f - strength * (t * t * (3f - 2f * t));
    }

    /// <summary>Interleaved gradient noise 0..1 of a pixel (the static pattern of the output dither).</summary>
    public static float Ign(int x, int y)
    {
        var inner = 0.06711056f * (x + 0.5f) + 0.00583715f * (y + 0.5f);
        var outer = 52.9829189f * (inner - MathF.Floor(inner));
        return outer - MathF.Floor(outer);
    }

    /// <summary>Offset the dither adds to an encoded channel (0..1 scale): (noise − 0.5) × steps / 255.</summary>
    public static float Dither(int x, int y, float steps) => (Ign(x, y) - 0.5f) * steps / 255f;

    public static float SrgbEncode(float linear) => Core.OkLab.LinearToSrgb(linear);

    /// <summary>Rec. 709 luminance of a linear color (luminance() in scene_common.wgsl).</summary>
    public static float Luminance(Vector3 linear) => 0.2126f * linear.X + 0.7152f * linear.Y + 0.0722f * linear.Z;

    /// <summary>8-bit display value the present pass produces for a linear color (present.tonemap mode as given).</summary>
    public static (byte R, byte G, byte B) ToDisplay(Vector3 linear, int tonemap = 0, float shoulder = 0.8f)
    {
        return (Quantize(linear.X, tonemap, shoulder), Quantize(linear.Y, tonemap, shoulder), Quantize(linear.Z, tonemap, shoulder));
    }

    private static byte Quantize(float linear, int tonemap, float shoulder)
    {
        var value = Math.Clamp(ToneMap(linear, tonemap, shoulder), 0f, 1f);
        return (byte)MathF.Round(SrgbEncode(value) * 255f);
    }
}
