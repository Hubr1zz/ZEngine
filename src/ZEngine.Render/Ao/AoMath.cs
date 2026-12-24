using System.Numerics;

namespace ZEngine.Render;

/// <summary>One creature occluder for the D22 capsule occlusion: segment <see cref="A"/>–<see cref="B"/> swept by <see cref="Radius"/> (A = B is a sphere).</summary>
public readonly record struct OccluderCapsule(Vector3 A, Vector3 B, float Radius);

/// <summary>A run of capsules [<see cref="First"/>, First + <see cref="Count"/>) with the bounding sphere of their influence regions.</summary>
public readonly record struct CapsuleGroup(Vector3 Center, float Radius, int First, int Count);

/// <summary>
/// CPU mirror of the D22 AO math (ao_common.wgsl, lighting.wgsl, shade_palette.wgsl light_position, ssao_gtao.wgsl):
/// <list type="bullet">
/// <item>light amount L = direct × shadow × mix(1, AO, ao.direct) + indirect × AO × capsule visibility, with
/// AO = probe AO × small AO × texture AO and indirect = probe irradiance + light.ambient (<see cref="LightAmount"/>);
/// 受光位置 before the ramp x = 1 − exp(−L × palette.light_scale);</item>
/// <item>the capsule occlusion: cosine-weighted occlusion about the up axis (sky direction, not the receiver's normal) of the
/// sphere at the capsule point closest to the receiver's up ray, clipped by the receiver's tangent plane
/// (<see cref="CapsuleOcclusion"/>);</item>
/// <item>the small AO sample layout (<see cref="SliceSteps"/>).</item>
/// </list>
/// </summary>
public static class AoMath
{
    /// <summary>The supported ao.samples values (depth taps per pixel); each maps to slices × steps × 2 sides.</summary>
    public static ReadOnlySpan<int> SampleCounts => _sampleCounts;

    // A field, not a collection expression: the property form allocated a new array on every access (144 bytes per frame).
    private static readonly int[] _sampleCounts = [6, 8, 12];

    /// <summary>Distance (in capsule radii) where the capsule occlusion starts fading out.</summary>
    public const float CapsuleFadeStart = 3f;

    /// <summary>Distance (in capsule radii) beyond which a capsule does not occlude (fade end; the GPU loop skips it).</summary>
    public const float CapsuleFadeEnd = 6f;

    /// <summary>Largest share of the sphere's solid angle used by the form factor (keeps the horizon formula finite when the receiver touches the sphere).</summary>
    private const float MaxSinSigmaSquared = 0.9999f;

    /// <summary>Nearest supported ao.samples value (ties go to the larger count).</summary>
    public static int NearestSampleCount(int samples)
    {
        var best = SampleCounts[0];
        foreach (var count in SampleCounts)
        {
            if (Math.Abs(count - samples) <= Math.Abs(best - samples))
                best = count;
        }
        return best;
    }

    /// <summary>GTAO slices and steps per slice side for ao.samples: 6 = 1 × 3, 8 = 2 × 2, 12 = 2 × 3 (two taps per step).</summary>
    public static (int Slices, int Steps) SliceSteps(int samples) => NearestSampleCount(samples) switch
    {
        6 => (1, 3),
        8 => (2, 2),
        _ => (2, 3),
    };

    /// <summary>Probe AO factor: mix(1, probe AO, probe.ao_strength).</summary>
    public static float ProbeAoFactor(float probeAo, float probeAoStrength) => float.Lerp(1f, probeAo, probeAoStrength);

    /// <summary>Small AO factor: mix(1, GTAO visibility, saturate(ao.strength × material ao_small)).</summary>
    public static float SmallAoFactor(float visibility, float strength, float materialStrength) => float.Lerp(1f, visibility, Math.Clamp(strength * materialStrength, 0f, 1f));

    /// <summary>AO = probe AO factor × small AO factor × texture AO (gbuffer.normal w).</summary>
    public static float CombinedAo(float probeFactor, float smallFactor, float textureAo) => probeFactor * smallFactor * textureAo;

