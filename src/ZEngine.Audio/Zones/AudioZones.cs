using System.Numerics;

namespace ZEngine.Audio;

/// <summary>
/// Where a zone applies: a box with full effect inside and a falloff of <see cref="Fade"/> meters outside. Where zones
/// overlap, the higher <see cref="Priority"/> covers the lower one by its weight.
/// </summary>
public readonly record struct ZoneVolume(Vector3 Center, Vector3 Size, float Fade, int Priority)
{
    public Quaternion Rotation { get; init; } = Quaternion.Identity;

    /// <summary>1 inside, easing to 0 at <see cref="Fade"/> meters from the box.</summary>
    public float Weight(Vector3 point)
    {
        var local = Vector3.Transform(point - Center, Quaternion.Conjugate(Rotation));
        var outside = Vector3.Max(Vector3.Abs(local) - Size * 0.5f, Vector3.Zero).Length();
        if (outside <= 0f)
            return 1f;
        if (outside >= Fade)
            return 0f;
        var t = 1f - outside / Fade;
        return t * t * (3f - 2f * t);
    }
}

/// <summary>A space with its own reverb.</summary>
public readonly record struct ReverbZone(string Name, ZoneVolume Volume, ReverbSettings Reverb);

/// <summary>
/// A space with a distinct echo. Automatic zones measure the collision geometry from their center
/// (<see cref="EchoEstimator"/>) when the scene is loaded; the result is derived data and never written back.
/// </summary>
public readonly record struct EchoZone(string Name, ZoneVolume Volume, bool Automatic, EchoSettings Echo);

/// <summary>A sound that plays as long as the scene is loaded (an ambient loop), unless the game says otherwise (<see cref="AudioSystem.ChangeSource"/>).</summary>
public readonly record struct SoundSource(string Name, string Sound, Vector3 Position)
{
    /// <summary>Plays although the game says nothing about it.</summary>
    public bool On { get; init; } = true;

    /// <summary>Times the volume of the sound.</summary>
    public float Volume { get; init; } = 1f;

    /// <summary>Only heard in rain, as loud as the rain (water running off an eave).</summary>
    public bool FollowsRain { get; init; }

    /// <summary>On a creature or a movable thing: it goes where that goes and is heard whatever region it was written in.</summary>
    public bool Moves { get; init; }

    /// <summary>What it <see cref="Moves"/> with is a creature: silent once that is gone.</summary>
    public bool IsOnCreature { get; init; }
}

/// <summary>Whether the rain is heard from the open or from under a roof.</summary>
public enum SkyMode
{
    /// <summary>Rays upwards tell.</summary>
    Auto,
    Open,
    Roof,
}

/// <summary>What the region around the listener says about its sound (<see cref="RegionSoundComponent"/>).</summary>
/// <param name="Music">Track; <see cref="MusicTrack.Default"/> = the mix's (<see cref="AudioMix.Track"/>), <see cref="MusicTrack.None"/> or empty = none.</param>
/// <param name="Rain">0..1, times the rain.</param>
public readonly record struct RegionSound(string Music, float Rain, SkyMode Sky)
{
    public static RegionSound Default { get; } = new(MusicTrack.Default, 1f, SkyMode.Auto);
}

/// <summary>Reverbs with a name (docs/音频.md lists what each is meant to sound like); with <see cref="Custom"/> the zone brings its own numbers.</summary>
public enum ReverbPreset
{
    None,
    Room,
    Hall,
    Cave,
    Pipe,
    Custom,
}

/// <summary>The numbers behind <see cref="ReverbPreset"/>.</summary>
public static class ReverbPresets
{
    // In the order of ReverbPreset: wet, decay, damping, pre-delay.
    private static readonly ReverbSettings[] _settings = [ReverbSettings.Off, new(0.25f, 0.5f, 0.45f, 0.005f), new(0.4f, 2.2f, 0.35f, 0.025f), new(0.5f, 4f, 0.2f, 0.03f), new(0.45f, 1.6f, 0.1f, 0.01f)];

    /// <param name="preset">Not <see cref="ReverbPreset.Custom"/>.</param>
    public static ReverbSettings At(ReverbPreset preset) => _settings[(int)preset];
}

/// <summary>
/// The reverb and echo at the listener, blended from all zones. Each zone covers what lies below it by its weight; the
/// level is the covered sum, the character (decay, damping, delay) the average of the zones weighted by what is heard of
/// each, so walking out of a cave makes the cave quieter instead of shrinking it.
/// </summary>
public static class ZoneBlend
{
    /// <param name="zones">Highest priority first (<see cref="AudioScene"/> sorts them).</param>
    public static ReverbSettings Reverb(ReadOnlySpan<ReverbZone> zones, Vector3 listener)
    {
        var rest = 1f;
        var wet = 0f;
        var decay = 0f;
        var damping = 0f;
        var preDelay = 0f;
        foreach (ref readonly var zone in zones)
        {
            var share = rest * zone.Volume.Weight(listener);
            rest -= share;
            var level = share * zone.Reverb.Wet;
            wet += level;
            decay += level * zone.Reverb.Decay;
            damping += level * zone.Reverb.Damping;
            preDelay += level * zone.Reverb.PreDelay;
        }
        if (wet <= 0f)
            return ReverbSettings.Off;
        return new ReverbSettings(wet, decay / wet, damping / wet, preDelay / wet);
    }

    /// <summary>Mix and decay blend; the delay is that of the zone heard most, since a delay in between is the echo of neither.</summary>
    /// <param name="zones">Highest priority first, automatic ones already measured.</param>
    public static EchoSettings Echo(ReadOnlySpan<EchoZone> zones, Vector3 listener)
    {
        var rest = 1f;
        var mix = 0f;
        var decay = 0f;
        var delay = 0f;
        var loudest = 0f;
        foreach (ref readonly var zone in zones)
        {
            var share = rest * zone.Volume.Weight(listener);
            rest -= share;
            var level = share * zone.Echo.Mix;
            mix += level;
            decay += level * zone.Echo.Decay;
            if (level <= loudest)
                continue;
            loudest = level;
            delay = zone.Echo.Delay;
        }
        if (mix <= 0f)
            return EchoSettings.Off;
        return new EchoSettings(mix, delay, decay / mix);
    }
}
