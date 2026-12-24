using System.Numerics;
using ZEngine.Audio;

namespace ZEngine.Tests;

/// <summary>A test that mixes real samples. Skipped (and shown as skipped) without zaudio.dll, which is not committed.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MiniaudioFactAttribute : FactAttribute
{
    private static readonly string _problem = Probe();

    public MiniaudioFactAttribute()
    {
        if (_problem.Length > 0)
            Skip = _problem;
    }

    private static string Probe()
    {
        using var backend = MiniaudioBackend.TryCreate(true, out var error);
        return error;
    }
}

/// <summary>An <see cref="AudioSystem"/> on the offline miniaudio backend with .sound files in a temporary folder. Also compiled into the Proto tests.</summary>
internal sealed class OfflineAudio : IDisposable
{
    public const float Step = 1f / 60f;

    private readonly float[] _block = new float[MiniaudioBackend.SampleRate / 60 * MiniaudioBackend.Channels];

    /// <param name="sounds">Name and text of each .sound file.</param>
    public OfflineAudio(params (string Name, string Text)[] sounds)
    {
        Folder = Directory.CreateTempSubdirectory("zengine-audio-").FullName;
        foreach (var (name, text) in sounds)
            File.WriteAllText(Path.Combine(Folder, name + ".sound"), text);
        Backend = MiniaudioBackend.TryCreate(true, out var error) ?? throw new InvalidOperationException(error);
        Bank = new SoundBank(Backend, Folder, Log);
        System = new AudioSystem(Backend, Bank, Log);
    }

    public string Folder { get; }

    public StringWriter Log { get; } = new();

    public MiniaudioBackend Backend { get; }

    public SoundBank Bank { get; }

    public AudioSystem System { get; }

    public Vector3 Listener { get; set; }

    public Vector3 Forward { get; set; } = -Vector3.UnitZ;

    /// <summary>One 60 Hz frame: update, then mix 800 stereo frames. The span is reused by the next call.</summary>
    public ReadOnlySpan<float> Frame()
    {
        System.Update(Listener, Forward, Vector3.UnitY, Step);
        Backend.Render(_block);
        return _block;
    }

    /// <summary>Mixes whole frames covering <paramref name="seconds"/>.</summary>
    public float[] Run(float seconds)
    {
        var frames = (int)MathF.Round(seconds / Step);
        var mix = new float[frames * _block.Length];
        for (var i = 0; i < frames; i++)
            Frame().CopyTo(mix.AsSpan(i * _block.Length));
        return mix;
    }

    public void Dispose()
    {
        System.Dispose();
        Bank.Dispose();
        Backend.Dispose();
        Directory.Delete(Folder, true);
    }

    /// <summary>A complete .sound text; <paramref name="changes"/> are <c>key = value</c> lines that replace the defaults.</summary>
    public static string Sound(string file, params string[] changes)
    {
        var lines = new List<string> { $"file = {file}", "bus = effects", "volume_min = 1", "volume_max = 1", "pitch_min = 1", "pitch_max = 1", "attenuation = inverse", "distance_min = 1", "distance_max = 100", "rolloff = 1", "doppler = 0", "loop = 0", "max_instances = 8" };
        foreach (var change in changes)
        {
            var key = change[..(change.IndexOf('=') + 1)];
            lines[lines.FindIndex(line => line.StartsWith(key, StringComparison.Ordinal))] = change;
        }
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>RMS of one channel between two times.</summary>
    public static float Rms(ReadOnlySpan<float> mix, int channel, float from, float to)
    {
        var sum = 0.0;
        var first = (int)(from * MiniaudioBackend.SampleRate);
        var last = Math.Min((int)(to * MiniaudioBackend.SampleRate), mix.Length / 2);
        for (var i = first; i < last; i++)
            sum += mix[i * 2 + channel] * (double)mix[i * 2 + channel];
        return (float)Math.Sqrt(sum / Math.Max(1, last - first));
    }

    /// <summary>Frequency of a clean tone in the left channel, from its rising zero crossings.</summary>
    public static float Pitch(ReadOnlySpan<float> mix, float from, float to)
    {
        var first = -1;
        var last = 0;
        var periods = -1;
        for (var i = (int)(from * MiniaudioBackend.SampleRate); i < (int)(to * MiniaudioBackend.SampleRate); i++)
        {
            if (!(mix[i * 2 - 2] < 0f && mix[i * 2] >= 0f))
                continue;
            if (first < 0)
                first = i;
            last = i;
            periods++;
        }
        return periods * (float)MiniaudioBackend.SampleRate / (last - first);
    }
}
