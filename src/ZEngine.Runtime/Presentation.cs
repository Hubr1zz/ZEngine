using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Audio;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Runtime;

/// <summary>An event a game or the engine presented, as <see cref="Presentation"/> remembers it for tools.</summary>
/// <param name="Sound">What the audio made of it; null when no audio is connected.</param>
/// <param name="IsDropped">Over <see cref="Presentation.MaxEventsPerTick"/>: it went nowhere.</param>
public readonly record struct PresentedEvent(long Tick, string Id, Vector3 Position, float Strength, int Source, PostResult? Sound, bool IsDropped);

/// <param name="Name">The emitter's name in the renderer: the entity's.</param>
/// <param name="Asked">The last time the game was asked in which it told of this one.</param>
internal readonly record struct EmitterEntry(string Entity, string Name, float Share, long Asked);

/// <summary>
/// Takes what a game shows of its world (<see cref="IGame.Present"/>, docs/表现通道设计.md) and hands it on: events to the
/// audio (<see cref="Audio"/>), lasting sounds and music as well (<see cref="PresentedSound"/>), lamps and movable things to the picture of a streamed world, particle emitters to the
/// renderer. A single scene and a streamed world use the same one; what has no receiver is reported once and ignored. It
/// also adds what the engine derives from the state by itself (footsteps, <see cref="CreatureSounds"/>).
/// <see cref="AfterTick"/> after every tick, <see cref="Frame"/> once per frame; a steady tick allocates nothing. The last
/// events stay readable for tools (<see cref="Recent"/>).
/// </summary>
public sealed class Presentation : IPresentation
{
    /// <summary>Events of one tick beyond this many are dropped (counted in <see cref="Dropped"/>, reported once): a game gone wrong must not cost the frame.</summary>
    public const int MaxEventsPerTick = 256;

    /// <summary>How many events <see cref="Recent"/> can give.</summary>
    public const int RecentCapacity = 256;

    private readonly IGame _game;
    private readonly StreamSession? _stream;
    private readonly TextWriter _log;
    private readonly PresentedEvent[] _recent = new PresentedEvent[RecentCapacity];
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    /// <summary>Every emitter the game ever changed, by entity id; one it stopped telling of is back at its full share.</summary>
    private readonly Dictionary<string, int> _emitterOf = new(StringComparer.Ordinal);
    private readonly List<EmitterEntry> _emitters = [];
    private readonly PresentedSound _sound;
    private long _asked;

    /// <summary>The renderer that was cleared of what an earlier play session left switched off.</summary>
    private Renderer? _cleared;
    private WorldLights? _lights;
    private WorldObjects? _objects;
    private long _tick;
    private int _eventsThisTick;

    /// <summary>The call being answered follows a tick: its events count.</summary>
    private bool _isLive;

    /// <summary>The picture has to be told everything again (new, hot reload, fast-forward).</summary>
    private bool _isStale = true;
    private int _shownPicture = -1;

    /// <param name="stream">The streamed world being played, whose picture takes lamps and movable things; null for a single scene.</param>
    public Presentation(IGame game, StreamSession? stream = null, TextWriter? log = null)
    {
        _game = game;
        _stream = stream;
        _log = log ?? Console.Out;
        _sound = new PresentedSound(_log);
    }

    /// <summary>
    /// Where the world is heard; null = nowhere (events are still remembered). Taking it away silences what came from the
    /// world: do so before the world goes, when the audio stays (the editor).
    /// </summary>
    public AudioSystem? Audio
    {
        get => _sound.Audio;
        set => _sound.Audio = value;
    }

    /// <summary>Events presented since the start, the dropped ones included.</summary>
    public long EventCount { get; private set; }

    /// <summary>Events that went nowhere because their tick had more than <see cref="MaxEventsPerTick"/>.</summary>
    public long Dropped { get; private set; }

    /// <summary>After every tick: asks the game, and the events it tells are heard.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void AfterTick(World world) => Ask(world, true);

    /// <summary>
    /// Asks the game without a tick having run: lamps and things are set, events are dropped, so loading, fast-forwarding or
    /// a new picture never repeat what was heard.
    /// </summary>
    public void Refresh(World world) => Ask(world, false);

    /// <summary>The next <see cref="Frame"/> asks the game again (hot reload changed the world, a replay was fast-forwarded).</summary>
    public void Invalidate() => _isStale = true;

    /// <summary>
    /// Once per frame, <paramref name="alpha"/> of the way into the next tick: a picture that is new is told how things are,
    /// and <paramref name="renderer"/> (null: nothing is drawn) how much the game's emitters spawn.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Frame(World world, float alpha, Renderer? renderer = null)
    {
        if (_isStale || (_stream != null && _stream.PictureVersion != _shownPicture))
            Refresh(world);
        if (_stream?.Objects is { } objects)
            objects.Alpha = alpha;
        if (renderer == null)
            return;
        // A session before this one may have ended with emitters off that this game never tells of.
        if (!ReferenceEquals(renderer, _cleared))
        {
            renderer.ResetEmitterShares();
            _cleared = renderer;
        }
        // Every frame, all of them: a hot reload of the scene makes its emitters anew, at their full share.
        foreach (var emitter in _emitters)
        {
            if (!renderer.SetEmitterShare(emitter.Name, emitter.Share) && _reported.Add(emitter.Entity))
                WarnNoEmitter(emitter.Entity);
        }
    }

