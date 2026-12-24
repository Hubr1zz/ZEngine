namespace ZEngine.Core;

/// <summary>
/// Polls a parameter file's timestamp and size once per call (no FileSystemWatcher, no threads).
/// On change the file is re-read; a parse error keeps the previous values and logs one line. An empty file counts as
/// still being written and is looked at again on the next call.
/// </summary>
public sealed class ParamWatcher
{
    private readonly TextWriter _log;
    private DateTime _lastWrite;
    private long _lastLength;

    public ParamWatcher(string path, TextWriter log)
    {
        Path = path;
        _log = log;
        (_lastWrite, _lastLength) = Stamp();
        Current = ParamFile.Load(path);
    }

    public string Path { get; }

    public ParamFile Current { get; private set; }

    /// <summary>Parse error of the last change (previous values kept), or null after a successful load.</summary>
    public string? LastError { get; private set; }

    /// <summary>Incremented on every successful reload.</summary>
    public int Version { get; private set; }

    /// <summary>Incremented on every failed reload (see <see cref="LastError"/>).</summary>
    public int ErrorVersion { get; private set; }

    /// <summary>Checks the file; returns true when new values were loaded.</summary>
    public bool Poll()
    {
        var (write, length) = Stamp();
        if (write == _lastWrite && length == _lastLength)
            return false;
        string text;
        try
        {
            text = File.ReadAllText(Path);
        }
        catch (IOException)
        {
            // Still being written by an editor; retry next poll.
            return false;
        }
        // A program that truncates the file before writing it shows it empty for a moment. Empty parses fine, so taking
        // it would tell everyone that all keys are gone; wait for the content instead.
        if (text.Length == 0)
            return false;
        _lastWrite = write;
        _lastLength = length;
        if (!ParamFile.TryParse(text, out var file, out var error))
        {
            _log.WriteLine($"params error: {Path}: {error} (keeping previous values)");
            LastError = error;
            ErrorVersion++;
            return false;
        }
        Current = file;
        LastError = null;
        Version++;
        _log.WriteLine($"params reloaded: {Path}");
        return true;
    }

    private (DateTime Write, long Length) Stamp()
    {
        var info = new FileInfo(Path);
        if (!info.Exists)
            return (DateTime.MinValue, -1);
        return (info.LastWriteTimeUtc, info.Length);
    }
}
