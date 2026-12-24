using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>A folder with <c>.ui</c> and <c>.style</c> files; messages name its files as <paramref name="Shown"/>/file.</summary>
public sealed record UiFolder(string Directory, string Shown)
{
    // A path that already is in its full form can be polled without allocating.
    public string Directory { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directory));

    /// <summary>The engine's own screens and style in the repository at <paramref name="root"/>; null in a published game.</summary>
    public static UiFolder? Engine(string? root) => Of(root, "src/ZEngine.UI/Screens");

    /// <summary>A folder named relative to the repository root.</summary>
    public static UiFolder? Of(string? root, string path) => root == null ? null : new UiFolder(Path.Combine(root, path), path);
}

/// <summary>A <c>.ui</c> file the game can open. <paramref name="IsGame"/>: in the game's own folder, not the engine's.</summary>
public sealed record UiScreenFile(string Name, string Path, string Shown, bool IsGame);

/// <summary>
/// Finds and loads the screens and the style of a game: first in its <c>assets/ui</c> folder, then among the engine's own
/// (<c>src/ZEngine.UI/Screens</c>, or the copies compiled in). Hot reload: an edited file replaces the open screen, a
/// broken edit keeps the last good one and is told once as <c>path:line: problem</c>.
/// </summary>
public sealed class UiScreens
{
    private const double PollSeconds = 0.25;

    private readonly UiFolder? _game;
    private readonly UiFolder? _engine;
    private readonly string? _gameStylePath;
    private readonly string? _engineStylePath;
    private readonly Action<string, string?> _told;
    private readonly Dictionary<string, Entry> _screens = new(StringComparer.Ordinal);
    private DateTime _gameStyle;
    private DateTime _engineStyle;
    private double _wait;

    private sealed class Entry
    {
        public required string Path;
        public DateTime Written;
        public UiScreen? Screen;
    }

    /// <param name="game">The game's folder; null when there is none.</param>
    /// <param name="engine">The engine's folder in the repository; null in a published game, which uses the compiled-in copies.</param>
    /// <param name="told">Told after a file was read again: its path and the error, or null when it is in use.</param>
    public UiScreens(UiFolder? game, UiFolder? engine, UiSettings settings, Action<string, string?> told)
    {
        _game = game;
        _engine = engine;
        _gameStylePath = StylePath(game);
        _engineStylePath = StylePath(engine);
        _told = told;
        Settings = settings;
        Style = UiStyle.CreateDefault();
        ReloadStyle();
    }

    public UiSettings Settings { get; }

    public UiStyle Style { get; private set; }

    /// <summary>Goes up when a screen or the style was read again; open screens then have to be taken anew with <see cref="Open"/>.</summary>
    public int Version { get; private set; }