    /// <summary>The share the game has emitter <paramref name="entity"/> at; 1 for one it never changed or no longer tells of.</summary>
    public float EmitterShare(string entity) => _emitterOf.TryGetValue(entity, out var index) ? _emitters[index].Share : 1f;

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void Ask(World world, bool isLive)
    {
        _tick = world.Tick;
        _isLive = isLive;
        _eventsThisTick = 0;
        _lights = _stream?.Lights;
        _objects = _stream?.Objects;
        _asked++;
        _lights?.Begin();
        _objects?.Begin();
        _sound.Begin(world);
        // The game first: should a tick ever have too many events, the engine's footsteps are the ones to go.
        _game.Present(world, this);
        if (isLive)
            CreatureSounds.Post(world, this);
        _lights?.End();
        _objects?.End();
        _sound.End(world, isLive);
        for (var i = 0; i < _emitters.Count; i++)
        {
            if (_emitters[i].Asked != _asked)
                _emitters[i] = _emitters[i] with { Share = 1f };
        }
        _isLive = false;
        _isStale = false;
        _shownPicture = _stream?.PictureVersion ?? 0;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Event(string id, Vector3 position, float strength = 1f, int source = 0)
    {
        if (!_isLive)
            return;
        if (_eventsThisTick == MaxEventsPerTick)
        {
            Dropped++;
            Remember(new PresentedEvent(_tick, id, position, strength, source, null, true));
            if (_reported.Add("events"))
                WarnTooMany(id);
            return;
        }
        _eventsThisTick++;
        PostResult? sound = null;
        if (Audio != null)
            sound = Audio.Post(new SoundEvent(id, _tick, source, position, default, strength));
        Remember(new PresentedEvent(_tick, id, position, strength, source, sound, false));
        if (sound == PostResult.Unmapped && _reported.Add(id))
            WarnUnmapped(id);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Light(string entity, in LightChange change)
    {
        if (_lights != null)
            _lights.Set(entity, change);
        else if (_stream == null && _reported.Add("light"))
            WarnSingleScene("lamps", entity);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Object(string entity, Vector3 position, Quaternion rotation, bool isJump = false)
    {
        _sound.Moved(entity, position, isJump);
        if (_objects != null)
            _objects.Set(entity, position, rotation, isJump);
        else if (_stream == null && _reported.Add("object"))
            WarnSingleScene("things", entity);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Emitter(string entity, in EmitterChange change)
    {
        // One such value would go to the GPU as it is.
        if (!float.IsFinite(change.Share))
            ThrowBadShare(entity, change.Share);
        if (!_emitterOf.TryGetValue(entity, out var index))
            index = AddEmitter(entity);
        _emitters[index] = _emitters[index] with { Share = Math.Clamp(change.Share, 0f, 1f), Asked = _asked };
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Source(string entity, in SourceChange change) => _sound.Source(entity, change);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Sound(string id, int source, Vector3 position, float volume = 1f) => _sound.Sound(id, source, position, volume);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Music(string situation, float level = 1f) => _sound.Music(situation, level);

    private static void ThrowBadShare(string entity, float share) => throw new ArgumentException($"{entity}: an emitter cannot spawn a share of {share}");

    private int AddEmitter(string entity)
    {
        // What is no entity id names no emitter: reported like any other the picture does not have.
        var name = SceneNames.IsEntityId(entity) ? SceneNames.NameOf(entity) : "";
        _emitterOf[entity] = _emitters.Count;
        _emitters.Add(new EmitterEntry(entity, name, 1f, 0));
        return _emitters.Count - 1;
    }

    /// <summary>The last events, newest first, into <paramref name="target"/>; returns how many.</summary>
    public int Recent(Span<PresentedEvent> target)
    {
        var count = (int)Math.Min(Math.Min(EventCount, RecentCapacity), target.Length);
        for (var i = 0; i < count; i++)
            target[i] = _recent[(EventCount - 1 - i) % RecentCapacity];
        return count;
    }

    private void Remember(in PresentedEvent presented)
    {
        _recent[EventCount % RecentCapacity] = presented;
        EventCount++;
    }

    private void WarnTooMany(string id) => _log.WriteLine($"present: warning: more than {MaxEventsPerTick} events in tick {_tick} (at '{id}'); the rest of such ticks is dropped");

    private void WarnUnmapped(string id) => _log.WriteLine($"present: event '{id}' has no sound: add audio.event.{id} = <sound> to {AudioHost.Folder}/mix.params");

    private void WarnNoEmitter(string entity) => _log.WriteLine($"present: warning: {entity} is no particle emitter of this picture; its change is ignored");

    private void WarnSingleScene(string what, string entity) => _log.WriteLine($"present: warning: {what} of a single scene cannot be changed yet, only those of a streamed world ({entity}); ignored");
}
