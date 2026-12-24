using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>
/// Loads the open / closed palettes named by scene.palette_open / scene.palette_closed and polls them for hot reload
/// (timestamp and size, once per call; no threads). Paths are relative to <see cref="BaseDirectory"/> (the params
/// file's folder); "default" selects <see cref="Palette.Default"/>. A broken file on reload keeps the previous palette.
/// The palettes the regions of a scene name (<see cref="PaletteComponent"/>, paths from the asset root) come from here too
/// (<see cref="For"/>) and are polled the same way.
/// </summary>
public sealed class PaletteSource
{
    private readonly TextWriter _log;
    private Stamp _openStamp;
    private Stamp _closedStamp;

    // The editor builds scenes on a background thread too.
    private readonly Lock _gate = new();

    /// <summary>Files of the regions' palettes by full path, read once; one that could not be read has its error instead.</summary>
    private readonly Dictionary<string, (Palette? Palette, string Error, Stamp Stamp)> _files = [];
    private ComposedScene? _scene;
    private string _assetRoot = "";

    /// <summary>Loads both palettes; throws (<see cref="FormatException"/>, <see cref="FileNotFoundException"/>) on errors.</summary>
    public PaletteSource(RenderSettings settings, string baseDirectory, TextWriter log)
    {
        _log = log;
        BaseDirectory = baseDirectory;
        OpenName = settings.PaletteOpen;
        ClosedName = settings.PaletteClosed;
        (Open, _openStamp) = Load(OpenName);
        (Closed, _closedStamp) = Load(ClosedName);
        Current = new PaletteSet(Open, Closed, RegionPalettes.None);
    }

    public string BaseDirectory { get; }

    /// <summary>For the editor: a region whose palettes cannot be used shows the world's and is listed in <see cref="RegionPalettes.Problems"/>, instead of an error for the whole scene.</summary>
    public bool IsLenient { get; init; }

    public string OpenName { get; private set; }

    public string ClosedName { get; private set; }

    public Palette Open { get; private set; }

    public Palette Closed { get; private set; }

    /// <summary>What <see cref="For"/> gave last, with the reloads since.</summary>
    public PaletteSet Current { get; private set; }

    /// <summary>
    /// The palettes <paramref name="scene"/> is drawn with, from now on polled for it. Throws
    /// <see cref="FormatException"/> or <see cref="FileNotFoundException"/> when a region's palette cannot be read or the
    /// palettes do not have the same rows (<see cref="RegionPalettes.CheckRows"/>).
    /// </summary>
    public PaletteSet For(ComposedScene? scene, string assetRoot)
    {
        lock (_gate)
        {
            var set = Read(scene, assetRoot);
            (_scene, _assetRoot, Current) = (scene, assetRoot, set);
            return set;
        }
    }

    /// <summary>Full path of a palette setting, or null for the built-in palette.</summary>
    public string? ResolvePath(string name)
    {
        if (name == PaletteFile.BuiltinName)
            return null;
        return Path.GetFullPath(Path.Combine(BaseDirectory, name));
    }

    /// <summary>
    /// Reloads a palette whose setting or file changed. Returns true when <see cref="Current"/> changed
    /// (logs "palette reloaded: path"); errors are logged and the previous palettes are kept.
    /// </summary>
    public bool Poll(RenderSettings settings)
    {
        lock (_gate)
        {
            var (open, closed) = (Open, Closed);
            if (!Reload(settings))
                return false;
            try
            {
                Current = Read(_scene, _assetRoot);
                return true;
            }
            catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
            {
                _log.WriteLine($"palette error: {e.Message} (keeping previous palettes)");
                (Open, Closed) = (open, closed);
                return false;
            }
        }
    }

