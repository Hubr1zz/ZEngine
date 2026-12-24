using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the continuous style controls (spec §13): the edge-softness sun-angle scale, the soft stair
/// (soft_stair in scene_common.wgsl) and the per-component volumetric stepping of shade_fog.wgsl (fog apply and forward fog).
/// </summary>
public static class RampMath
{
    /// <summary>
    /// Effective sun angle scale of an edge softness 0..1 (shadow.edge_softness, vol.edge_softness): k(s) = 4 s², so
    /// 0 = sharpest, 0.5 = the physical light.sun_angle_deg, 1 = four times it. Continuous and monotonic.
    /// </summary>
    public static float EdgeSoftnessScale(float softness)
    {
        var s = Math.Clamp(softness, 0f, 1f);
        return 4f * s * s;
    }

    /// <summary>
    /// 2 tan(angle_eff / 2) with angle_eff = <paramref name="sunAngleDegrees"/> × k(<paramref name="softness"/>): penumbra
    /// width per meter of light path (the effective angle is capped at 170°).
    /// </summary>
    public static float PenumbraTan(float sunAngleDegrees, float softness)
    {
        var angle = MathF.Min(sunAngleDegrees * EdgeSoftnessScale(softness), 170f);
        return 2f * MathF.Tan(angle * Core.MathUtil.DegToRad * 0.5f);
    }

    /// <summary>
    /// Soft stair over <paramref name="levels"/> levels L_k = k / (n − 1) with stepping <paramref name="stepping"/> 0..1:
    /// u = x (n − 1), k = floor(u), t = u − k (+ <paramref name="tOffset"/>, the seam dither),
    /// t_lin = clamp((t − 0.5) / max(1 − s, 1e-3) + 0.5, 0, 1), g = mix(t_lin, smoothstep(t_lin), s), result (k + g) / (n − 1)
    /// clamped to 0..1. s = 0 is the identity, s &lt; 1 is continuous, s = 1 rounds to the nearest level.
    /// </summary>
    public static float SoftStair(float x, int levels, float stepping, float tOffset = 0f)
    {
        var n = Math.Max(levels, 2) - 1f;
        var s = Math.Clamp(stepping, 0f, 1f);
        var u = Math.Clamp(x, 0f, 1f) * n;
        var k = MathF.Floor(u);
        var t = u - k + tOffset;
        var linear = Math.Clamp((t - 0.5f) / MathF.Max(1f - s, 1e-3f) + 0.5f, 0f, 1f);
        var smooth = linear * linear * (3f - 2f * linear);
        var g = linear + (smooth - linear) * s;
        return Math.Clamp((k + g) / n, 0f, 1f);
    }

    /// <summary>Largest stepped palette position before the inverse mapping (keeps −ln(1 − v) finite).</summary>
    public const float MaxStepPosition = 0.9999f;

    /// <summary>
    /// One volumetric component of shade_fog.wgsl (component_color): v = 1 − e^(−S × scale), v_q = soft stair of v (levels &lt; 2 = no
    /// stepping), S' = −ln(1 − min(v_q, 0.9999)) / scale. Returns (v_q, S'): the hue lookup position and the stepped
    /// in-scatter. Stepping 0 (or scale 0) returns S unchanged.
    /// </summary>
    public static (float Position, float Inscatter) StepComponent(float inscatter, float paletteScale, int levels, float stepping)
    {
        var value = MathF.Max(inscatter, 0f);
        if (paletteScale <= 0f)
            return (0f, value);
        var v = 1f - MathF.Exp(-value * paletteScale);
        if (levels < 2 || stepping <= 0f)
            return (v, value);
        var stepped = SoftStair(v, levels, stepping);
        return (stepped, -MathF.Log(1f - MathF.Min(stepped, MaxStepPosition)) / paletteScale);
    }

    /// <summary>Halton points per disc cycle (the froxel jitter period).</summary>
    public const int DiscPeriod = 16;

    /// <summary>
    /// Unit-disc point of froxel inject dispatch <paramref name="index"/> (1-based): Halton(2, 3) point
    /// ((index − 1) × 7 mod 16) + 1 mapped to the disc (r = √h2, θ = 2π h3). The index permutation pairs every froxel
    /// position jitter (Halton(2, 3, 5) at index) with an unrelated disc point while 16 dispatches still cover the same
    /// 16 Halton points. Offsets the volumetric sun shadow lookup by the effective sun angle (vol.edge_softness).
    /// </summary>
    public static Vector2 Disc(int index)
    {
        var permuted = (Math.Max(index - 1, 0) * 7 % DiscPeriod) + 1;
        var radius = MathF.Sqrt(FroxelResources.Halton(permuted, 2));
        var angle = 2f * MathF.PI * FroxelResources.Halton(permuted, 3);
        return new Vector2(radius * MathF.Cos(angle), radius * MathF.Sin(angle));
    }
}
