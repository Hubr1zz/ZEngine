using System.Numerics;

namespace ZEngine.Audio;

/// <summary>A sound started through <see cref="AudioSystem"/>; stays safe to use after the sound ended.</summary>
public readonly record struct VoiceId(int Slot, int Generation);

/// <summary>
/// Everything above the backend: plays sounds and sound events, keeps the instance limits, and moves listener, zones and
/// sources once per frame. Presentation only: it reads what the host gives it and nothing reads it back, so sound cannot
/// influence the simulation. One thread; no managed allocation after loading.
/// </summary>
public sealed class AudioSystem : IDisposable
{
    public const int DefaultMaxVoices = 64;

    /// <summary>A one-shot quieter than this at the listener (-60 dB) is not started.</summary>
    private const float Inaudible = 0.001f;

    /// <summary>Faster than this (m/s) the listener did not move, it was cut to another place: no Doppler.</summary>
    private const float MaxListenerSpeed = 60f;

    /// <summary>Fade of a voice that gives way to another, short but free of clicks.</summary>
    private const int GiveWayFadeMs = 15;

    private const int StopFadeMs = 60;

    private readonly IAudioBackend _backend;
    private readonly SoundBank _sounds;
    private readonly TextWriter _log;
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

    // Twice MaxVoices: voices that are fading out after giving way keep their slot until silent.
    private readonly Voice[] _voices;
    private AudioScene _scene = AudioScene.Empty;
    private readonly Dictionary<string, EchoEstimate> _estimates = new(StringComparer.Ordinal);
    private EchoZone[] _echoes = [];
    private VoiceId[] _sources = [];
    private AudioMix _mix = AudioMix.Default;
    private BusVolumes _player = BusVolumes.Full;
    private Vector3 _listener;
    private bool _hasListener;
    private bool _paused;
    private long _started;

    /// <summary>Owns neither <paramref name="backend"/> nor <paramref name="sounds"/>: dispose this first, then the bank, then the backend.</summary>
    public AudioSystem(IAudioBackend backend, SoundBank sounds, TextWriter log, int maxVoices = DefaultMaxVoices)
    {
        _backend = backend;
        _sounds = sounds;
        _log = log;
        MaxVoices = maxVoices;
        _voices = new Voice[maxVoices * 2];
    }

    public int MaxVoices { get; }

    /// <summary>Reverb at the listener as of the last <see cref="Update"/>.</summary>
    public ReverbSettings Reverb { get; private set; } = ReverbSettings.Off;

    /// <summary>Echo at the listener as of the last <see cref="Update"/>.</summary>
    public EchoSettings Echo { get; private set; } = EchoSettings.Off;

    /// <summary>The scene's echo zones with automatic ones measured.</summary>
    public ReadOnlySpan<EchoZone> Echoes => _echoes;

    /// <summary>What was measured for an automatic echo zone; null when there is none of that name.</summary>
    public EchoEstimate? EstimateOf(string zone) => _estimates.TryGetValue(zone, out var estimate) ? estimate : null;

    /// <summary>Voices playing now, without those fading out.</summary>
    public int ActiveVoices
    {
        get
        {
            var count = 0;
            foreach (ref readonly var voice in _voices.AsSpan())
            {
                if (voice.IsActive)
                    count++;
            }
            return count;
        }
    }

    /// <summary>Voices started so far.</summary>
    public long Started => _started;

    /// <summary>Sounds not started because they were inaudible or quieter than everything already playing at a limit.</summary>
    public long Skipped { get; private set; }

    public void SetMix(AudioMix mix)
    {
        _mix = mix;
        _missing.Clear();
        ApplyVolumes();
    }

    /// <summary>The player's volumes: they multiply the mix's and stay when the mix is loaded again.</summary>
    public void SetPlayerVolumes(in BusVolumes volumes)
    {
        _player = volumes;
        ApplyVolumes();
    }

    private void ApplyVolumes()
    {
        _backend.SetMasterVolume(_mix.Master * _player.Master);
        _backend.SetBusVolume(AudioBus.Music, _mix.Music * _player.Music);
        _backend.SetBusVolume(AudioBus.Ambient, _mix.Ambient * _player.Ambient);
        _backend.SetBusVolume(AudioBus.Effects, _mix.Effects * _player.Effects);
        _backend.SetBusVolume(AudioBus.Interface, _mix.Interface * _player.Interface);
    }

    /// <summary>Replaces zones and sources (sources that stay the same play on); measures automatic echo zones with <paramref name="raycast"/> (null: the host has no collision geometry, they stay silent).</summary>
    public void SetScene(AudioScene scene, IAudioRaycast? raycast)
    {
        var sources = new VoiceId[scene.Sources.Length];
        for (var i = 0; i < sources.Length; i++)
        {
            var before = _scene.Sources.IndexOf(scene.Sources[i]);
            if (before < 0)
                continue;
            sources[i] = _sources[before];
            _sources[before] = default;
        }
        StopSources();
        _sources = sources;
        _scene = scene;
        foreach (var name in _estimates.Keys.Where(name => !scene.Echoes.Any(zone => zone.Automatic && zone.Name == name)).ToArray())
            _estimates.Remove(name);
        MeasureEchoes(raycast);
    }