    /// <summary>
    /// D22 light amount: <paramref name="directShadowed"/> (direct × shadow × cookie, luminance) × mix(1, AO, ao.direct) +
    /// <paramref name="indirect"/> (probe irradiance + ambient floor) × AO × <paramref name="capsuleVisibility"/>.
    /// </summary>
    public static float LightAmount(float directShadowed, float indirect, float ao, float aoDirect, float capsuleVisibility) => directShadowed * float.Lerp(1f, ao, aoDirect) + indirect * ao * capsuleVisibility;

    /// <summary>受光位置 before the row ramp: 1 − exp(−L × palette.light_scale).</summary>
    public static float LightPosition(float lightAmount, float lightScale) => 1f - MathF.Exp(-lightAmount * lightScale);

    /// <summary>
    /// Cosine-weighted form factor about axis a of a sphere seen under sin²σ = (r / d)² at cos θ = a · (direction to its
    /// center): sin²σ cos θ while the sphere is wholly above the horizon (Quilez), else the horizon-crossing formula of
    /// Snyder / Lagarde ("Moving Frostbite to PBR", sphere illuminance) divided by π. 0..1.
    /// </summary>
    public static float SphereFormFactor(float cosTheta, float sinSigmaSquared)
    {
        var s2 = Math.Clamp(sinSigmaSquared, 0f, MaxSinSigmaSquared);
        if (cosTheta * cosTheta > s2)
            return s2 * MathF.Max(cosTheta, 0f);
        var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
        var x = MathF.Sqrt(1f / s2 - 1f);
        var y = -x * cosTheta / sinTheta;
        var sinThetaSqrtY = sinTheta * MathF.Sqrt(MathF.Max(1f - y * y, 0f));
        var illuminance = (cosTheta * MathF.Acos(Math.Clamp(y, -1f, 1f)) - x * sinThetaSqrtY) * s2 + MathF.Atan(sinThetaSqrtY / x);
        return Math.Clamp(illuminance / MathF.PI, 0f, 1f);
    }

    /// <summary>Point of segment a–b closest to the ray p + t × dir (t ≥ 0, dir unit length).</summary>
    public static Vector3 SegmentPointClosestToRay(Vector3 a, Vector3 b, Vector3 p, Vector3 dir)
    {
        var d1 = b - a;
        var r = a - p;
        var lengthSquared = Vector3.Dot(d1, d1);
        if (lengthSquared < 1e-12f)
            return a;
        var along = Vector3.Dot(d1, dir);
        var c = Vector3.Dot(d1, r);
        var f = Vector3.Dot(dir, r);
        var denominator = lengthSquared - along * along;
        var s = 0f;
        if (denominator > 1e-8f)
            s = Math.Clamp((along * f - c) / denominator, 0f, 1f);
        var t = along * s + f;
        if (t < 0f)
            s = Math.Clamp(-c / lengthSquared, 0f, 1f);
        return a + d1 * s;
    }

    /// <summary>
    /// Occlusion 0..1 of the indirect (sky) light at receiver <paramref name="p"/> with normal <paramref name="n"/> by one
    /// capsule: the sphere of the capsule radius at the segment point closest to the receiver's up ray, its form factor
    /// about +Y (<see cref="SphereFormFactor"/>; a receiver inside the sphere counts as touching it), times the share of
    /// the sphere above the receiver's tangent plane saturate((n · d + r) / 2r) (so a creature does not shadow its own
    /// surface and occluders behind a wall do nothing), times a fade from <see cref="CapsuleFadeStart"/> to
    /// <see cref="CapsuleFadeEnd"/> radii.
    /// </summary>
    public static float CapsuleOcclusion(Vector3 p, Vector3 n, in OccluderCapsule capsule)
    {
        var r = capsule.Radius;
        if (r <= 0f)
            return 0f;
        // Early out (exact): outside the bounding sphere of the influence region nothing is occluded.
        var bound = InfluenceRadius(capsule);
        if (Vector3.DistanceSquared(p, 0.5f * (capsule.A + capsule.B)) >= bound * bound)
            return 0f;
        var center = SegmentPointClosestToRay(capsule.A, capsule.B, p, Vector3.UnitY);
        var d = center - p;
        var distance = d.Length();
        if (distance >= CapsuleFadeEnd * r)
            return 0f;
        if (distance < 1e-6f)
            return 0f;
        var cosTheta = d.Y / distance;
        var ratio = MathF.Min(r / distance, 1f);
        var formFactor = SphereFormFactor(cosTheta, ratio * ratio);
        var above = Math.Clamp((Vector3.Dot(n, d) + r) / (2f * r), 0f, 1f);
        var fade = 1f - SmoothStep(CapsuleFadeStart * r, CapsuleFadeEnd * r, distance);
        return formFactor * above * fade;
    }

