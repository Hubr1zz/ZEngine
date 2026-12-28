using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ZEngine.Audio;

/// <summary>
/// The default backend (D28): miniaudio behind the thin native library zaudio.dll. Mixing, spatialization, reverb and
/// echo run in native code on miniaudio's device thread; no managed code runs there, so garbage collection cannot
/// interrupt the sound. Offline it has no device and <see cref="Render"/> pulls the mix on the calling thread: the same
/// calls then always give the same samples (tests, wav export).
/// </summary>
public sealed unsafe class MiniaudioBackend : IAudioBackend
{
    /// <summary>Frames per second of the mix (miniaudio converts to what the device wants).</summary>
    public const int SampleRate = 48000;

    /// <summary>Interleaved left, right.</summary>
    public const int Channels = 2;

    // Above this share of the speed of sound the Doppler ratio runs away to infinity or zero.
    private const float MaxSpeed = 300f;

    private nint _audio;

    private MiniaudioBackend(nint audio, bool offline)
    {
        _audio = audio;
        IsOffline = offline;
        var version = Marshal.PtrToStringUTF8((nint)Native.zaudio_miniaudio_version());
        Name = $"miniaudio {version}, {(offline ? "offline" : DeviceName(audio))}";
    }

    public string Name { get; }

    public AudioFeatures Features => AudioFeatures.Output | AudioFeatures.Occlusion;

    public long Time => (long)Native.zaudio_time(_audio);

    public int MixRate => SampleRate;

    public bool IsOffline { get; }

    /// <summary>Opens the default playback device, or no device when <paramref name="offline"/>. On failure <paramref name="error"/> says why and what to do.</summary>
    public static MiniaudioBackend? TryCreate(bool offline, out string error)
    {
        error = "";
        try
        {
            var abi = Native.zaudio_abi_version();
            if (abi != Native.AbiVersion)
            {
                error = $"zaudio.dll is out of date (interface {abi}, expected {Native.AbiVersion}); run: pwsh tools/build-audio.ps1";
                return null;
            }
            int result;
            var audio = Native.zaudio_create(offline ? 1 : 0, SampleRate, &result);
            if (audio != 0)
                return new MiniaudioBackend(audio, offline);
            error = $"no usable playback device ({ResultText(result)})";
            return null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = "zaudio.dll is missing or not usable; run: pwsh tools/build-audio.ps1";
            return null;
        }
    }

    /// <summary>The device backend, or the null backend (with one line in <paramref name="log"/> saying why) when there is no library or no sound card.</summary>
    public static IAudioBackend CreateOrNull(TextWriter log)
    {
        var backend = TryCreate(false, out var error);
        if (backend != null)
            return backend;
        log.WriteLine($"audio: no sound: {error}");
        return new NullAudioBackend();
    }

    /// <summary>Offline only: mixes the next <paramref name="frames"/>.Length / 2 stereo frames.</summary>
    public void Render(Span<float> frames)
    {
        if (!IsOffline)
            throw new InvalidOperationException("Render needs the offline backend; the device pulls the mix itself");
        fixed (float* data = frames)
            Check(Native.zaudio_read(_audio, data, (uint)(frames.Length / Channels)));
    }

    public SampleHandle CreateSample(ReadOnlySpan<float> frames, int channels, int sampleRate)
    {
        if (frames.Length == 0 || channels < 1 || frames.Length % channels != 0)
            throw new ArgumentException("a sample needs whole, interleaved frames", nameof(frames));
        fixed (float* data = frames)
        {
            var sample = Native.zaudio_sample_create(data, (ulong)(frames.Length / channels), (uint)channels, (uint)sampleRate);
            if (sample == 0)
                throw new OutOfMemoryException("audio sample");
            return new SampleHandle(sample);
        }
    }

    public SampleHandle DecodeSample(ReadOnlySpan<byte> file) => Decode(file, false);

    public SampleHandle StreamSample(ReadOnlySpan<byte> file) => Decode(file, true);

    public long LengthOf(SampleHandle sample) => sample.IsValid ? Describe(sample).Frames : 0;

    private static SampleHandle Decode(ReadOnlySpan<byte> file, bool asItPlays)
    {
        if (file.Length == 0)
            throw new FormatException("the sound file is empty");
        fixed (byte* data = file)
        {
            int result;
            var sample = asItPlays ? Native.zaudio_sample_stream(data, (ulong)file.Length, &result) : Native.zaudio_sample_decode(data, (ulong)file.Length, &result);
            if (sample == 0)
                throw new FormatException($"not a readable wav, flac or mp3 file ({ResultText(result)})");
            return new SampleHandle(sample);
        }
    }

