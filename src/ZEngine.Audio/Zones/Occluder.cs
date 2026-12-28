using System.Numerics;

namespace ZEngine.Audio;

/// <summary>How much of a sound the walls keep from the listener, from a few rays: the sound counts as a disc half a meter in radius, so passing a corner is gradual.</summary>
public static class Occluder
{
    private const float Radius = 0.5f;

    /// <summary>The rays end this far (m) before the sound: a lamp on a wall or a foot on the ground is not blocked by what it touches.</summary>
    private const float Gap = 0.3f;

    /// <param name="rays">What it cost.</param>
    /// <returns>0 free .. 1 blocked. There is no way around: behind a wall with a door beside it is behind a wall.</returns>
    public static float Blocked(IAudioRaycast walls, Vector3 listener, Vector3 sound, out int rays)
    {
        rays = 0;
        var way = sound - listener;
        var distance = way.Length();
        if (distance <= Gap * 2f)
            return 0f;
        var forward = way / distance;
        var center = sound - forward * Gap;
        var side = Vector3.Cross(forward, MathF.Abs(forward.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY);
        side = Vector3.Normalize(side) * Radius;
        var up = Vector3.Cross(side, forward);
        var blocked = IsBlocked(walls, listener, center, ref rays) ? 1 : 0;
        var points = 1;
        for (var i = 0; i < 4; i++)
        {
            var offset = i switch { 0 => side, 1 => -side, 2 => up, _ => -up };
            // A point in the wall or the ground beside the sound says nothing.
            if (IsBlocked(walls, center, center + offset, ref rays))
                continue;
            points++;
            if (IsBlocked(walls, listener, center + offset, ref rays))
                blocked++;
        }
        return blocked / (float)points;
    }

    private static bool IsBlocked(IAudioRaycast walls, Vector3 from, Vector3 to, ref int rays)
    {
        rays++;
        var way = to - from;
        var length = way.Length();
        return walls.Raycast(from, way / length, length, out _);
    }
}