    /// <summary>Most capsules in one <see cref="CapsuleGroup"/>.</summary>
    public const int CapsuleGroupSize = 8;

    /// <summary>
    /// Splits the capsule list into groups for the GPU culling: a group is a run of at most <see cref="CapsuleGroupSize"/>
    /// consecutive capsules where each continues the previous one (its A equals the previous B, as
    /// <see cref="AppendChain"/> builds a creature), so a group never spans two creatures; each gets <see cref="GroupBound"/>.
    /// </summary>
    public static void BuildGroups(ReadOnlySpan<OccluderCapsule> capsules, List<CapsuleGroup> output)
    {
        var first = 0;
        for (var i = 1; i <= capsules.Length; i++)
        {
            var breaks = i == capsules.Length || i - first == CapsuleGroupSize || capsules[i].A != capsules[i - 1].B;
            if (!breaks)
                continue;
            var (center, radius) = GroupBound(capsules[first..i]);
            output.Add(new CapsuleGroup(center, radius, first, i - first));
            first = i;
        }
    }

    /// <summary>
    /// Bounding sphere of the influence regions of <paramref name="capsules"/>: each capsule reaches at most half its length
    /// plus <see cref="CapsuleFadeEnd"/> radii from its midpoint (<see cref="CapsuleOcclusion"/> is 0 outside), the group
    /// sphere is centered on the mean midpoint and encloses all of them. Points outside get no occlusion from the group.
    /// </summary>
    public static (Vector3 Center, float Radius) GroupBound(ReadOnlySpan<OccluderCapsule> capsules)
    {
        var center = Vector3.Zero;
        foreach (var capsule in capsules)
            center += 0.5f * (capsule.A + capsule.B);
        center /= Math.Max(capsules.Length, 1);
        var radius = 0f;
        foreach (var capsule in capsules)
            radius = MathF.Max(radius, Vector3.Distance(center, 0.5f * (capsule.A + capsule.B)) + InfluenceRadius(capsule));
        return (center, radius);
    }

    /// <summary>Radius around a capsule's midpoint outside which it occludes nothing: half its length + <see cref="CapsuleFadeEnd"/> radii.</summary>
    public static float InfluenceRadius(in OccluderCapsule capsule) => 0.5f * (capsule.B - capsule.A).Length() + CapsuleFadeEnd * capsule.Radius;

    /// <summary>Capsule visibility of the indirect light: Π (1 − strength × occlusion_i), clamped to 0..1.</summary>
    public static float CapsuleVisibility(Vector3 p, Vector3 n, ReadOnlySpan<OccluderCapsule> capsules, float strength)
    {
        var visibility = 1f;
        foreach (var capsule in capsules)
            visibility *= 1f - Math.Clamp(strength * CapsuleOcclusion(p, n, capsule), 0f, 1f);
        return Math.Clamp(visibility, 0f, 1f);
    }

    /// <summary>
    /// Capsules of a chain of body spheres (a creature's body chunks in order): one capsule per consecutive pair, radius =
    /// the mean of the two; a single sphere gives one degenerate capsule. Appends to <paramref name="output"/>.
    /// </summary>
    public static void AppendChain(ReadOnlySpan<Vector3> centers, ReadOnlySpan<float> radii, List<OccluderCapsule> output)
    {
        if (centers.Length == 1)
        {
            output.Add(new OccluderCapsule(centers[0], centers[0], radii[0]));
            return;
        }
        for (var i = 0; i + 1 < centers.Length; i++)
            output.Add(new OccluderCapsule(centers[i], centers[i + 1], 0.5f * (radii[i] + radii[i + 1])));
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
