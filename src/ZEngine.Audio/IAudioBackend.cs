using System.Numerics;

namespace ZEngine.Audio;

/// <summary>
/// What the engine asks of an audio library: samples, voices placed in space, one listener, four buses, one room effect.
/// The engine keeps everything above that (sound files, events, instance limits, zones) in <see cref="AudioSystem"/>, so
/// another library (FMOD, Wwise) only implements this. How a position becomes left/right (panning, HRTF) is the
/// backend's business; see <see cref="Features"/>. All calls come from one thread. A backend must not run managed code on its audio thread.
/// </summary>
public interface IAudioBackend : IDisposable
{
    /// <summary>Library and device, for logs.</summary>
    string Name { get; }

    AudioFeatures Features { get; }

    /// <summary>Takes interleaved 32-bit samples (copied).</summary>
    SampleHandle CreateSample(ReadOnlySpan<float> frames, int channels, int sampleRate);

    /// <summary>Decodes a whole sound file (wav, flac, mp3). Throws <see cref="FormatException"/> when it cannot.</summary>
    SampleHandle DecodeSample(ReadOnlySpan<byte> file);

    /// <summary>Keeps a sound file as it is and decodes it while it plays: long music would take too much memory decoded. Throws as <see cref="DecodeSample"/>.</summary>
    SampleHandle StreamSample(ReadOnlySpan<byte> file);

    /// <summary>Length of a sample in its own frames; 0 when the backend does not know.</summary>
    long LengthOf(SampleHandle sample);

    /// <summary>Frames mixed so far, <see cref="MixRate"/> a second: the clock of <see cref="VoiceSettings.StartTime"/>.</summary>
    long Time { get; }

    int MixRate { get; }

    /// <summary>Releases the sample; voices already playing it finish normally.</summary>
    void ReleaseSample(SampleHandle sample);

    /// <summary>Starts a voice. An invalid handle means nothing plays (null backend, out of memory).</summary>
    VoiceHandle Play(SampleHandle sample, in VoiceSettings settings, in VoicePlacement placement);

    void Place(VoiceHandle voice, in VoicePlacement placement);

    /// <summary>Changes the volume of a playing voice; the backend glides there within some milliseconds.</summary>
    void SetVolume(VoiceHandle voice, float volume);

    /// <summary>Fades the voice out; it still has to be freed once <see cref="IsFinished"/>.</summary>
    void Stop(VoiceHandle voice, int fadeMilliseconds);

    bool IsFinished(VoiceHandle voice);

    /// <summary>Ends the voice at once if it still plays, and forgets it.</summary>
    void Free(VoiceHandle voice);

    void SetListener(in AudioListener listener);

    void SetMasterVolume(float volume);

    void SetBusVolume(AudioBus bus, float volume);

    /// <summary>A paused bus keeps its voices where they are; reverb and echo tails ring out.</summary>
    void SetBusPaused(AudioBus bus, bool paused);

    /// <summary>What voices blocked by walls sound like (<see cref="VoicePlacement.Occlusion"/>).</summary>
    void SetOcclusion(in OcclusionSettings occlusion);

    /// <summary>The backend glides to the new values, so this may jump without a click.</summary>
    void SetReverb(in ReverbSettings reverb);

    /// <inheritdoc cref="SetReverb"/>
    void SetEcho(in EchoSettings echo);
}

/// <summary>
/// Distance to the nearest surface along a ray, answered by the host from the collision geometry. Used to size automatic
/// echo zones, to tell what stands between a sound and the listener, and whether there is a roof above.
/// </summary>
public interface IAudioRaycast
{
    /// <param name="direction">Unit length.</param>
    bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance);
}