    /// <summary>Measures the automatic echo zones again, after the walls around them changed (a streamed world).</summary>
    public void MeasureEchoes(IAudioRaycast? raycast)
    {
        _echoes = [.. _scene.Echoes];
        foreach (ref var zone in _echoes.AsSpan())
        {
            if (zone.Automatic)
                zone = zone with { Echo = Measure(zone, raycast) };
        }
    }

    /// <summary>Plays the sound the mix maps the event to, and says what became of it. Events without a mapping are silent.</summary>
    public PostResult Post(in SoundEvent sound)
    {
        if (!_mix.Events.TryGetValue(sound.Event, out var name))
            return PostResult.Unmapped;
        Play(name, sound.Tick, sound.Source, new VoicePlacement(sound.Position, sound.Velocity), sound.Strength, out var result);
        return result;
    }

    /// <summary>
    /// Starts sound <paramref name="name"/>; <paramref name="tick"/> and <paramref name="source"/> seed its random volume
    /// and pitch. Returns a dead id when it does not exist, is inaudible, or loses against louder voices at a limit.
    /// </summary>
    public VoiceId Play(string name, long tick, int source, in VoicePlacement placement, float strength = 1f) => Play(name, tick, source, placement, strength, out _);

    private VoiceId Play(string name, long tick, int source, in VoicePlacement placement, float strength, out PostResult result)
    {
        result = PostResult.NoSound;
        var sound = _sounds.Find(name);
        if (sound == null)
        {
            if (_missing.Add(name))
                _log.WriteLine($"audio: no sound '{name}' in {string.Join(", ", _sounds.Folders)}");
            return default;
        }
        var definition = sound.Definition;
        var random = AudioRandom.For(tick, source, sound.Hash);
        var volume = random.Range(definition.VolumeMin, definition.VolumeMax) * Math.Clamp(strength, 0f, 1f);
        var pitch = random.Range(definition.PitchMin, definition.PitchMax);
        var loudness = volume * definition.Attenuation.Gain(Vector3.Distance(placement.Position, _listener));
        // A loop may come into earshot later, a one-shot is over by then.
        var silent = !definition.Loop && loudness < Inaudible;
        // Slot first: nothing may give way to a voice that then cannot start.
        var slot = FreeSlot();
        if (slot < 0 || silent || !MakeRoom(sound, definition.MaxInstances, loudness) || !MakeRoom(null, MaxVoices, loudness))
        {
            Skipped++;
            result = silent ? PostResult.Inaudible : PostResult.GaveWay;
            return default;
        }
        result = PostResult.NoDevice;
        var handle = _backend.Play(sound.Sample, new VoiceSettings(definition.Bus, volume, pitch, definition.Loop, definition.Attenuation, definition.Doppler), placement);
        if (!handle.IsValid)
            return default;
        result = PostResult.Played;
        ref var voice = ref _voices[slot];
        voice = new Voice { Generation = voice.Generation + 1, Handle = handle, Sound = sound, Volume = volume, Attenuation = definition.Attenuation, Position = placement.Position, Order = ++_started };
        return new VoiceId(slot, voice.Generation);
    }

    public bool IsPlaying(VoiceId id) => Find(id) >= 0;

    /// <summary>Moves a playing voice; does nothing when it has ended.</summary>
    public void Place(VoiceId id, in VoicePlacement placement)
    {
        var slot = Find(id);
        if (slot < 0)
            return;
        _voices[slot].Position = placement.Position;
        _backend.Place(_voices[slot].Handle, placement);
    }

    /// <summary>Fades a voice out; does nothing when it has ended.</summary>
    public void Stop(VoiceId id)
    {
        var slot = Find(id);
        if (slot >= 0)
            FadeOut(ref _voices[slot], StopFadeMs);
    }

    /// <summary>Holds music, ambience and effects where they are (feedback panel, pause menu); interface sounds go on.</summary>
    public void SetPaused(bool paused)
    {
        if (paused == _paused)
            return;
        _paused = paused;
        _backend.SetBusPaused(AudioBus.Music, paused);
        _backend.SetBusPaused(AudioBus.Ambient, paused);
        _backend.SetBusPaused(AudioBus.Effects, paused);
    }

