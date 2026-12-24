using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the screen-space contact shadow march (contact_shadow.wgsl): from the pixel's world position, offset
/// <see cref="OffsetPixels"/> pixel footprints along the normal, step toward the main light; step i of n lies at
/// (i + noise) / n × length; a step occludes when the depth buffer surface at its texel is in front of the ray point by
/// more than the bias (<see cref="Bias"/>) and less than the thickness (<see cref="Thickness"/>). The first occluding step at
/// distance t gives visibility <see cref="Fade"/>(t) = (t / length)², 1 without a hit.
/// </summary>
public static class ContactShadowMath
{
    /// <summary>Depth bias in pixel footprints at the ray point (texel snapping and depth reconstruction error).</summary>
    public const float BiasPixels = 2f;

    /// <summary>Smallest depth bias in meters.</summary>
    public const float BiasMin = 0.002f;

    /// <summary>Start offset along the normal, in pixel footprints at the pixel.</summary>
    public const float OffsetPixels = 1.5f;

    /// <summary>Smallest assumed occluder thickness in meters.</summary>
    public const float ThicknessMin = 0.05f;

    /// <summary>
    /// Assumed occluder thickness for shadow.contact.length (AI 代定 2026-12-17): equal to the length, at least
    /// <see cref="ThicknessMin"/>. Thin enough that silhouettes do not cast long halos onto distant backgrounds, thick
    /// enough for creature limbs (0.05–0.3 m).
    /// </summary>
    public static float Thickness(float length) => MathF.Max(length, ThicknessMin);

    /// <summary>
    /// Visibility of a hit at distance <paramref name="t"/> along the ray: (t / length)² (AI 代定 2026-12-17). A hard 0/1
    /// result drew aliased rims past the soft PCSS edge under low light; the fade keeps real contact dark and lets the far
    /// end of the ray fade out.
    /// </summary>
    public static float Fade(float t, float length)
    {
        var f = Math.Clamp(t / length, 0f, 1f);
        return f * f;
    }

    /// <summary>Distance along the light of step <paramref name="index"/> of <paramref name="steps"/> with jitter <paramref name="noise"/> in [0, 1).</summary>
    public static float StepDistance(int index, int steps, float noise, float length) => (index + noise) / steps * length;

    /// <summary>Depth bias in meters at view depth <paramref name="rayDepth"/> (<paramref name="pixelScale"/> = view-space pixel size at depth 1).</summary>
    public static float Bias(float rayDepth, float pixelScale) => MathF.Max(BiasPixels * rayDepth * pixelScale, BiasMin);

    /// <summary>The scene surface (view depth <paramref name="sceneDepth"/>) lies in front of the ray point by (bias, thickness).</summary>
    public static bool Occludes(float rayDepth, float sceneDepth, float bias, float thickness)
    {
        var d = rayDepth - sceneDepth;
        return d > bias && d < thickness;
    }

    /// <summary>
    /// The whole march. <paramref name="sample"/> maps a world point to (on screen, same texel as the start pixel, ray view
    /// depth, scene view depth at its texel or null for sky). Returns 1 when lit, <see cref="Fade"/> of the first hit in contact shadow; 1 when
    /// <paramref name="normal"/> faces away from <paramref name="toLight"/>.
    /// </summary>
    public static float Trace(Vector3 position, Vector3 normal, Vector3 toLight, float viewDepth, float pixelScale, float length, int steps, float noise, Func<Vector3, (bool OnScreen, bool SamePixel, float RayDepth, float? SceneDepth)> sample)
    {
        if (Vector3.Dot(normal, toLight) <= 0f)
            return 1f;
        var start = position + normal * (OffsetPixels * viewDepth * pixelScale);
        var thickness = Thickness(length);
        for (var i = 0; i < steps; i++)
        {
            var t = StepDistance(i, steps, noise, length);
            var (onScreen, samePixel, rayDepth, sceneDepth) = sample(start + toLight * t);
            if (!onScreen)
                return 1f;
            if (samePixel || sceneDepth is not { } scene)
                continue;
            if (Occludes(rayDepth, scene, Bias(rayDepth, pixelScale), thickness))
                return Fade(t, length);
        }
        return 1f;
    }
}
