using System.Numerics;

namespace ZEngine.Audio;

/// <summary>
/// "Something happened that may sound": derived by the host from simulation and animation state after each tick, never
/// stored in it. <see cref="Event"/> is an event name the mix file maps to a sound (<see cref="AudioMix.Events"/>).
/// <see cref="Tick"/> and <see cref="Source"/> (who caused it, unique per tick and event) seed the random volume and
/// pitch, so a replay sounds the same. <see cref="Strength"/> scales the volume.
/// </summary>
public readonly record struct SoundEvent(string Event, long Tick, int Source, Vector3 Position, Vector3 Velocity = default, float Strength = 1f);

/// <summary>SplitMix64 for presentation-only randomness; a value type, so a seed costs nothing.</summary>
public struct AudioRandom(ulong seed)
{
    private ulong _state = seed;

    /// <summary>The random numbers of one event of one sound.</summary>
    public static AudioRandom For(long tick, int source, ulong soundHash)
    {
        var random = new AudioRandom(soundHash ^ (ulong)tick);
        random._state = random.Next() ^ (uint)source;
        return random;
    }

    public ulong Next()
    {
        _state += 0x9E3779B97F4A7C15UL;
        var value = _state;
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }

    /// <summary>Uniform in [min, max].</summary>
    public float Range(float min, float max) => min + (max - min) * (Next() >> 40) / 0xFFFFFF;
}
