using System.Numerics;

namespace ZEngine.Audio;

/// <summary>What <see cref="EchoEstimator"/> saw: the distance of the far walls in meters, the share of rays that hit anything, and the echo that follows.</summary>
public readonly record struct EchoEstimate(float FarDistance, float Enclosure, EchoSettings Echo);

/// <summary>
/// Automatic echo of a space: a fixed sphere of rays from the zone's center measures how far the far walls are (the mean
/// of the farthest quarter of the hits: the near walls answer too early to be heard as an echo) and how closed the space
/// is. Delay = there and back at the speed of sound; level and decay grow with the enclosure; a space whose echo comes
/// back too soon gets none, because the ear fuses it with the sound itself.
/// </summary>
public static class EchoEstimator
{
    public const float SpeedOfSound = 343.3f;

    private const int Rays = 96;
    private const float MaxDistance = 340f;

    /// <summary>From this delay on an echo is fully separate; below half of it, none is heard.</summary>
    private const float SeparateDelay = 0.1f;

    private const float FullMix = 0.45f;
    private const float FullDecay = 0.5f;

    public static EchoEstimate Estimate(IAudioRaycast raycast, Vector3 center)
    {
        Span<float> distances = stackalloc float[Rays];
        var hits = 0;
        for (var i = 0; i < Rays; i++)
        {
            if (raycast.Raycast(center, Direction(i), MaxDistance, out var distance))
                distances[hits++] = distance;
        }
        if (hits == 0)
            return new EchoEstimate(0f, 0f, EchoSettings.Off);
        distances = distances[..hits];
        distances.Sort();
        var farCount = Math.Max(1, hits / 4);
        var far = 0f;
        foreach (var distance in distances[^farCount..])
            far += distance / farCount;
        var enclosure = (float)hits / Rays;
        var delay = 2f * far / SpeedOfSound;
        var mix = FullMix * enclosure * Math.Clamp(2f * delay / SeparateDelay - 1f, 0f, 1f);
        if (mix <= 0f)
            return new EchoEstimate(far, enclosure, EchoSettings.Off);
        return new EchoEstimate(far, enclosure, new EchoSettings(mix, delay, FullDecay * enclosure));
    }

    // Fibonacci sphere: evenly spread, the same every time.
    private static Vector3 Direction(int index)
    {
        var y = 1f - (index + 0.5f) * 2f / Rays;
        var radius = MathF.Sqrt(1f - y * y);
        var angle = index * MathF.PI * (3f - MathF.Sqrt(5f));
        return new Vector3(MathF.Cos(angle) * radius, y, MathF.Sin(angle) * radius);
    }
}
