using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Audio;

/// <summary>What a scene adds to the sound: reverb zones, echo zones, steady sources. Plain data, read from the scene's components (<see cref="From"/>).</summary>
public sealed class AudioScene : IEquatable<AudioScene>
{
    public AudioScene(IEnumerable<ReverbZone> reverbs, IEnumerable<EchoZone> echoes, IEnumerable<SoundSource> sources)
    {
        Reverbs = [.. reverbs.OrderByDescending(zone => zone.Volume.Priority)];
        Echoes = [.. echoes.OrderByDescending(zone => zone.Volume.Priority)];
        Sources = [.. sources];
    }

    public static AudioScene Empty { get; } = new([], [], []);

    /// <summary>Highest priority first.</summary>
    public ImmutableArray<ReverbZone> Reverbs { get; }

    /// <summary>Highest priority first.</summary>
    public ImmutableArray<EchoZone> Echoes { get; }

    public ImmutableArray<SoundSource> Sources { get; }

    public bool IsEmpty => Reverbs.IsEmpty && Echoes.IsEmpty && Sources.IsEmpty;

    /// <summary>At least one echo zone has to be measured (<see cref="AudioSystem.SetScene"/>).</summary>
    public bool HasAutomaticEcho => Echoes.Any(zone => zone.Automatic);

    /// <summary>Reads <see cref="ReverbZoneComponent"/>, <see cref="EchoZoneComponent"/> and <see cref="SoundSourceComponent"/>.</summary>
    /// <param name="takes">Entities to read; null: all.</param>
    public static AudioScene From(ComposedScene scene, Func<ComposedEntity, bool>? takes = null)
    {
        var reverbs = scene.Each<ReverbZoneComponent>().Where(zone => takes?.Invoke(zone.Entity) != false).Select(zone => new ReverbZone(zone.Entity.Name, VolumeOf(zone.Entity, zone.Component.Size, zone.Component.Fade, zone.Component.Priority), zone.Component.Settings));
        var echoes = scene.Each<EchoZoneComponent>().Where(zone => takes?.Invoke(zone.Entity) != false).Select(zone => new EchoZone(zone.Entity.Name, VolumeOf(zone.Entity, zone.Component.Size, zone.Component.Fade, zone.Component.Priority), zone.Component.Automatic, EchoOf(zone.Component)));
        // A source without a sound yet (just placed) is silent.
        var sources = scene.Each<SoundSourceComponent>().Where(source => source.Component.Sound.Length > 0 && takes?.Invoke(source.Entity) != false).Select(source => new SoundSource(source.Entity.Name, Path.GetFileNameWithoutExtension(source.Component.Sound), source.Entity.World.Translation));
        return new AudioScene(reverbs, echoes, sources);
    }

    public bool Equals(AudioScene? other) => other != null && Reverbs.AsSpan().SequenceEqual(other.Reverbs.AsSpan()) && Echoes.AsSpan().SequenceEqual(other.Echoes.AsSpan()) && Sources.AsSpan().SequenceEqual(other.Sources.AsSpan());

    public override bool Equals(object? obj) => Equals(obj as AudioScene);

    public override int GetHashCode() => HashCode.Combine(Reverbs.Length, Echoes.Length, Sources.Length);

    private static EchoSettings EchoOf(in EchoZoneComponent zone) => zone.Automatic ? EchoSettings.Off : new EchoSettings(zone.Mix, zone.Delay, zone.Decay);

    private static ZoneVolume VolumeOf(ComposedEntity entity, Vector3 size, float fade, int priority)
    {
        var rotation = Quaternion.CreateFromRotationMatrix(SceneTransform.WithoutScale(entity.World));
        return new ZoneVolume(entity.World.Translation, size, fade, priority) { Rotation = rotation };
    }
}

/// <summary>
/// The global mix, <c>audio/mix.params</c> in the game's asset folder: master and bus volumes, and which sound each event plays
/// (<c>audio.event.&lt;event&gt; = &lt;sound&gt;</c>).
/// </summary>
public sealed record AudioMix(float Master, float Music, float Ambient, float Effects, float Interface, IReadOnlyDictionary<string, string> Events)
{
    private const string EventPrefix = "audio.event.";
    private const string VolumePrefix = "audio.volume.";

    public static AudioMix Default { get; } = new(1f, 1f, 1f, 1f, 1f, new Dictionary<string, string>());

    /// <summary>Throws <see cref="FormatException"/> with <paramref name="path"/> and the line.</summary>
    public static AudioMix Parse(string path, string text)
    {
        var source = new AudioText(path, text);
        var events = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in source.Keys)
        {
            if (key.StartsWith(EventPrefix, StringComparison.Ordinal))
                events.Add(key[EventPrefix.Length..], source.GetString(key));
        }
        var mix = new AudioMix(Volume("master"), Volume("music"), Volume("ambient"), Volume("effects"), Volume("interface"), events);
        source.EnsureAllRead();
        return mix;

        float Volume(string name) => source.GetFloat(VolumePrefix + name, 0f, 1f);
    }
}
