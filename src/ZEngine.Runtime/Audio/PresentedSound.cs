using System.Numerics;
using System.Runtime.InteropServices;
using Roslyn.Utilities;
using ZEngine.Audio;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// What lasts in the sound of a world, as told after a tick: how the scene's sources are, sounds kept up by the game, the
/// strength of situations. To it comes what the engine reads from the state by itself, without the game: sources go along
/// with the creature or thing they are on, the rain, and the solids that muffle. Only reads the world.
/// </summary>
internal sealed class PresentedSound(TextWriter log)
{
    private const int MaxSounds = 64;

    /// <summary>Faster than this (m/s) it did not move there: no Doppler.</summary>
    private const float MaxSpeed = 60f;

    private struct SourceEntry
    {
        public string Entity;
        public string Name;
        public bool? On;
        public float Volume;

        /// <summary>It is on something that moves; where that is as of <see cref="PlacedAt"/>.</summary>
        public bool Moves;
        public bool IsOnCreature;
        public bool IsGone;
        public Vector3? Position;
        public Vector3 Velocity;
        public long PlacedAt;
        public long Asked;
    }

    private struct Kept
    {
        public string Id;
        public int Number;
        public VoiceId Voice;
        public Vector3 Position;
        public Vector3 Velocity;
        public float Volume;
        public long PlacedAt;
        public long Asked;
    }

    private readonly record struct Situation(string Id, long Asked);

    private readonly Dictionary<string, int> _sourceOf = new(StringComparer.Ordinal);
    private readonly List<SourceEntry> _sources = [];
    private readonly Kept[] _kept = new Kept[MaxSounds];
    private readonly List<Situation> _situations = [];
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private AudioSystem? _audio;
    private World? _world;
    private int _keptCount;
    private int _sceneVersion = -1;
    private long _asked;
    private long _tick;
    private float _tickSeconds;

