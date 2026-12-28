using System.Numerics;

namespace ZEngine.Audio;

/// <summary>Mixer bus a sound plays on. Ambient and effects pass through the room effect (reverb, echo); music and interface stay dry.</summary>
public enum AudioBus
{
    Music,
    Ambient,
    Effects,
    Interface,
}

/// <summary>How loudness falls with distance. <see cref="None"/> also means "not placed in space": no panning, no Doppler.</summary>
public enum AttenuationModel
{
    None,
    Inverse,
    Linear,
    Exponential,
}

/// <summary>
/// Distance attenuation: full volume up to <see cref="MinDistance"/>, no further change past <see cref="MaxDistance"/>.
/// <see cref="Gain"/> is the same math as miniaudio's, used to decide which voices are worth playing.
/// </summary>
public readonly record struct Attenuation(AttenuationModel Model, float MinDistance, float MaxDistance, float Rolloff)
{
    public float Gain(float distance)
    {
        if (Model == AttenuationModel.None || MinDistance >= MaxDistance)
            return 1f;
        var clamped = Math.Clamp(distance, MinDistance, MaxDistance);
        var gain = Model switch
        {
            AttenuationModel.Inverse => MinDistance / (MinDistance + Rolloff * (clamped - MinDistance)),
            AttenuationModel.Linear => 1f - Rolloff * (clamped - MinDistance) / (MaxDistance - MinDistance),
            _ => MathF.Pow(clamped / MinDistance, -Rolloff),
        };
        return Math.Clamp(gain, 0f, 1f);
    }
}

/// <summary>
/// Where a voice is and what stands between it and the listener. <see cref="Occlusion"/> (0 = free, 1 = fully blocked) is
/// measured with rays by <see cref="AudioSystem"/>; backends with <see cref="AudioFeatures.Occlusion"/> muffle by it.
/// </summary>
public readonly record struct VoicePlacement(Vector3 Position, Vector3 Velocity = default, float Occlusion = 0f);

/// <summary>Everything a backend needs to start a voice; random ranges are already resolved.</summary>
/// <param name="StartTime">Frame of the mix at which it starts (<see cref="IAudioBackend.Time"/>), so that several start as one; 0 = at once.</param>
public readonly record struct VoiceSettings(AudioBus Bus, float Volume, float Pitch, bool Loop, Attenuation Attenuation, float Doppler, long StartTime = 0);

/// <summary>What a voice fully behind walls keeps: frequencies below <see cref="Cutoff"/> (Hz) and <see cref="Volume"/> of its loudness; it changes over <see cref="FadeSeconds"/>.</summary>
public readonly record struct OcclusionSettings(float Cutoff, float Volume, float FadeSeconds);

/// <summary>The ears: right-handed, Y up, as the engine's cameras.</summary>
public readonly record struct AudioListener(Vector3 Position, Vector3 Forward, Vector3 Up, Vector3 Velocity);

/// <summary>Room reverb. <see cref="Wet"/> 0..1, <see cref="Decay"/> seconds to fall by 60 dB, <see cref="Damping"/> 0..0.95 (how fast the treble dies), <see cref="PreDelay"/> seconds.</summary>
public readonly record struct ReverbSettings(float Wet, float Decay, float Damping, float PreDelay)
{
    /// <summary>No reverb; the decay is only a resting value for the backend.</summary>
    public static ReverbSettings Off { get; } = new(0f, 1f, 0.3f, 0f);
}

/// <summary>Distinct repeats. <see cref="Mix"/> 0..1 is the first repeat's level, <see cref="Delay"/> seconds between repeats, <see cref="Decay"/> 0..0.95 the level ratio from one repeat to the next.</summary>
public readonly record struct EchoSettings(float Mix, float Delay, float Decay)
{
    public static EchoSettings Off { get; } = new(0f, 0f, 0f);
}

/// <summary>Optional abilities of a backend; the engine never requires them.</summary>
[Flags]
public enum AudioFeatures
{
    None = 0,

    /// <summary>The backend makes sound (or, offline, samples). The null backend does not.</summary>
    Output = 1,

    /// <summary>Reads <see cref="VoicePlacement.Occlusion"/>.</summary>
    Occlusion = 2,

    /// <summary>Head-related filtering instead of left/right panning (Steam Audio, middleware). No backend yet.</summary>
    Hrtf = 4,
}

/// <summary>A sound loaded into a backend; default is "none".</summary>
public readonly record struct SampleHandle(nint Value)
{
    public bool IsValid => Value != 0;
}

/// <summary>A playing voice of a backend; default is "none" (the backend did not start one).</summary>
public readonly record struct VoiceHandle(nint Value)
{
    public bool IsValid => Value != 0;
}
