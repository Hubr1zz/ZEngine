using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>Bakes the two color ramps of the grass sheet into the 1024 x 2 RGBA16F texels of sheet_draw.wgsl.</summary>
public static class GrassSheetRamp
{
    public const int Width = 1024;

    /// <summary>
    /// Row 0 = sunlit ramp, row 1 = shadow ramp; 8 bytes per texel. A ramp comes from its row of <paramref name="palette"/>
    /// when the settings name one that exists, else from their own steps.
    /// </summary>
    public static byte[] Bake(GrassSheetSettings settings, Palette palette)
    {
        var texels = new Half[Width * 2 * 4];
        BakeRow(settings.Lit, settings.LitRow, settings.Hardness, palette, texels.AsSpan(0, Width * 4));
        BakeRow(settings.Shadow, settings.ShadowRow, settings.Hardness, palette, texels.AsSpan(Width * 4));
        return MemoryMarshal.AsBytes(texels.AsSpan()).ToArray();
    }

    /// <summary>What <c>sheet.sunlit_row</c> puts in place of <c>sheet.sunlit</c> (linear): the end of its range; null without such a row.</summary>
    public static Vector3? RowSunlit(GrassSheetSettings settings, Palette palette)
    {
        if (palette.FindRow(settings.SunlitRow.Name) is not { } row)
            return null;
        return Sample(row, settings.SunlitRow.To);
    }

    private static Vector3 Sample(PaletteRow row, float x) => Vector3.Max(OkLab.ToLinearSrgb(row.SampleOkLab(x)), Vector3.Zero);

    private static void BakeRow(GrassSheetStep[] steps, GrassSheetRow range, float hardness, Palette palette, Span<Half> texels)
    {
        if (palette.FindRow(range.Name) is not { } row)
        {
            BakeSteps(steps, hardness, texels);
            return;
        }
        for (var i = 0; i < Width; i++)
            Write(texels, i, Sample(row, float.Lerp(range.From, range.To, i / (Width - 1f))));
    }

    private static void Write(Span<Half> texels, int index, Vector3 color)
    {
        texels[index * 4] = (Half)color.X;
        texels[index * 4 + 1] = (Half)color.Y;
        texels[index * 4 + 2] = (Half)color.Z;
        texels[index * 4 + 3] = Half.One;
    }

    // Each step takes a stretch as long as its share of the widths and blends only around its borders.
    private static void BakeSteps(GrassSheetStep[] steps, float hardness, Span<Half> texels)
    {
        var total = steps.Sum(step => step.Width);
        var soft = hardness >= 1f ? 0f : 1f - hardness * 0.98f;
        var last = steps.Length - 1;
        for (var i = 0; i < Width; i++)
        {
            var x = i / (Width - 1f) * total;
            var color = steps[0].Color;
            var boundary = 0f;
            for (var s = 0; s < last; s++)
            {
                boundary += steps[s].Width;
                // The outermost steps have no neighbor on their other side, so all of them may blend.
                var before = steps[s].Width * (s == 0 ? 1f : 0.5f) * soft;
                var after = steps[s + 1].Width * (s + 1 == last ? 1f : 0.5f) * soft;
                color = Vector3.Lerp(color, steps[s + 1].Color, Blend(x, boundary - before, boundary + after));
            }
            Write(texels, i, color);
        }
    }

    private static float Blend(float x, float from, float to)
    {
        if (to <= from)
            return x >= to ? 1f : 0f;
        return GrassSheetGusts.SmoothStep((x - from) / (to - from));
    }
}