    /// <summary>The files screens are read from, the game's first. One the game has itself hides the engine's of that name.</summary>
    public IReadOnlyList<UiScreenFile> List()
    {
        var files = new List<UiScreenFile>();
        foreach (var folder in new[] { _game, _engine })
        {
            if (folder == null || !Directory.Exists(folder.Directory))
                continue;
            foreach (var path in Directory.EnumerateFiles(folder.Directory, "*" + UiDocument.Extension).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!files.Exists(file => file.Name == name))
                    files.Add(new UiScreenFile(name, path, Shown(path), folder == _game));
            }
        }
        return files;
    }

    /// <summary>Builds a screen from a text that need not be in its file yet (editor); throws <see cref="FormatException"/> like <see cref="Open"/>.</summary>
    public UiScreen Build(UiScreenFile file, string text) => Load(file.Name, file.Shown, text);

    public bool Has(string name) => FindFile(name + UiDocument.Extension) != null || UiResources.Has(name + UiDocument.Extension);

    /// <summary>A fresh copy of a screen; throws <see cref="FormatException"/> or an <see cref="IOException"/> when there is no usable file.</summary>
    public UiScreen Open(string name)
    {
        var file = name + UiDocument.Extension;
        var path = FindFile(file);
        if (!_screens.TryGetValue(name, out var entry) || entry.Path != (path ?? file))
            _screens[name] = entry = new Entry { Path = path ?? file };
        if (path == null)
            return entry.Screen = Load(name, file, UiResources.Read(file));
        entry.Written = File.GetLastWriteTimeUtc(path);
        return entry.Screen = Load(name, Shown(path), File.ReadAllText(path));
    }

    /// <summary>Looks at the files of the screens opened so far and of the style, a few times per second, without allocating when nothing changed.</summary>
    public void Poll(double seconds)
    {
        _wait -= seconds;
        if (_wait > 0)
            return;
        _wait = PollSeconds;
        if (StyleTime(_gameStylePath) != _gameStyle || StyleTime(_engineStylePath) != _engineStyle)
            ReloadStyle();
        foreach (var (name, entry) in _screens)
        {
            // Files that were compiled in have no write time.
            if (entry.Written == default || File.GetLastWriteTimeUtc(entry.Path) == entry.Written)
                continue;
            Reload(name, entry);
        }
    }

    private void Reload(string name, Entry entry)
    {
        var written = File.GetLastWriteTimeUtc(entry.Path);
        try
        {
            entry.Screen = Load(name, Shown(entry.Path), File.ReadAllText(entry.Path));
            Version++;
            _told(Shown(entry.Path), null);
        }
        catch (FormatException e)
        {
            _told(Shown(entry.Path), e.Message);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            _told(Shown(entry.Path), e.Message);
        }
        catch (IOException)
        {
            return; // still being written: the next poll reads it
        }
        entry.Written = written;
    }

    /// <summary>The last good version of a screen that was opened before, built anew from its text and the current style.</summary>
    internal UiScreen Again(UiScreen open) => UiScreen.Load(open.Name, _screens.TryGetValue(open.Name, out var entry) && entry.Screen != null ? entry.Screen.Document : open.Document, Style, Settings, Has);

    private UiScreen Load(string name, string shown, string text) => UiScreen.Load(name, UiDocument.Parse(shown, text), Style, Settings, Has);

    private void ReloadStyle()
    {
        var gameTime = StyleTime(_gameStylePath);
        var engineTime = StyleTime(_engineStylePath);
        var hasEngine = engineTime != default;
        var changed = _gameStyle != default || _engineStyle != default;
        var path = UiStyle.FileName;
        if (hasEngine)
            path = _engineStylePath!;
        if (gameTime != default)
            path = _gameStylePath!;
        try
        {
            // The engine's style is the complete one; the game's only says what it changes.
            var texts = new List<(string Path, string Text)> { (UiStyle.FileName, hasEngine ? File.ReadAllText(_engineStylePath!) : UiResources.Read(UiStyle.FileName)) };
            if (gameTime != default)
                texts.Add((Shown(_gameStylePath!), File.ReadAllText(_gameStylePath!)));
            Style = UiStyle.Parse(texts);
            Version++;
            if (changed)
                _told(Shown(path), null);
        }
        catch (FormatException e)
        {
            _told(Shown(path), e.Message);
        }
        catch (Exception e) when (e is FileNotFoundException or UnauthorizedAccessException)
        {
            _told(Shown(path), e.Message);
        }
        catch (IOException)
        {
            return; // still being written: the next poll reads it
        }
        (_gameStyle, _engineStyle) = (gameTime, engineTime);
    }

    private static string? StylePath(UiFolder? folder) => folder == null ? null : Path.Combine(folder.Directory, UiStyle.FileName);

    /// <summary>When the folder's style was written; default without one.</summary>
    private static DateTime StyleTime(string? path)
    {
        if (path == null)
            return default;
        var time = File.GetLastWriteTimeUtc(path);
        return time.Year > 1601 ? time : default; // 1601 is what a missing file gives
    }

    private string? FindFile(string file) => FindFile(_game, file) ?? FindFile(_engine, file);

    private static string? FindFile(UiFolder? folder, string file)
    {
        if (folder == null)
            return null;
        var path = Path.Combine(folder.Directory, file);
        return File.Exists(path) ? path : null;
    }

    private string Shown(string path) => Shown(_game, path) ?? Shown(_engine, path) ?? path;

    private static string? Shown(UiFolder? folder, string path) => folder != null && Path.GetDirectoryName(path) == folder.Directory ? $"{folder.Shown}/{Path.GetFileName(path)}" : null;
}