    /// <summary>
    /// Once per frame: moves the ears to the camera (<paramref name="forward"/> and <paramref name="up"/> of unit length),
    /// blends the zones there, clears ended voices and keeps the scene's sources playing.
    /// </summary>
    public void Update(Vector3 position, Vector3 forward, Vector3 up, float deltaSeconds)
    {
        var velocity = Vector3.Zero;
        if (_hasListener && deltaSeconds > 0f)
            velocity = (position - _listener) / deltaSeconds;
        if (velocity.Length() > MaxListenerSpeed)
            velocity = Vector3.Zero;
        _listener = position;
        _hasListener = true;
        _backend.SetListener(new AudioListener(position, forward, up, velocity));
        Reverb = ZoneBlend.Reverb(_scene.Reverbs.AsSpan(), position);
        Echo = ZoneBlend.Echo(_echoes, position);
        _backend.SetReverb(Reverb);
        _backend.SetEcho(Echo);
        foreach (ref var voice in _voices.AsSpan())
        {
            if (voice.Handle.IsValid && _backend.IsFinished(voice.Handle))
                Release(ref voice);
        }
        for (var i = 0; i < _sources.Length; i++)
        {
            // Also restarts a source that was stopped for a reload or lost its place to louder voices.
            if (!IsPlaying(_sources[i]))
                _sources[i] = Play(_scene.Sources[i].Sound, 0, i, new VoicePlacement(_scene.Sources[i].Position));
        }
    }

    /// <summary>Hot reload of the .sound files (<see cref="SoundBank.Poll"/>); on a change the scene's sources start over with the new version.</summary>
    public void ReloadSounds()
    {
        if (!_sounds.Poll())
            return;
        _missing.Clear();
        StopSources();
    }

    public void Dispose()
    {
        foreach (ref var voice in _voices.AsSpan())
        {
            if (voice.Handle.IsValid)
                Release(ref voice);
        }
    }

    private void StopSources()
    {
        foreach (var id in _sources)
            Stop(id);
    }

    private EchoSettings Measure(in EchoZone zone, IAudioRaycast? raycast)
    {
        if (raycast == null)
        {
            _estimates.Remove(zone.Name);
            _log.WriteLine($"audio: echo zone '{zone.Name}' is automatic, but this scene has no collision geometry to measure; no echo");
            return EchoSettings.Off;
        }
        var estimate = EchoEstimator.Estimate(raycast, zone.Volume.Center);
        if (_estimates.TryGetValue(zone.Name, out var before) && before == estimate)
            return estimate.Echo;
        _estimates[zone.Name] = estimate;
        _log.WriteLine(FormattableString.Invariant($"audio: echo zone '{zone.Name}': far walls {estimate.FarDistance:F1} m, {estimate.Enclosure * 100f:F0}% closed -> delay {estimate.Echo.Delay:F3} s, decay {estimate.Echo.Decay:F2}, mix {estimate.Echo.Mix:F2}"));
        return estimate.Echo;
    }

    /// <summary>
    /// With <paramref name="limit"/> voices of <paramref name="sound"/> (null: of any sound) playing, fades out the least
    /// audible one, the oldest among equals. False when even that one is louder than the newcomer.
    /// </summary>
    private bool MakeRoom(Sound? sound, int limit, float loudness)
    {
        var count = 0;
        var quietest = -1;
        var quietestLoudness = float.MaxValue;
        for (var i = 0; i < _voices.Length; i++)
        {
            ref readonly var voice = ref _voices[i];
            if (!voice.IsActive || (sound != null && voice.Sound != sound))
                continue;
            count++;
            var current = voice.Volume * voice.Attenuation.Gain(Vector3.Distance(voice.Position, _listener));
            if (current > quietestLoudness || (current == quietestLoudness && voice.Order > _voices[quietest].Order))
                continue;
            quietest = i;
            quietestLoudness = current;
        }
        if (count < limit)
            return true;
        if (quietestLoudness > loudness)
            return false;
        FadeOut(ref _voices[quietest], GiveWayFadeMs);
        return true;
    }

    private void FadeOut(ref Voice voice, int milliseconds)
    {
        voice.Stopping = true;
        _backend.Stop(voice.Handle, milliseconds);
    }

    private int FreeSlot()
    {
        for (var i = 0; i < _voices.Length; i++)
        {
            if (!_voices[i].Handle.IsValid)
                return i;
        }
        return -1;
    }

    private int Find(VoiceId id)
    {
        if (id.Generation == 0 || _voices[id.Slot].Generation != id.Generation || !_voices[id.Slot].IsActive)
            return -1;
        return id.Slot;
    }

    private void Release(ref Voice voice)
    {
        _backend.Free(voice.Handle);
        voice = new Voice { Generation = voice.Generation };
    }

    private struct Voice
    {
        public int Generation;
        public VoiceHandle Handle;
        public Sound? Sound;
        public float Volume;
        public Attenuation Attenuation;
        public Vector3 Position;
        public long Order;
        public bool Stopping;

        public readonly bool IsActive => Handle.IsValid && !Stopping;
    }
}
