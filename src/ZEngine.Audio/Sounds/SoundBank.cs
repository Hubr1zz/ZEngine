using ZEngine.Core;

namespace ZEngine.Audio;

/// <summary>A loaded .sound file. The object stays the same across hot reloads, only its contents change.</summary>
public sealed class Sound
{
    internal Sound(string name, SoundDefinition definition)
    {
        Name = name;
        Definition = definition;
        Hash = Fnv1a64.Hash(name);
    }

    /// <summary>File name without extension.</summary>
    public string Name { get; }

    public SoundDefinition Definition { get; internal set; }

    internal ulong Hash { get; }

    internal SampleHandle Sample { get; set; }
}

/// <summary>
/// All <c>.sound</c> files of one folder, or of several (a game's and a shell's), by name, with their samples. <see cref="Poll"/> reloads changed, new and
/// deleted files (the .sound text or the audio file it names). A file with an error is logged once as
/// <c>file:line: problem</c> and the previous version keeps playing; on first load the sound is simply missing.
/// </summary>
public sealed class SoundBank : IDisposable
{
    private readonly IAudioBackend _backend;
    private readonly TextWriter _log;
    private readonly Dictionary<string, Sound> _sounds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stamp> _stamps = new(StringComparer.Ordinal);

    /// <param name="directory">Folder with the .sound files; one that does not exist is an empty bank.</param>
    public SoundBank(IAudioBackend backend, string directory, TextWriter log) : this(backend, [directory], log)
    {
    }

    /// <param name="directories">Folders with the .sound files; of two sounds with one name the one in the earlier folder is used.</param>
    public SoundBank(IAudioBackend backend, IReadOnlyList<string> directories, TextWriter log)
    {
        _backend = backend;
        _log = log;
        Folders = [.. directories.Select(Path.GetFullPath)];
        Scan(false);
    }

    /// <summary>Full paths of the folders, in the order they are searched.</summary>
    public IReadOnlyList<string> Folders { get; }

    /// <summary>The first folder.</summary>
    public string Folder => Folders[0];

    public int Count => _sounds.Count;

    /// <summary>Errors logged so far (load and reload).</summary>
    public int ErrorCount { get; private set; }

    public Sound? Find(string name) => _sounds.GetValueOrDefault(name);

    /// <summary>Length of the sound in its own frames; 0 without a device.</summary>
    internal long LengthOf(Sound sound) => _backend.LengthOf(sound.Sample);

    /// <summary>Checks the files; returns true when any sound changed. Touches the disk: call it a few times a second, not every frame.</summary>
    public bool Poll() => Scan(true);

    public void Dispose()
    {
        foreach (var sound in _sounds.Values)
            _backend.ReleaseSample(sound.Sample);
        _sounds.Clear();
    }

    private bool Scan(bool reload)
    {
        var changed = false;
        var files = Files();
        foreach (var path in files)
        {
            if (_stamps.TryGetValue(path, out var known) && known == Stamp.Of(path, known.AudioPath))
                continue;
            changed |= Load(path, reload);
        }
        foreach (var path in _stamps.Keys.Where(path => !files.Contains(path)).ToList())
        {
            _stamps.Remove(path);
            // The same name in a later folder has taken its place above.
            var name = Path.GetFileNameWithoutExtension(path);
            if (!files.Any(file => Path.GetFileNameWithoutExtension(file) == name))
                changed |= Remove(name);
        }
        return changed;
    }

    // Every .sound file in use: per folder in name order, without those an earlier folder has under the same name.
    private List<string> Files()
    {
        var files = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in Folders)
        {
            if (!Directory.Exists(folder))
                continue;
            var found = Directory.GetFiles(folder, "*.sound");
            Array.Sort(found, StringComparer.Ordinal);
            files.AddRange(found.Where(path => names.Add(Path.GetFileNameWithoutExtension(path))));
        }
        return files;
    }

    private bool Load(string path, bool reload)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        _stamps[path] = Stamp.Of(path, null);
        try
        {
            var source = new AudioText(path, File.ReadAllText(path));
            var definition = SoundDefinition.Read(source);
            var sample = LoadSample(path, source, definition);
            if (!_sounds.TryGetValue(name, out var sound))
                _sounds.Add(name, sound = new Sound(name, definition));
            _backend.ReleaseSample(sound.Sample);
            sound.Definition = definition;
            sound.Sample = sample;
            if (reload)
                _log.WriteLine($"sound reloaded: {path}");
            return true;
        }
        catch (FormatException e)
        {
            ErrorCount++;
            _log.WriteLine($"sound error: {e.Message}{(_sounds.ContainsKey(name) ? " (keeping the previous version)" : "")}");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still being written by an editor: forget the file so that the next poll tries again.
            _stamps[path] = default;
            return false;
        }
    }

    private SampleHandle LoadSample(string path, AudioText source, SoundDefinition definition)
    {
        if (TestSounds.TryParse(definition.File, out var generated, out _))
            return _backend.CreateSample(TestSounds.Generate(generated), 1, TestSounds.SampleRate);
        var audioPath = Path.Combine(Path.GetDirectoryName(path)!, definition.File);
        _stamps[path] = Stamp.Of(path, audioPath);
        if (!File.Exists(audioPath))
            throw source.Error("file", $"names a file that does not exist: {audioPath}");
        try
        {
            if (definition.Bus != AudioBus.Music)
                return _backend.DecodeSample(File.ReadAllBytes(audioPath));
            // The silence mp3 adds at both ends breaks a loop and the layers of a track apart.
            if (audioPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("music has to be flac or wav");
            return _backend.StreamSample(File.ReadAllBytes(audioPath));
        }
        catch (FormatException e)
        {
            throw source.Error("file", $"cannot be played: {audioPath}: {e.Message}");
        }
    }

    private bool Remove(string name)
    {
        if (!_sounds.Remove(name, out var sound))
            return false;
        _backend.ReleaseSample(sound.Sample);
        _log.WriteLine($"sound removed: {name}");
        return true;
    }

    /// <summary>Time and size of a .sound file and of the audio file it names.</summary>
    private readonly record struct Stamp(DateTime Text, long TextLength, string? AudioPath, DateTime Audio, long AudioLength)
    {
        public static Stamp Of(string path, string? audioPath)
        {
            var (text, textLength) = Read(path);
            if (audioPath == null)
                return new Stamp(text, textLength, null, default, 0);
            var (audio, audioLength) = Read(audioPath);
            return new Stamp(text, textLength, audioPath, audio, audioLength);
        }

        private static (DateTime Time, long Length) Read(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return (DateTime.MinValue, -1);
            return (info.LastWriteTimeUtc, info.Length);
        }
    }
}
