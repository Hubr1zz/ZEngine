using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the froxel math (scene_common.wgsl slice_distance / distance_slice, froxel_integrate.wgsl,
/// shade_fog.wgsl): exponential slice distribution z(s) = near × (far / near)^(s / slices) in camera distance,
/// energy-conserving front-to-back integration (Hillaire 2015) and the fog cap (P3).
/// </summary>
public static class FroxelMath
{
    /// <summary>Camera distance at continuous slice coordinate <paramref name="slice"/> (0 = near, slices = far).</summary>
    public static float SliceDistance(float slice, int slices, float near, float far) => near * MathF.Exp(slice / slices * MathF.Log(far / near));

    /// <summary>Continuous slice coordinate of a camera distance (inverse of <see cref="SliceDistance"/>).</summary>
    public static float DistanceSlice(float distance, int slices, float near, float far) => MathF.Log(MathF.Max(distance, 1e-6f) / near) / MathF.Log(far / near) * slices;

    /// <summary>
    /// Integrates one froxel column front to back: <paramref name="scatter"/>[k] = in-scattered radiance S of slice k,
    /// <paramref name="extinction"/>[k] = σ_t. Writes the in-scatter and transmittance from near to the end of every
    /// slice (the integrated texture).
    /// </summary>
    public static void Integrate(ReadOnlySpan<Vector3> scatter, ReadOnlySpan<float> extinction, float near, float far, Span<Vector3> inscatter, Span<float> transmittance)
    {
        var slices = scatter.Length;
        var accum = Vector3.Zero;
        var t = 1f;
        var z0 = near;
        for (var k = 0; k < slices; k++)
        {
            var z1 = SliceDistance(k + 1, slices, near, far);
            var dz = z1 - z0;
            var sigma = extinction[k];
            var slice = MathF.Exp(-sigma * dz);
            var integral = scatter[k] * dz;
            if (sigma >= 1e-5f)
                integral = (scatter[k] - scatter[k] * slice) / sigma;
            accum += t * integral;
            t *= slice;
            inscatter[k] = accum;
            transmittance[k] = t;
            z0 = z1;
        }
    }

    /// <summary>
    /// Fog cap of shade_fog.wgsl (fog_cap, fog_transmittance): T_c = max(T, 1 − maxFog), S_c = S (1 − T_c) / (1 − T); the pixel becomes
    /// surface × T_c + S_c.
    /// </summary>
    public static (Vector3 Inscatter, float Transmittance) Cap(Vector3 inscatter, float transmittance, float maxFog)
    {
        var t = Math.Clamp(transmittance, 0f, 1f);
        var capped = MathF.Max(t, 1f - maxFog);
        return (inscatter * ((1f - capped) / MathF.Max(1f - t, 1e-5f)), capped);
    }
}
