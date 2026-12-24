using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the D35 surface shading formulas of Shaders/shade_palette.wgsl, shared by lighting.wgsl and forward passes (row_light_ratio, base_color +
/// apply_texture_detail, lit_color); keep both in step.
/// </summary>
public static class ShadingMath
{
    /// <summary>
    /// Brightness k of a palette row at the current 受光位置 relative to its lit end (受光位置 1): ratio of the OKLab L
    /// values, 1 when the lit end is black.
    /// </summary>
    public static float RowLightRatio(float lightness, float litEndLightness)
    {
        if (litEndLightness <= 1e-4f)
            return 1f;
        return MathF.Max(lightness / litEndLightness, 0f);
    }

    /// <summary>
    /// Palette branch, all colors OKLab: the palette color pulled by <paramref name="a"/> toward the texture average
    /// x <paramref name="k"/>, plus the texture detail (albedo - average) x <paramref name="t"/> x mix(1, k, a).
    /// a = 0 is the D21 formula (palette + detail x t); a = 1, t = 1 gives albedo x k.
    /// </summary>
    public static Vector3 PaletteSurface(Vector3 paletteLab, float k, Vector3 albedoLab, Vector3 averageLab, float a, float t)
    {
        var baseColor = Vector3.Lerp(paletteLab, averageLab * k, a);
        return baseColor + (albedoLab - averageLab) * (t * float.Lerp(1f, k, a));
    }

    /// <summary>
    /// lit branch, linear sRGB: albedo x (1 - exp(-light x <paramref name="lightScale"/>)) per channel, the 受光位置
    /// exposure curve (palette.light_scale) applied to colored light.
    /// </summary>
    public static Vector3 Lit(Vector3 albedo, Vector3 light, float lightScale) => albedo * (Vector3.One - Vector3.Exp(-light * lightScale));
}
