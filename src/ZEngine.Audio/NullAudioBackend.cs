namespace ZEngine.Audio;

/// <summary>Plays nothing: headless runs, machines without a sound card, and builds without zaudio.dll.</summary>
public sealed class NullAudioBackend : IAudioBackend
{
    public string Name => "null (silent)";

    public AudioFeatures Features => AudioFeatures.None;

    public SampleHandle CreateSample(ReadOnlySpan<float> frames, int channels, int sampleRate) => default;

    public SampleHandle DecodeSample(ReadOnlySpan<byte> file) => default;

    public SampleHandle StreamSample(ReadOnlySpan<byte> file) => default;

    public long LengthOf(SampleHandle sample) => 0;

    public long Time => 0;

    public int MixRate => 48000;

    public void ReleaseSample(SampleHandle sample)
    {
    }

    public VoiceHandle Play(SampleHandle sample, in VoiceSettings settings, in VoicePlacement placement) => default;

    public void Place(VoiceHandle voice, in VoicePlacement placement)
    {
    }

    public void SetVolume(VoiceHandle voice, float volume)
    {
    }

    public void Stop(VoiceHandle voice, int fadeMilliseconds)
    {
    }

    public bool IsFinished(VoiceHandle voice) => true;

    public void Free(VoiceHandle voice)
    {
    }

    public void SetListener(in AudioListener listener)
    {
    }

    public void SetMasterVolume(float volume)
    {
    }

    public void SetBusVolume(AudioBus bus, float volume)
    {
    }

    public void SetBusPaused(AudioBus bus, bool paused)
    {
    }

    public void SetOcclusion(in OcclusionSettings occlusion)
    {
    }

    public void SetReverb(in ReverbSettings reverb)
    {
    }

    public void SetEcho(in EchoSettings echo)
    {
    }

    public void Dispose()
    {
    }
}
