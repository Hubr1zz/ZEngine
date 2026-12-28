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
        SourceNames = [.. Sources.Select(source => source.Name)];
    }

    public static AudioScene Empty { get; } = new([], [], []);

    /// <summary>Highest priority first.</summary>
    public ImmutableArray<ReverbZone> Reverbs { get; }

    /// <summary>Highest priority first.</summary>
    public ImmutableArray<EchoZone> Echoes { get; }

    public ImmutableArray<SoundSource> Sources { get; }

    /// <summary>Every source of the whole scene, those of regions that are not heard included: what the game may name.</summary>
    public ImmutableArray<string> SourceNames { get; init; }

    /// <summary>What the region around the listener says.</summary>
    public RegionSound Region { get; init; } = RegionSound.Default;

    public bool IsEmpty => Reverbs.IsEmpty && Echoes.IsEmpty && Sources.IsEmpty;

    /// <summary>At least one echo zone has to be measured (<see cref="AudioSystem.SetScene"/>).</summary>
    public bool HasAutomaticEcho => Echoes.Any(zone => zone.Automatic);

    /// <summary>Reads <see cref="ReverbZoneComponent"/>, <see cref="EchoZoneComponent"/> and <see cref="SoundSourceComponent"/>.</summary>
    /// <param name="takes">Entities to read; null: all. Sources that move are always read.</param>
    /// <param name="region">What the region around the listener says; null: nothing.</param>
    public static AudioScene From(ComposedScene scene, Func<ComposedEntity, bool>? takes = null, RegionSound? region = null)
    {
        var reverbs = scene.Each<ReverbZoneComponent>().Where(zone => takes?.Invoke(zone.Entity) != false).Select(zone => new ReverbZone(zone.Entity.Name, VolumeOf(zone.Entity, zone.Component.Size, zone.Component.Fade, zone.Component.Priority), zone.Component.Settings));
        var echoes = scene.Each<EchoZoneComponent>().Where(zone => takes?.Invoke(zone.Entity) != false).Select(zone => new EchoZone(zone.Entity.Name, VolumeOf(zone.Entity, zone.Component.Size, zone.Component.Fade, zone.Component.Priority), zone.Component.Automatic, EchoOf(zone.Component)));
        // A source without a sound yet (just placed) is silent.
        var sources = scene.Each<SoundSourceComponent>().Where(source => source.Component.Sound.Length > 0 && (IsCarried(source.Entity) || takes?.Invoke(source.Entity) != false)).Select(source => SourceOf(source.Entity, source.Component));
        return new AudioScene(reverbs, echoes, sources) { SourceNames = [.. scene.Each<SoundSourceComponent>().Select(source => source.Entity.Name)], Region = region ?? RegionSound.Default };
    }

    private static SoundSource SourceOf(ComposedEntity entity, in SoundSourceComponent source) => new(entity.Name, Path.GetFileNameWithoutExtension(source.Sound), entity.World.Translation) { On = source.On, Volume = source.Volume, FollowsRain = source.FollowsRain, Moves = IsCarried(entity), IsOnCreature = entity.Source.Has("creature") };

    // By name: the components belong to the simulation and the renderer.
    private static bool IsCarried(ComposedEntity entity) => entity.Source.Has("creature") || entity.Source.Has("movable");

    public bool Equals(AudioScene? other) => other != null && Region == other.Region && Reverbs.AsSpan().SequenceEqual(other.Reverbs.AsSpan()) && Echoes.AsSpan().SequenceEqual(other.Echoes.AsSpan()) && Sources.AsSpan().SequenceEqual(other.Sources.AsSpan());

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
/// (<c>audio.event.&lt;event&gt; = &lt;sound&gt;</c>). Three groups may be left out as a whole: <see cref="Occlusion"/>,
/// <see cref="Rain"/> and <see cref="Track"/>.
/// </summary>
public sealed record AudioMix(float Master, float Music, float Ambient, float Effects, float Interface, IReadOnlyDictionary<string, string> Events)
{
    private const string EventPrefix = "audio.event.";
    private const string VolumePrefix = "audio.volume.";
    private const string OcclusionPrefix = "audio.occlusion.";
    private const string RainPrefix = "audio.rain.";
    private const string MusicKey = "audio.music";

    /// <summary>How walls muffle (<c>audio.occlusion.*</c>); null: they do not.</summary>
    public OcclusionSettings? Occlusion { get; init; }

    /// <summary>The sound of the rain (<c>audio.rain.*</c>); null: none.</summary>
    public RainMix? Rain { get; init; }

    /// <summary>The track of regions that name none (<c>audio.music</c>); empty: no music there.</summary>
    public string Track { get; init; } = "";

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
        var mix = new AudioMix(Volume("master"), Volume("music"), Volume("ambient"), Volume("effects"), Volume("interface"), events)
        {
            Occlusion = Has(OcclusionPrefix) ? new OcclusionSettings(source.GetFloat(OcclusionPrefix + "cutoff", 20f, 20000f), source.GetFloat(OcclusionPrefix + "volume", 0f, 1f), source.GetFloat(OcclusionPrefix + "fade_seconds", 0.01f, 10f)) : null,
            Rain = Has(RainPrefix) ? new RainMix(source.GetString(RainPrefix + "open"), source.GetString(RainPrefix + "roof"), source.GetFloat(RainPrefix + "curve", 0.1f, 4f), source.GetFloat(RainPrefix + "fade_seconds", 0.01f, 30f)) : null,
            Track = source.Keys.Contains(MusicKey) ? source.GetString(MusicKey) : "",
        };
        source.EnsureAllRead();
        return mix;

        bool Has(string group) => source.Keys.Any(key => key.StartsWith(group, StringComparison.Ordinal));

        float Volume(string name) => source.GetFloat(VolumePrefix + name, 0f, 1f);
    }
}

/// <summary>The two loops of the rain, in the open and heard under a roof, and how they follow it: volume = rain ^ <see cref="Curve"/>, and <see cref="FadeSeconds"/> from one to the other.</summary>
public sealed record RainMix(string Open, string Roof, float Curve, float FadeSeconds);
