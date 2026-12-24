namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the participating-medium math in Shaders/scene_common.wgsl and froxel_inject.wgsl: extinction of the
/// medium, Henyey-Greenstein phase, the louver box-wave average.
/// </summary>
public static class FogMath
{
    /// <summary>
    /// Extinction per meter at world height <paramref name="y"/>: density + height_density × e^(−(y − base) × falloff),
    /// the exponent clamped to ±30 (froxel_inject.wgsl).
    /// </summary>
    public static float Extinction(float y, float density, float heightDensity, float heightBase, float heightFalloff)
    {
        var exponent = Math.Clamp(-(y - heightBase) * heightFalloff, -30f, 30f);
        return density + heightDensity * MathF.Exp(exponent);
    }

    /// <summary>Henyey-Greenstein phase function (per steradian, integrates to 1 over the sphere).</summary>
    public static float HenyeyGreenstein(float cosTheta, float g)
    {
        var g2 = g * g;
        var denominator = MathF.Max(1f + g2 - 2f * g * cosTheta, 1e-6f);
        return (1f - g2) / (4f * MathF.PI * denominator * MathF.Sqrt(denominator));
    }

    /// <summary>Two-lobe phase of the froxel fog: mix(HG(back), HG(forward), mix) (phase() in froxel_inject.wgsl).</summary>
    public static float TwoLobePhase(float cosTheta, float forward, float back, float mix) => HenyeyGreenstein(cosTheta, back) + (HenyeyGreenstein(cosTheta, forward) - HenyeyGreenstein(cosTheta, back)) * mix;

    /// <summary>
    /// Fog of a sky panel (sky_fog in fog_apply.wgsl): <paramref name="bias"/> (sky.fog_bias) more of the fog in front of it
    /// behind it, T^(1 + bias) down to the cap, of which the panel gets <paramref name="share"/> (sky.fog). Returns the
    /// transmittance and the factor of the in-scatter.
    /// </summary>
    public static (float Transmittance, float InscatterScale) Sky(float transmittance, float maxFog, float share, float bias)
    {
        var t = MathF.Max(MathF.Pow(transmittance, 1f + bias), MathF.Min(transmittance, 1f - maxFog));
        var scale = transmittance < 0.9999f ? (1f - t) / (1f - transmittance) : 1f;
        return (1f + (t - 1f) * share, scale * share);
    }

    /// <summary>
    /// Mean transmission of the louver box wave (open band [0, open) of every period, cookie texels) between
    /// <paramref name="a"/> and <paramref name="b"/>, in closed form; a point sample when they are less than 1e-3 apart.
    /// Mirrors louver_average in scene_common.wgsl.
    /// </summary>
    public static float LouverAverage(float a, float b, float period, float open)
    {
        var lo = MathF.Min(a, b);
        var hi = MathF.Max(a, b);
        var shift = MathF.Floor(lo / period) * period;
        if (hi - lo < 1e-3f)
            return lo - shift < open ? 1f : 0f;
        return (LouverAntiderivative(hi - shift, period, open) - LouverAntiderivative(lo - shift, period, open)) / (hi - lo);
    }

    private static float LouverAntiderivative(float y, float period, float open)
    {
        var n = MathF.Floor(y / period);
        return n * open + MathF.Min(y - n * period, open);
    }
}
