using Roslyn.Utilities;

namespace ZEngine.Audio;

/// <summary>
/// Plays the track of the region the listener is in. All layers of a track start on the same frame of the mix as soon as one
/// of them is to be heard, run side by side, and end together when all are silent; only their volumes move. Two regions with
/// the same track do not interrupt it.
/// </summary>
internal sealed class MusicPlayer(AudioSystem system, MusicBank? bank)
{
    private readonly Dictionary<string, float> _levels = new(StringComparer.Ordinal);

    /// <summary>Name of the track that is asked for; empty: none.</summary>
    public string Current { get; private set; } = "";

    public void SetLevel(string situation, float level) => _levels[situation] = Math.Clamp(level, 0f, 1f);

    public void ClearLevels() => _levels.Clear();

    public bool Has(string situation) => bank != null && bank.Has(situation);

    /// <summary>Reads changed files; the music starts over when something changed.</summary>
    public bool Reload(bool soundsChanged)
    {
        if (bank == null)
            return false;
        var before = bank.Tracks.ToArray();
        if (!bank.Poll(soundsChanged) && !soundsChanged)
            return false;
        foreach (var track in before)
            Stop(track);
        return true;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Update(float deltaSeconds)
    {
        if (bank == null)
            return;
        var asked = system.Region.Music == MusicTrack.Default ? system.Mix.Track : system.Region.Music;
        Current = asked == MusicTrack.None ? "" : asked;
        var found = Current.Length == 0;
        for (var i = 0; i < bank.Tracks.Count; i++)
        {
            var track = bank.Tracks[i];
            found |= track.Name == Current;
            Update(track, track.Name == Current, deltaSeconds);
        }
        if (!found)
            system.WarnOnce(Current, "there is no such track in audio/music");
    }

    private void Update(MusicTrack track, bool isCurrent, float deltaSeconds)
    {
        var isHeard = false;
        var isPlaying = true;
        for (var i = 0; i < track.Layers.Count; i++)
        {
            var layer = track.Layers[i];
            isHeard |= layer.Gain > 0f || Target(layer, isCurrent) > 0f;
            isPlaying &= system.IsPlaying(layer.Voice);
        }
        if (!isHeard)
        {
            if (isPlaying)
                Stop(track);
            return;
        }
        if (!isPlaying && !Start(track))
            return;
        for (var i = 0; i < track.Layers.Count; i++)
        {
            var layer = track.Layers[i];
            var target = Target(layer, isCurrent);
            layer.Gain = target > layer.Gain ? MathF.Min(layer.Gain + deltaSeconds / track.FadeInSeconds, target) : MathF.Max(layer.Gain - deltaSeconds / track.FadeOutSeconds, target);
            system.SetGain(layer.Voice, layer.Gain, 0f);
        }
    }

    private float Target(MusicLayer layer, bool isCurrent)
    {
        if (!isCurrent)
            return 0f;
        return layer.VolumeAt(layer.Situation != null && _levels.TryGetValue(layer.Situation, out var level) ? level : 0f);
    }

    // All or none: a layer that cannot play (its sound was removed, no device) would have the others start over each frame.
    private bool Start(MusicTrack track)
    {
        Stop(track);
        // A little ahead, so that every layer is there when the mixer gets to it.
        var time = system.MixTime + system.MixRate / 20;
        for (var i = 0; i < track.Layers.Count; i++)
        {
            track.Layers[i].Voice = system.StartReserved(track.Layers[i].Sound, 0f, time);
            track.Layers[i].Gain = 0f;
            if (system.IsPlaying(track.Layers[i].Voice))
                continue;
            Stop(track);
            return false;
        }
        return true;
    }

    private void Stop(MusicTrack track)
    {
        for (var i = 0; i < track.Layers.Count; i++)
        {
            system.Stop(track.Layers[i].Voice);
            track.Layers[i].Voice = default;
            track.Layers[i].Gain = 0f;
        }
    }
}