    /// <summary>Length in frames, channel count and rate of a loaded sample.</summary>
    public static (long Frames, int Channels, int SampleRate) Describe(SampleHandle sample)
    {
        ulong frames;
        uint channels, sampleRate;
        Native.zaudio_sample_info(sample.Value, &frames, &channels, &sampleRate);
        return ((long)frames, (int)channels, (int)sampleRate);
    }

    public void ReleaseSample(SampleHandle sample)
    {
        if (sample.IsValid)
            Native.zaudio_sample_release(sample.Value);
    }

    public VoiceHandle Play(SampleHandle sample, in VoiceSettings settings, in VoicePlacement placement)
    {
        if (!sample.IsValid)
            return default;
        var desc = new Native.VoiceDesc
        {
            Position = placement.Position,
            Velocity = Limit(placement.Velocity),
            Volume = settings.Volume,
            Pitch = settings.Pitch,
            MinDistance = settings.Attenuation.MinDistance,
            MaxDistance = settings.Attenuation.MaxDistance,
            Rolloff = settings.Attenuation.Rolloff,
            Doppler = settings.Doppler,
            Bus = (int)settings.Bus,
            Attenuation = (int)settings.Attenuation.Model,
            Loop = settings.Loop ? 1 : 0,
            Occlusion = placement.Occlusion,
            StartTime = (ulong)settings.StartTime,
        };
        return new VoiceHandle(Native.zaudio_voice_play(_audio, sample.Value, &desc));
    }

    public void Place(VoiceHandle voice, in VoicePlacement placement)
    {
        var position = placement.Position;
        var velocity = Limit(placement.Velocity);
        Native.zaudio_voice_move(voice.Value, position.X, position.Y, position.Z, velocity.X, velocity.Y, velocity.Z);
        Native.zaudio_voice_occlude(voice.Value, placement.Occlusion);
    }

    public void SetVolume(VoiceHandle voice, float volume) => Native.zaudio_voice_volume(voice.Value, volume);

    public void Stop(VoiceHandle voice, int fadeMilliseconds) => Native.zaudio_voice_stop(voice.Value, (uint)fadeMilliseconds);

    public bool IsFinished(VoiceHandle voice) => Native.zaudio_voice_finished(voice.Value) != 0;

    public void Free(VoiceHandle voice) => Native.zaudio_voice_free(voice.Value);

    public void SetListener(in AudioListener listener)
    {
        var position = listener.Position;
        var forward = listener.Forward;
        var up = listener.Up;
        var velocity = Limit(listener.Velocity);
        Native.zaudio_set_listener(_audio, &position, &forward, &up, &velocity);
    }

    public void SetMasterVolume(float volume) => Native.zaudio_set_master_volume(_audio, volume);

    public void SetBusVolume(AudioBus bus, float volume) => Native.zaudio_set_bus_volume(_audio, (int)bus, volume);

    public void SetBusPaused(AudioBus bus, bool paused) => Native.zaudio_set_bus_paused(_audio, (int)bus, paused ? 1 : 0);

    public void SetOcclusion(in OcclusionSettings occlusion) => Native.zaudio_set_occlusion(_audio, occlusion.Cutoff, occlusion.Volume);

    public void SetReverb(in ReverbSettings reverb) => Native.zaudio_set_reverb(_audio, reverb.Wet, reverb.Decay, reverb.Damping, reverb.PreDelay);

    public void SetEcho(in EchoSettings echo) => Native.zaudio_set_echo(_audio, echo.Mix, echo.Delay, echo.Decay);

    /// <summary>Every voice must have been freed (<see cref="AudioSystem"/> does).</summary>
    public void Dispose()
    {
        if (_audio == 0)
            return;
        Native.zaudio_destroy(_audio);
        _audio = 0;
    }

    private static Vector3 Limit(Vector3 velocity)
    {
        var speed = velocity.Length();
        if (speed <= MaxSpeed)
            return velocity;
        return velocity * (MaxSpeed / speed);
    }

    private static string DeviceName(nint audio)
    {
        var buffer = stackalloc byte[256];
        Native.zaudio_device_name(audio, buffer, 256);
        return Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(buffer));
    }

    private static string ResultText(int result) => Marshal.PtrToStringUTF8((nint)Native.zaudio_result_text(result)) ?? $"error {result}";

    private static void Check(int result)
    {
        if (result != 0)
            throw new InvalidOperationException($"miniaudio: {ResultText(result)}");
    }
}
