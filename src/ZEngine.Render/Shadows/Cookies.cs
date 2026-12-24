namespace ZEngine.Render;

/// <summary>CPU-generated light cookie images for the <c>light.cookies</c> array (RGBA8, <see cref="Size"/> squared).</summary>
public static class Cookies
{
    public const int Size = 256;

    /// <summary>Layer 0: no cookie.</summary>
    public const int WhiteLayer = 0;

    /// <summary>Layer 1: louver stripes.</summary>
    public const int LouverLayer = 1;

    public const int Layers = 2;

    /// <summary>Width in texels of the soft transition at each stripe edge.</summary>
    public const float EdgeSoftness = 2f;

    public static byte[] White()
    {
        var pixels = new byte[Size * Size * 4];
        Array.Fill(pixels, (byte)255);
        return pixels;
    }

    /// <summary>
    /// Horizontal louver stripes: each <paramref name="period"/> texels, the first <paramref name="openness"/> fraction is
    /// open (1), the rest blocked (0), with a linear ramp <see cref="EdgeSoftness"/> texels wide centered on each edge.
    /// Tiles seamlessly when the period divides <see cref="Size"/>.
    /// </summary>
    public static byte[] Louver(float period, float openness)
    {
        var pixels = new byte[Size * Size * 4];
        var open = Math.Clamp(openness, 0f, 1f) * period;
        for (var y = 0; y < Size; y++)
        {
            var value = (byte)MathF.Round(LouverValue(y + 0.5f, period, open) * 255f);
            pixels.AsSpan(y * Size * 4, Size * 4).Fill(value);
        }
        return pixels;
    }

    /// <summary>Transmission 0..1 at texel-center coordinate <paramref name="y"/>.</summary>
    public static float LouverValue(float y, float period, float open)
    {
        if (open <= 0f)
            return 0f;
        if (open >= period)
            return 1f;
        var phase = y % period;
        // Signed distance to the nearest edge of the open band [0, open) with wrap-around: positive inside.
        var inside = MathF.Min(phase, open - phase);
        var outside = MathF.Min(phase - open, period - phase);
        var distance = inside;
        if (phase >= open)
            distance = -outside;
        return Math.Clamp(0.5f + distance / EdgeSoftness, 0f, 1f);
    }
}