    private bool Reload(RenderSettings settings)
    {
        var changed = false;
        if (settings.PaletteOpen != OpenName || StampOf(settings.PaletteOpen) != _openStamp)
            changed |= TryReload(settings.PaletteOpen, isOpen: true);
        if (settings.PaletteClosed != ClosedName || StampOf(settings.PaletteClosed) != _closedStamp)
            changed |= TryReload(settings.PaletteClosed, isOpen: false);
        foreach (var (path, file) in _files)
        {
            if (StampOfFile(path) != file.Stamp)
                changed |= TryReloadFile(path);
        }
        return changed;
    }

    private bool TryReloadFile(string path)
    {
        // As in TryReload: a broken file is reported once.
        var stamp = StampOfFile(path);
        try
        {
            _files[path] = (LoadFile(path), "", stamp);
            _log.WriteLine($"palette reloaded: {path}");
            return true;
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            var previous = _files[path].Palette;
            _files[path] = (previous, e.Message, stamp);
            _log.WriteLine(previous == null ? $"palette error: {e.Message}" : $"palette error: {e.Message} (keeping previous palette)");
            return previous == null;
        }
    }

    private PaletteSet Read(ComposedScene? scene, string assetRoot)
    {
        var used = new List<(string Source, Palette Palette)> { (OpenName, Open), (ClosedName, Closed) };
        var world = new PalettePair(Open, ResolvePath(ClosedName) == ResolvePath(OpenName) ? Open : Closed);
        var regions = RegionPalettes.FromScene(scene, world, reference =>
        {
            var palette = Find(Path.GetFullPath(Path.Combine(assetRoot, reference)));
            // A lenient source compares them with the world's on its own.
            if (!IsLenient)
                used.Add((reference, palette));
            return palette;
        }, IsLenient);
        if (regions.Pairs.Count > 0)
            RegionPalettes.CheckRows(used);
        return new PaletteSet(Open, Closed, regions);
    }

    private Palette Find(string path)
    {
        if (path == ResolvePath(OpenName))
            return Open;
        if (path == ResolvePath(ClosedName))
            return Closed;
        if (_files.TryGetValue(path, out var known))
            return known.Palette ?? throw new FormatException(known.Error);
        var stamp = StampOfFile(path);
        try
        {
            var palette = LoadFile(path);
            _files.Add(path, (palette, "", stamp));
            return palette;
        }
        catch (Exception e) when (IsLenient && e is (IOException or FormatException or UnauthorizedAccessException))
        {
            // Polled like the others: the region gets its palettes once the file is right.
            _files.Add(path, (null, e.Message, stamp));
            throw;
        }
    }

    private static Palette LoadFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"palette file not found: {path}", path);
        return PaletteFile.Load(path);
    }

    private bool TryReload(string name, bool isOpen)
    {
        var stamp = StampOf(name);
        // Remember the stamp even on failure, so a broken file is reported once, not every frame.
        if (isOpen)
        {
            OpenName = name;
            _openStamp = stamp;
        }
        else
        {
            ClosedName = name;
            _closedStamp = stamp;
        }
        Palette palette;
        try
        {
            (palette, _) = Load(name);
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            _log.WriteLine($"palette error: {e.Message} (keeping previous palette)");
            return false;
        }
        if (isOpen)
            Open = palette;
        else
            Closed = palette;
        _log.WriteLine($"palette reloaded: {ResolvePath(name) ?? PaletteFile.BuiltinName}");
        return true;
    }

    private (Palette Palette, Stamp Stamp) Load(string name)
    {
        var path = ResolvePath(name);
        if (path == null)
            return (Palette.Default, default);
        var stamp = StampOf(name);
        return (LoadFile(path), stamp);
    }

    private Stamp StampOf(string name)
    {
        var path = ResolvePath(name);
        return path == null ? default : StampOfFile(path);
    }

    private static Stamp StampOfFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return new Stamp(DateTime.MinValue, -1);
        return new Stamp(info.LastWriteTimeUtc, info.Length);
    }

    private readonly record struct Stamp(DateTime Write, long Length);
}
