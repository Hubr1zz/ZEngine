using System.Globalization;

namespace ZEngine.Audio;

/// <summary>A generated test sound: shape, pitch in Hz (unused by noise) and length in seconds.</summary>
public readonly record struct TestSound(string Shape, float Frequency, float Seconds);

/// <summary>
/// Placeholder and test sounds computed in code, so no audio asset is needed. In a .sound file:
/// <c>file = gen:sine 440 1</c> (steady tone, whole cycles, loops seamlessly), <c>gen:noise 2</c> (white noise),
/// <c>gen:ping 900 1</c> (short decaying tone, then silence up to the length), <c>gen:thud 90 0.2</c> (dull knock:
/// falling tone plus a noise burst). Same text, same samples.
/// </summary>
public static class TestSounds
{
    public const string Prefix = "gen:";
    public const int SampleRate = 48000;

    private const float MaxSeconds = 30f;
    private const float PingDecaySeconds = 0.03f;

    public static bool IsGenerated(string file) => file.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParse(string file, out TestSound sound, out string error)
    {
        sound = default;
        error = "must be gen:sine <hz> <seconds>, gen:noise <seconds>, gen:ping <hz> <seconds> or gen:thud <hz> <seconds>";
        var parts = file[Prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0] is not ("sine" or "noise" or "ping" or "thud"))
            return false;
        var noise = parts[0] == "noise";
        if (parts.Length != (noise ? 2 : 3))
            return false;
        var frequency = 0f;
        if (!noise && (!TryNumber(parts[1], out frequency) || frequency is not (>= 20f and <= 20000f)))
            return false;
        if (!TryNumber(parts[^1], out var seconds) || seconds is not (>= 0.001f and <= MaxSeconds))
            return false;
        sound = new TestSound(parts[0], frequency, seconds);
        error = "";
        return true;
    }

    /// <summary>Mono samples at <see cref="SampleRate"/>, peak at most 1.</summary>
    public static float[] Generate(TestSound sound)
    {
        var samples = new float[Math.Max(1, (int)MathF.Round(sound.Seconds * SampleRate))];
        var random = new AudioRandom(1);
        var cycles = Math.Max(1f, MathF.Round(sound.Frequency * samples.Length / SampleRate));
        var phase = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            var time = (float)i / SampleRate;
            samples[i] = sound.Shape switch
            {
                "sine" => 0.5f * (float)Math.Sin(Math.Tau * cycles * i / samples.Length),
                "noise" => random.Range(-0.5f, 0.5f),
                "ping" => (float)Math.Sin(Math.Tau * sound.Frequency * time) * MathF.Exp(-time / PingDecaySeconds),
                _ => Thud(sound, time, ref phase, ref random),
            };
        }
        return samples;
    }

    private static float Thud(TestSound sound, float time, ref double phase, ref AudioRandom random)
    {
        var fade = MathF.Exp(-6f * time / sound.Seconds);
        phase += sound.Frequency * (1.0 + 1.5 * fade) / SampleRate;
        var knock = random.Range(-1f, 1f) * MathF.Exp(-time / 0.004f);
        return 0.7f * fade * (float)Math.Sin(Math.Tau * phase) + 0.3f * knock;
    }

    private static bool TryNumber(string text, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
