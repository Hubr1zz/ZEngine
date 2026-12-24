namespace ZEngine.Render;

/// <summary>
/// Loads the atmosphere profiles of the folder named by scene.atmosphere (relative to the .params, like the palettes) into
/// <see cref="RenderSettings.Atmosphere"/> and polls them for hot reload (names, timestamps and sizes, once per call).
/// Broken files on reload are reported once and the previous profiles stay.
/// </summary>
public sealed class AtmosphereSource
{
    private readonly PaletteSource _palettes;
    private readonly TextWriter _log;
    private string _name;
    private List<(string Path, DateTime Written, long Length)> _files = [];
    private List<(string Path, DateTime Written, long Length)> _found = [];
    private List<(string Path, AtmosphereProfile Profile)> _profiles = [];

    /// <summary>Loads the profiles; throws (<see cref="FormatException"/>, <see cref="IOException"/>) on errors.</summary>
    /// <param name="palettes">Give the folder of the .params and the rows a profile may name.</param>
    public AtmosphereSource(RenderSettings settings, PaletteSource palettes, TextWriter log)
    {
        (_palettes, _log, _name) = (palettes, log, settings.AtmosphereFolder);
        List(_name, _files);
        settings.Atmosphere = Load(_name, _files);
    }

    /// <summary>The profiles in use with their files, by name.</summary>
    public IReadOnlyList<(string Path, AtmosphereProfile Profile)> Profiles => _profiles;

    /// <summary>Changes when files were read again.</summary>
    public int Version { get; private set; }

    /// <summary>Why the files as they are now are not in use, or "".</summary>
    public string Error { get; private set; } = "";

    /// <summary>The palette whose rows a profile may name.</summary>
    public Palette Palette => _palettes.Open;

    /// <summary>Shows the profile of <paramref name="path"/> as <paramref name="text"/> says, until a file changes. Throws <see cref="FormatException"/> like loading it.</summary>
    public void Preview(RenderSettings settings, string path, string text)
    {
        var index = _profiles.FindIndex(known => known.Path == path);
        if (index < 0)
            return;
        var profile = AtmosphereFile.Parse(text, Path.GetFileNameWithoutExtension(path), path);
        CheckRows(path, profile);
        var profiles = _profiles.ToList();
        profiles[index] = (path, profile);
        settings.Atmosphere = new AtmosphereSet([.. profiles.Select(known => known.Profile)]);
        _profiles = profiles;
    }

    /// <summary>Reloads the profiles when the setting or a file changed. Returns true when <see cref="RenderSettings.Atmosphere"/> changed.</summary>
    public bool Poll(RenderSettings settings)
    {
        try
        {
            List(settings.AtmosphereFolder, _found);
            if (_name == settings.AtmosphereFolder && _files.SequenceEqual(_found))
                return false;
            // Taken first: a broken file is reported once, not every frame.
            (_name, _files, _found) = (settings.AtmosphereFolder, _found, _files);
            Version++;
            settings.Atmosphere = Load(_name, _files);
            Error = "";
            _log.WriteLine($"atmosphere reloaded: {_name} ({_files.Count} profile(s))");
            return true;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            Error = e.Message;
            _log.WriteLine($"atmosphere error: {e.Message} (keeping previous profiles)");
            return false;
        }
    }

    private void List(string name, List<(string Path, DateTime Written, long Length)> files)
    {
        files.Clear();
        if (name == RenderSettings.NoAtmosphere)
            return;
        var folder = new DirectoryInfo(Path.GetFullPath(Path.Combine(_palettes.BaseDirectory, name)));
        if (!folder.Exists)
            return;
        foreach (var file in folder.EnumerateFiles("*" + AtmosphereFile.Extension))
            files.Add((file.FullName, file.LastWriteTimeUtc, file.Length));
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
    }

    private AtmosphereSet? Load(string name, List<(string Path, DateTime Written, long Length)> files)
    {
        if (name == RenderSettings.NoAtmosphere)
        {
            _profiles = [];
            return null;
        }
        if (files.Count == 0)
            throw new FileNotFoundException($"scene.atmosphere = {name}: no {AtmosphereFile.Extension} files in {Path.GetFullPath(Path.Combine(_palettes.BaseDirectory, name))}");
        var profiles = new List<(string Path, AtmosphereProfile Profile)>();
        foreach (var (path, _, _) in files)
        {
            var profile = AtmosphereFile.Load(path);
            CheckRows(path, profile);
            profiles.Add((path, profile));
        }
        var set = new AtmosphereSet([.. profiles.Select(known => known.Profile)]);
        _profiles = profiles;
        return set;
    }

    private void CheckRows(string path, AtmosphereProfile profile)
    {
        CheckRow(path, "sky.row", profile.SkyRow);
        CheckRow(path, "ambient.row", profile.AmbientRow);
    }

    private void CheckRow(string path, string key, string? row)
    {
        if (row != null && row != MaterialEntry.NoRow && _palettes.Open.FindRow(row) == null)
            throw new FormatException($"{path}: {key}: palette {_palettes.OpenName} has no row '{row}'");
    }
}
