using System.Numerics;
using System.Runtime.InteropServices;
using Roslyn.Utilities;

namespace ZEngine.Audio;

/// <summary>What the game and the simulation make of a sound source of the scene; the default is "as its text says".</summary>
/// <param name="IsGone">What carried it is no longer there.</param>
public readonly record struct SourceState(bool? On, float Volume, Vector3? Position, Vector3 Velocity, bool IsGone)
{
    public static SourceState AsWritten { get; } = new(null, 1f, null, default, false);
}

// What changes while a voice plays: the scene's sources, gains, and the walls between a voice and the listener.
public sealed partial class AudioSystem
{
    /// <summary>A sound at this distance (m) beyond its attenuation is let go when its source moves; it comes back one meter earlier.</summary>
    public const float ParkMargin = 2f;

    /// <summary>A change of volume, on or off, takes this long: short, but without a click.</summary>
    public const float GainSeconds = 0.1f;

    private const float ProbeSeconds = 0.1f;

    /// <summary>Most rays one frame spends on voices that play already.</summary>
    private const int RaysPerFrame = 96;

    private readonly Dictionary<string, SourceState> _states = new(StringComparer.Ordinal);

    /// <summary>What was said once already, by name.</summary>
    private readonly HashSet<(string Name, string What)> _told = [];
    private readonly RainPlayer _rain = new();
    private readonly MusicPlayer _music;
    private bool _checkNames;
    private int _probeAt;

    /// <summary>
    /// The solids that stand between a sound and the listener and form the roof over it; null: none, everything is heard
    /// freely. Asked many times a frame, so not for a search through meshes; whoever sets it takes it away before the solids go.
    /// </summary>
    public IAudioRaycast? Walls { get; set; }

    /// <summary>Rain at the moment, 0..1.</summary>
    public float Rain { get; set; }

    /// <summary>How open the sky above the listener is, 0..1, as the rain sounds; for tools.</summary>
    public float SkyOpenness => _rain.Openness;

    /// <summary>Loudness of the rain, 0..1, before what the region makes of it.</summary>
    public float RainLoudness => _rain.LoudnessOf(_mix.Rain, Rain);

    /// <summary>The scene's sources that are heard now.</summary>
    public ReadOnlySpan<SoundSource> Sources => _scene.Sources.AsSpan();

    /// <summary>Counts <see cref="SetScene"/>.</summary>
    public int SceneVersion { get; private set; }

    /// <summary>The track of the region the listener is in, or empty.</summary>
    public string Track => _music.Current;

    /// <summary>How <paramref name="source"/> (a name, without <c>entity.</c>) is from now on, until told otherwise.</summary>
    public void ChangeSource(string source, in SourceState state)
    {
        ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(_states, source, out var exists);
        known = state;
        _checkNames |= !exists;
    }

    /// <summary>Strength 0..1 of a situation of the music, until told otherwise.</summary>
    public void SetSituation(string situation, float level) => _music.SetLevel(situation, level);

    /// <summary>Whether a layer of some track listens to <paramref name="situation"/>.</summary>
    public bool HasSituation(string situation) => _music.Has(situation);

    /// <summary>Forgets everything that came from a world: states of sources, situations, rain and walls (the play session ended).</summary>
    public void ClearWorld()
    {
        _states.Clear();
        _music.ClearLevels();
        Rain = 0f;
        Walls = null;
    }

    /// <summary>The sound the mix maps <paramref name="id"/> to, or null.</summary>
    public string? SoundOf(string id) => _mix.Events.GetValueOrDefault(id);

    /// <summary>
    /// Starts a loop that is kept up from outside (<see cref="SetGain"/>, <see cref="Place"/>, <see cref="Stop"/>), fading in to
    /// <paramref name="gain"/>. A dead id when it is no loop, is too far away or gives way to louder voices.
    /// </summary>
    public VoiceId PlayLoop(string name, int source, in VoicePlacement placement, float gain)
    {
        if (_sounds.Find(name) is { } sound && !sound.Definition.Loop)
        {
            if (_told.Add((name, "loop")))
                _log.WriteLine($"audio: '{name}' is no loop (loop = 0): it cannot be kept up");
            return default;
        }
        if (IsOutOfReach(name, placement.Position, false))
            return default;
        var id = Start(name, 0, source, placement, 1f, new Entry(0f, false, 0), out _);
        SetGain(id, gain);
        return id;
    }

    /// <summary>Whether a moving sound is too far away to be worth a voice.</summary>
    public bool IsOutOfReach(string name, Vector3 position, bool isPlaying)
    {
        if (_sounds.Find(name)?.Definition is not { } definition || definition.Attenuation.Model == AttenuationModel.None)
            return false;
        return Vector3.Distance(position, _listener) > definition.Attenuation.MaxDistance + (isPlaying ? ParkMargin : ParkMargin - 1f);
    }

    /// <summary>Glides a voice to <paramref name="gain"/> times its volume in <paramref name="seconds"/>; does nothing when it has ended.</summary>
    public void SetGain(VoiceId id, float gain, float seconds = GainSeconds)
    {
        var slot = Find(id);
        if (slot < 0)
            return;
        ref var voice = ref _voices[slot];
        if (voice.GainTarget == gain)
            return;
        voice.GainTarget = gain;
        voice.GainSpeed = MathF.Abs(gain - voice.Gain) / MathF.Max(seconds, 1e-3f);
    }

    /// <summary>What stands between a playing voice and the listener, 0..1; 0 when it has ended.</summary>
    public float OcclusionOf(VoiceId id) => Find(id) is >= 0 and var slot ? _voices[slot].Occlusion : 0f;

