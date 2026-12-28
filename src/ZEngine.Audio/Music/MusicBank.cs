namespace ZEngine.Audio;

/// <summary>
/// The <c>.music</c> files of one folder with the sounds they need checked. A file with an error is logged and its previous
/// version stays; without one there is no such track.
/// </summary>
public sealed class MusicBank
{
    private readonly string _folder;
    private readonly SoundBank _sounds;
    private readonly TextWriter _log;
    private readonly List<MusicTrack> _tracks = [];
    private readonly Dictionary<string, (DateTime Time, long Length)> _stamps = new(StringComparer.Ordinal);

    /// <param name="folder">A folder that does not exist is an empty bank.</param>
    public MusicBank(string folder, SoundBank sounds, TextWriter log)
    {
        _folder = Path.GetFullPath(folder);
        _sounds = sounds;
        _log = log;
        Poll(false);
    }

    public string Folder => _folder;

    public IReadOnlyList<MusicTrack> Tracks => _tracks;

    /// <summary>Errors logged so far.</summary>
    public int ErrorCount { get; private set; }

    /// <summary>Reads what changed; returns whether anything did. With <paramref name="soundsChanged"/> every file is read again: the lengths of its layers may no longer fit.</summary>
    public bool Poll(bool soundsChanged)
    {
        var files = Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*.music") : [];
        var changed = false;
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            var stamp = (info.LastWriteTimeUtc, info.Exists ? info.Length : -1);
            if (!soundsChanged && _stamps.TryGetValue(path, out var known) && known == stamp)
                continue;
            _stamps[path] = stamp;
            changed |= Load(path);
        }
        foreach (var path in _stamps.Keys.Except(files).ToList())
        {
            _stamps.Remove(path);
            changed = true;
        }
        if (changed)
            _tracks.RemoveAll(track => !files.Any(path => Path.GetFileNameWithoutExtension(path) == track.Name));
        return changed;
    }

    /// <summary>Whether a layer listens to <paramref name="situation"/>.</summary>
    public bool Has(string situation)
    {
        foreach (var track in _tracks)
        {
            foreach (var layer in track.Layers)
            {
                if (layer.Situation == situation)
                    return true;
            }
        }
        return false;
    }

    private bool Load(string path)
    {
        try
        {
            var track = MusicTrack.Parse(path, File.ReadAllText(path));
            Check(path, track);
            var at = _tracks.FindIndex(other => other.Name == track.Name);
            if (at < 0)
                _tracks.Add(track);
            else
                _tracks[at] = track;
            return true;
        }
        catch (FormatException e)
        {
            ErrorCount++;
            _log.WriteLine($"music error: {e.Message}");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still being written: again at the next poll.
            _stamps[path] = default;
            return false;
        }
    }

    // The layers have to run side by side for as long as the track plays.
    private void Check(string path, MusicTrack track)
    {
        var length = 0L;
        foreach (var layer in track.Layers)
        {
            var sound = _sounds.Find(layer.Sound) ?? throw Error(layer, $"there is no sound '{layer.Sound}'");
            var definition = sound.Definition;
            if (definition.Bus != AudioBus.Music || !definition.Loop || definition.Attenuation.Model != AttenuationModel.None)
                throw Error(layer, $"{layer.Sound}.sound needs bus = music, loop = 1 and attenuation = none");
            if (definition.PitchMin != 1f || definition.PitchMax != 1f)
                throw Error(layer, $"{layer.Sound}.sound needs pitch_min = pitch_max = 1, or it drifts away from the others");
            var frames = _sounds.LengthOf(sound);
            if (length != 0 && frames != length)
                throw Error(layer, $"{layer.Sound} is {frames} frames long, the layers before it {length}; all have to be equally long");
            length = frames;
        }

        FormatException Error(MusicLayer layer, string problem) => new($"{path}: layer '{layer.Name}': {problem}");
    }
}
