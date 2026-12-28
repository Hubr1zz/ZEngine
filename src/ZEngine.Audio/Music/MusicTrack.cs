namespace ZEngine.Audio;

/// <summary>
/// One layer of a track: a loop whose volume follows a situation. It is silent at <see cref="From"/> and full at
/// <see cref="Full"/>; with <see cref="From"/> above <see cref="Full"/> it gives way as the situation grows.
/// </summary>
/// <param name="Situation">Id the game tells the strength of, or null: always full.</param>
public sealed record MusicLayer(string Name, string Sound, string? Situation, float From, float Full)
{
    /// <summary>Volume 0..1 at strength <paramref name="level"/> of the situation.</summary>
    public float VolumeAt(float level) => Situation == null ? 1f : Math.Clamp((level - From) / (Full - From), 0f, 1f);

    internal VoiceId Voice { get; set; }

    internal float Gain { get; set; }
}

/// <summary>A <c>.music</c> file (docs/音频.md 9.5): layers that play as one and are only made louder and quieter.</summary>
public sealed record MusicTrack(string Name, float FadeInSeconds, float FadeOutSeconds, IReadOnlyList<MusicLayer> Layers)
{
    /// <summary>In place of a region's track: that of the mix (<see cref="AudioMix.Track"/>).</summary>
    public const string Default = "default";

    /// <summary>In place of a track: no music. In a scene the same as the empty text.</summary>
    public const string None = "none";

    /// <summary>As the situation of a layer: whatever the game says.</summary>
    public const string Always = "always";

    public const int MaxLayers = 8;

    private const string LayerPrefix = "layer.";

    /// <summary>Throws <see cref="FormatException"/> with <paramref name="path"/> and the line.</summary>
    public static MusicTrack Parse(string path, string text)
    {
        var source = new AudioText(path, text);
        var layers = new List<MusicLayer>();
        foreach (var key in source.Keys)
        {
            if (!key.StartsWith(LayerPrefix, StringComparison.Ordinal))
                continue;
            var name = key[LayerPrefix.Length..].Split('.')[0];
            if (layers.All(layer => layer.Name != name))
                layers.Add(ReadLayer(source, name));
        }
        if (layers.Count is 0 or > MaxLayers)
            throw new FormatException($"{path}: a track has 1 to {MaxLayers} layers (layer.<name>.sound = ...), this one {layers.Count}");
        var track = new MusicTrack(Path.GetFileNameWithoutExtension(path), source.GetFloat("fade_in_seconds", 0.01f, 120f), source.GetFloat("fade_out_seconds", 0.01f, 120f), layers);
        source.EnsureAllRead();
        return track;
    }

    private static MusicLayer ReadLayer(AudioText source, string name)
    {
        var prefix = LayerPrefix + name + ".";
        var sound = source.GetString(prefix + "sound");
        var situation = source.GetString(prefix + "situation");
        if (situation == Always)
            return new MusicLayer(name, sound, null, 0f, 1f);
        var from = source.GetFloat(prefix + "from", 0f, 1f);
        var full = source.GetFloat(prefix + "full", 0f, 1f);
        if (from == full)
            throw source.Error(prefix + "full", "must differ from 'from'");
        return new MusicLayer(name, sound, situation, from, full);
    }
}