    internal AudioMix Mix => _mix;

    internal RegionSound Region => _scene.Region;

    internal Vector3 Listener => _listener;

    internal long MixTime => _backend.Time;

    internal int MixRate => _backend.MixRate;

    /// <summary>A loop outside the limits, for rain and music: nothing takes its place.</summary>
    internal VoiceId StartReserved(string name, float gain, long startTime) => Start(name, 0, 0, default, 1f, new Entry(gain, true, startTime), out _);

    internal void WarnOnce(string name, string problem)
    {
        if (_told.Add((name, problem)))
            _log.WriteLine($"audio: '{name}': {problem}");
    }

    /// <summary>The same for a source of the scene by its name; null when it does not sound.</summary>
    public float? OcclusionOfSource(string source)
    {
        for (var i = 0; i < _sources.Length; i++)
        {
            if (_scene.Sources[i].Name == source && IsPlaying(_sources[i]))
                return OcclusionOf(_sources[i]);
        }
        return null;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void UpdateSources()
    {
        if (_checkNames)
            CheckNames();
        for (var i = 0; i < _sources.Length; i++)
        {
            var source = _scene.Sources[i];
            if (!_states.TryGetValue(source.Name, out var state))
                state = SourceState.AsWritten;
            var gain = source.Volume * state.Volume * (source.FollowsRain ? RainLoudness : 1f);
            var position = state.Position ?? source.Position;
            var playing = IsPlaying(_sources[i]);
            if (!(state.On ?? source.On) || state.IsGone || gain < Inaudible || (source.Moves && !CanMove(source, position, playing)))
            {
                if (playing)
                    Stop(_sources[i]);
                _sources[i] = default;
                continue;
            }
            var placement = new VoicePlacement(position, state.Velocity);
            if (playing)
            {
                SetGain(_sources[i], gain);
                if (source.Moves)
                    Place(_sources[i], placement);
                continue;
            }
            // Also restarts a source that was stopped for a reload or lost its place to louder voices. One that the text has on
            // from the start needs no fade.
            var fades = source.Moves || source.FollowsRain || state.On != null || state.Volume != 1f;
            _sources[i] = Start(source.Sound, 0, i, placement, 1f, new Entry(fades ? 0f : gain, false, 0), out _);
            SetGain(_sources[i], gain);
        }
    }

    private bool CanMove(in SoundSource source, Vector3 position, bool playing)
    {
        if (_sounds.Find(source.Sound)?.Definition.Attenuation.Model != AttenuationModel.None)
            return !IsOutOfReach(source.Sound, position, playing);
        if (_told.Add((source.Name, "moves")))
            WarnNoPlace(source);
        return false;
    }

    private void WarnNoPlace(in SoundSource source) => _log.WriteLine($"audio: entity.{source.Name} moves, but its sound '{source.Sound}' has no place (attenuation = none); it stays silent");

    private void CheckNames()
    {
        // Before the first scene nothing is known.
        if (SceneVersion == 0)
            return;
        _checkNames = false;
        foreach (var name in _states.Keys)
        {
            if (!_scene.SourceNames.Contains(name) && _told.Add((name, "source")))
                _log.WriteLine($"present: warning: entity.{name} is no sound source of this scene; its change is ignored");
        }
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void UpdateVoices(float deltaSeconds)
    {
        var rays = RaysPerFrame;
        // From where the last frame ran out of rays.
        for (var n = 0; n < _voices.Length; n++)
        {
            var slot = (_probeAt + n) % _voices.Length;
            ref var voice = ref _voices[slot];
            if (!voice.IsActive)
                continue;
            if (voice.Gain != voice.GainTarget)
            {
                voice.Gain = Approach(voice.Gain, voice.GainTarget, voice.GainSpeed * deltaSeconds);
                _backend.SetVolume(voice.Handle, voice.Volume * voice.Gain);
            }
            if (rays > 0 && Probe(ref voice, deltaSeconds, ref rays) && rays <= 0)
                _probeAt = (slot + 1) % _voices.Length;
            if (voice.Occlusion == voice.OcclusionTarget)
                continue;
            voice.Occlusion = Approach(voice.Occlusion, voice.OcclusionTarget, deltaSeconds / (_mix.Occlusion?.FadeSeconds ?? GainSeconds));
            _backend.Place(voice.Handle, new VoicePlacement(voice.Position, voice.Velocity, voice.Occlusion));
        }
    }

    // True when it cost rays.
    private bool Probe(ref Voice voice, float deltaSeconds, ref int rays)
    {
        if (!IsOccludable(voice.Sound!.Definition))
        {
            voice.OcclusionTarget = 0f;
            return false;
        }
        voice.ProbeIn -= deltaSeconds;
        if (voice.ProbeIn > 0f || voice.Volume * voice.Gain * voice.Attenuation.Gain(Vector3.Distance(voice.Position, _listener)) < Inaudible)
            return false;
        voice.ProbeIn = ProbeSeconds;
        voice.OcclusionTarget = Occluder.Blocked(Walls!, _listener, voice.Position, out var used);
        rays -= used;
        return true;
    }

    private bool IsOccludable(SoundDefinition definition) => Walls != null && _mix.Occlusion != null && definition.Attenuation.Model != AttenuationModel.None && definition.Bus is (AudioBus.Ambient or AudioBus.Effects);

    private float OccludedGain(float occlusion) => 1f + ((_mix.Occlusion?.Volume ?? 1f) - 1f) * occlusion;

    private static float Approach(float value, float target, float step) => value < target ? MathF.Min(value + step, target) : MathF.Max(value - step, target);
}
