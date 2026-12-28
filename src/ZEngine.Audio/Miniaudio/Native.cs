using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Audio;

/// <summary>Functions of <c>c/zaudio.c</c> (zaudio.dll, built by tools/build-audio.ps1).</summary>
internal static unsafe partial class Native
{
    /// <summary>Must equal ZA_ABI_VERSION in zaudio.c; raise both on any change to a signature or struct.</summary>
    public const int AbiVersion = 2;

    private const string Library = "zaudio";

    /// <summary>Mirror of za_voice_desc.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VoiceDesc
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public float Volume;
        public float Pitch;
        public float MinDistance;
        public float MaxDistance;
        public float Rolloff;
        public float Doppler;
        public int Bus;
        public int Attenuation;
        public int Loop;
        public float Occlusion;
        public ulong StartTime;
    }

    [LibraryImport(Library)]
    public static partial int zaudio_abi_version();

    [LibraryImport(Library)]
    public static partial byte* zaudio_miniaudio_version();

    [LibraryImport(Library)]
    public static partial byte* zaudio_result_text(int result);

    [LibraryImport(Library)]
    public static partial nint zaudio_create(int offline, uint sampleRate, int* result);

    [LibraryImport(Library)]
    public static partial void zaudio_destroy(nint audio);

    [LibraryImport(Library)]
    public static partial void zaudio_device_name(nint audio, byte* buffer, int capacity);

    [LibraryImport(Library)]
    public static partial int zaudio_read(nint audio, float* frames, uint frameCount);

    [LibraryImport(Library)]
    public static partial nint zaudio_sample_create(float* frames, ulong frameCount, uint channels, uint sampleRate);

    [LibraryImport(Library)]
    public static partial nint zaudio_sample_decode(byte* data, ulong size, int* result);

    [LibraryImport(Library)]
    public static partial nint zaudio_sample_stream(byte* data, ulong size, int* result);

    [LibraryImport(Library)]
    public static partial void zaudio_sample_info(nint sample, ulong* frameCount, uint* channels, uint* sampleRate);

    [LibraryImport(Library)]
    public static partial void zaudio_sample_release(nint sample);

    [LibraryImport(Library)]
    public static partial nint zaudio_voice_play(nint audio, nint sample, VoiceDesc* desc);

    [LibraryImport(Library)]
    public static partial void zaudio_voice_move(nint voice, float px, float py, float pz, float vx, float vy, float vz);

    [LibraryImport(Library)]
    public static partial void zaudio_voice_volume(nint voice, float volume);

    [LibraryImport(Library)]
    public static partial void zaudio_voice_occlude(nint voice, float blocked);

    [LibraryImport(Library)]
    public static partial ulong zaudio_time(nint audio);

    [LibraryImport(Library)]
    public static partial void zaudio_voice_stop(nint voice, uint fadeMilliseconds);

    [LibraryImport(Library)]
    public static partial int zaudio_voice_finished(nint voice);

    [LibraryImport(Library)]
    public static partial void zaudio_voice_free(nint voice);

    [LibraryImport(Library)]
    public static partial void zaudio_set_listener(nint audio, Vector3* position, Vector3* forward, Vector3* up, Vector3* velocity);

    [LibraryImport(Library)]
    public static partial void zaudio_set_master_volume(nint audio, float volume);

    [LibraryImport(Library)]
    public static partial void zaudio_set_bus_volume(nint audio, int bus, float volume);

    [LibraryImport(Library)]
    public static partial void zaudio_set_bus_paused(nint audio, int bus, int paused);

    [LibraryImport(Library)]
    public static partial void zaudio_set_occlusion(nint audio, float cutoff, float volume);

    [LibraryImport(Library)]
    public static partial void zaudio_set_reverb(nint audio, float wet, float decay, float damping, float preDelay);

    [LibraryImport(Library)]
    public static partial void zaudio_set_echo(nint audio, float mix, float delay, float decay);
}