    public AudioSystem? Audio
    {
        get => _audio;
        set
        {
            if (ReferenceEquals(value, _audio))
                return;
            for (var i = 0; i < _keptCount; i++)
                _audio!.Stop(_kept[i].Voice);
            _audio?.ClearWorld();
            _audio = value;
            _keptCount = 0;
            _sourceOf.Clear();
            _sources.Clear();
            _situations.Clear();
            _world = null;
            _sceneVersion = -1;
        }
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Begin(World world)
    {
        _asked++;
        if (_audio == null)
            return;
        _tick = world.Tick;
        _tickSeconds = world.TickSeconds;
        if (!ReferenceEquals(world, _world))
            Connect(world);
        if (_audio.SceneVersion != _sceneVersion)
            FindMoving();
        _audio.Rain = world.Get<WeatherField>()?.Weather.Rain ?? 0f;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Source(string entity, in SourceChange change)
    {
        if (!float.IsFinite(change.Volume))
            ThrowBad(entity, change.Volume);
        if (_audio == null)
            return;
        ref var source = ref Of(entity);
        source.On = change.On;
        source.Volume = Math.Clamp(change.Volume, 0f, 1f);
        source.Asked = _asked;
    }

    /// <summary>The game moved a thing; a source on it goes along.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Moved(string entity, Vector3 position, bool isJump)
    {
        if (_audio == null || !_sourceOf.TryGetValue(entity, out var index))
            return;
        ref var source = ref CollectionsMarshal.AsSpan(_sources)[index];
        if (source.Moves && !source.IsOnCreature)
            Put(ref source, position, isJump);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Sound(string id, int number, Vector3 position, float volume)
    {
        if (!float.IsFinite(volume))
            ThrowBad(id, volume);
        if (_audio == null)
            return;
        var index = 0;
        while (index < _keptCount && (_kept[index].Number != number || _kept[index].Id != id))
            index++;
        if (index == MaxSounds)
        {
            if (_reported.Add("sounds"))
                WarnTooMany(id);
            return;
        }
        ref var kept = ref _kept[index];
        if (index == _keptCount)
        {
            kept = new Kept { Id = id, Number = number, PlacedAt = -1 };
            _keptCount++;
        }
        kept.Velocity = VelocityTo(position, kept.Position, kept.PlacedAt, kept.Velocity);
        kept.Position = position;
        kept.PlacedAt = _tick;
        kept.Volume = Math.Clamp(volume, 0f, 1f);
        kept.Asked = _asked;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Music(string situation, float level)
    {
        if (!float.IsFinite(level))
            ThrowBad(situation, level);
        if (_audio == null)
            return;
        if (!_audio.HasSituation(situation) && _reported.Add(situation))
            log.WriteLine($"present: no music listens to '{situation}': add a layer with layer.<name>.situation = {situation} to a file in {AudioHost.Folder}/music");
        _audio.SetSituation(situation, level);
        var index = 0;
        while (index < _situations.Count && _situations[index].Id != situation)
            index++;
        if (index == _situations.Count)
            _situations.Add(default);
        _situations[index] = new Situation(situation, _asked);
    }

    /// <summary>Everything was told: what was left out is as the texts say again, and the audio hears it all.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void End(World world, bool isLive)
    {
        if (_audio == null)
            return;
        var field = world.Get<CreatureField>();
        foreach (ref var source in CollectionsMarshal.AsSpan(_sources))
        {
            if (source.Asked != _asked)
                (source.On, source.Volume) = (null, 1f);
            if (source.IsOnCreature && field != null)
                Follow(ref source, field);
            // Not a tick later: it stands still as far as anyone knows.
            if (!isLive || source.PlacedAt != _tick)
                source.Velocity = Vector3.Zero;
            _audio.ChangeSource(source.Name, new SourceState(source.On, source.Volume, source.Position, source.Velocity, source.IsGone));
        }
        for (var i = _keptCount - 1; i >= 0; i--)
        {
            if (_kept[i].Asked == _asked)
            {
                KeepUp(ref _kept[i]);
                continue;
            }
            _audio.Stop(_kept[i].Voice);
            _kept[i] = _kept[--_keptCount];
        }
        for (var i = 0; i < _situations.Count; i++)
        {
            if (_situations[i].Asked != _asked)
                _audio.SetSituation(_situations[i].Id, 0f);
        }
    }

    private void Connect(World world)
    {
        _world = world;
        // Meshes would be too slow for this: without solids there are no walls.
        if (world.Get<WorldStream>() is { } stream)
            _audio!.Walls = new SurfaceRaycast(stream);
        else if (world.Get<CreatureField>() is { } field)
            _audio!.Walls = new SurfaceRaycast(field.Collision.CreateQuery());
        else
            _audio!.Walls = null;
    }

    private void FindMoving()
    {
        _sceneVersion = _audio!.SceneVersion;
        foreach (var source in _audio.Sources)
        {
            if (!source.Moves)
                continue;
            ref var known = ref Of("entity." + source.Name);
            known.Moves = true;
            known.IsOnCreature = source.IsOnCreature;
        }
    }

    private ref SourceEntry Of(string entity)
    {
        if (!_sourceOf.TryGetValue(entity, out var index))
        {
            index = _sources.Count;
            _sourceOf.Add(entity, index);
            _sources.Add(new SourceEntry { Entity = entity, Name = entity.StartsWith("entity.", StringComparison.Ordinal) ? entity["entity.".Length..] : entity, Volume = 1f, PlacedAt = -1 });
        }
        return ref CollectionsMarshal.AsSpan(_sources)[index];
    }

    private void Follow(ref SourceEntry source, CreatureField field)
    {
        var creature = field.Find(source.Entity);
        Creature? body = null;
        source.IsGone = creature.IsNone || !field.IsEntity(creature) || !field.TryGet(creature, out body);
        if (body != null)
            Put(ref source, body.Center, false);
    }

    private void Put(ref SourceEntry source, Vector3 position, bool isJump)
    {
        source.Velocity = isJump ? Vector3.Zero : VelocityTo(position, source.Position ?? position, source.PlacedAt, source.Velocity);
        source.Position = position;
        source.PlacedAt = _tick;
    }

    private Vector3 VelocityTo(Vector3 position, Vector3 before, long placedAt, Vector3 velocity)
    {
        // Asked again about the same tick.
        if (placedAt == _tick)
            return velocity;
        if (placedAt != _tick - 1)
            return Vector3.Zero;
        var moved = (position - before) / _tickSeconds;
        return moved.Length() > MaxSpeed ? Vector3.Zero : moved;
    }

    private void KeepUp(ref Kept kept)
    {
        if (_audio!.SoundOf(kept.Id) is not { } name)
        {
            if (_reported.Add(kept.Id))
                log.WriteLine($"present: sound '{kept.Id}' has no sound: add audio.event.{kept.Id} = <sound> to {AudioHost.Folder}/mix.params");
            return;
        }
        var placement = new VoicePlacement(kept.Position, kept.Velocity);
        if (!_audio.IsPlaying(kept.Voice))
        {
            kept.Voice = _audio.PlayLoop(name, kept.Number, placement, kept.Volume);
            return;
        }
        if (_audio.IsOutOfReach(name, kept.Position, true))
        {
            _audio.Stop(kept.Voice);
            return;
        }
        _audio.Place(kept.Voice, placement);
        _audio.SetGain(kept.Voice, kept.Volume);
    }

    private void WarnTooMany(string id) => log.WriteLine($"present: warning: more than {MaxSounds} sounds kept up at a time (at '{id}'); the rest is not heard");

    private static void ThrowBad(string what, float value) => throw new ArgumentException($"{what}: {value} is no volume");
}
