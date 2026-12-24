using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// Hot reload of the theme file (<c>Theme/editor.theme</c>). Looks at the file's write time a few times per second without
/// allocating; a broken file keeps the previous theme and tells what is wrong.
/// </summary>
internal sealed class ThemeWatcher
{
    private const double PollSeconds = 0.25;

    private DateTime _seen;
    private double _wait;

    public ThemeWatcher(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    /// <summary>What is wrong with the file as it is now; empty when it is loaded.</summary>
    public string Error { get; private set; } = "";

    /// <summary>True when the file changed: then <paramref name="theme"/> is the new theme, or null when it could not be read (<see cref="Error"/>).</summary>
    public bool Poll(double deltaSeconds, out UiTheme? theme)
    {
        theme = null;
        _wait -= deltaSeconds;
        if (_wait > 0)
            return false;
        _wait = PollSeconds;
        var written = File.GetLastWriteTimeUtc(Path);
        if (written == _seen)
            return false;
        try
        {
            if (UiTheme.TryParse(File.ReadAllText(Path), out var parsed, out var error))
                theme = parsed;
            Error = error;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            Error = e.Message;
        }
        catch (IOException)
        {
            return false; // still being written: the next poll reads it
        }
        _seen = written;
        return true;
    }
}
