namespace ZEngine.Audio;

/// <summary>
/// One <c>.sound</c> file: what plays and how. Every key must be present (a value an agent changes always shows in the
/// diff), unknown keys are errors. <see cref="File"/> is a path next to the .sound file, or <c>gen:...</c>, a generated
/// test sound (<see cref="TestSounds"/>).
/// </summary>
public sealed record SoundDefinition
{
    /// <summary>Upper bound of <see cref="MaxInstances"/>.</summary>
    public const int InstanceLimit = 64;

    private static readonly string[] _buses = ["music", "ambient", "effects", "interface"];
    private static readonly string[] _models = ["none", "inverse", "linear", "exponential"];

    public required string File { get; init; }

    public required AudioBus Bus { get; init; }

    public required float VolumeMin { get; init; }

    public required float VolumeMax { get; init; }

    public required float PitchMin { get; init; }

    public required float PitchMax { get; init; }

    public required Attenuation Attenuation { get; init; }

    /// <summary>Strength of the Doppler shift: 0 none, 1 physical.</summary>
    public required float Doppler { get; init; }

    public required bool Loop { get; init; }

    /// <summary>At most this many voices of the sound at once; past it the least audible one gives way.</summary>
    public required int MaxInstances { get; init; }

    /// <summary>Parses the text of a .sound file; throws <see cref="FormatException"/> with <paramref name="path"/> and the line.</summary>
    public static SoundDefinition Parse(string path, string text) => Read(new AudioText(path, text));

    internal static SoundDefinition Read(AudioText source)
    {
        var file = source.GetString("file");
        if (TestSounds.IsGenerated(file) && !TestSounds.TryParse(file, out _, out var problem))
            throw source.Error("file", problem);
        var volumeMin = source.GetFloat("volume_min", 0f, 1f);
        var pitchMin = source.GetFloat("pitch_min", 0.1f, 8f);
        var definition = new SoundDefinition
        {
            File = file,
            Bus = (AudioBus)source.GetName("bus", _buses),
            VolumeMin = volumeMin,
            VolumeMax = source.GetFloat("volume_max", volumeMin, 1f),
            PitchMin = pitchMin,
            PitchMax = source.GetFloat("pitch_max", pitchMin, 8f),
            Attenuation = ReadAttenuation(source),
            Doppler = source.GetFloat("doppler", 0f, 4f),
            Loop = source.GetFlag("loop"),
            MaxInstances = source.GetInt("max_instances", 1, InstanceLimit),
        };
        source.EnsureAllRead();
        return definition;
    }

    private static Attenuation ReadAttenuation(AudioText source)
    {
        var model = (AttenuationModel)source.GetName("attenuation", _models);
        var min = source.GetFloat("distance_min", 0.01f, 10000f);
        return new Attenuation(model, min, source.GetFloat("distance_max", min, 10000f), source.GetFloat("rolloff", 0f, 16f));
    }
}
