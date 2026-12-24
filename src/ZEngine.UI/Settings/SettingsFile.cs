using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>
/// Keeps <see cref="UiSettings"/> in a text file on the player's machine. A missing or broken file never stops the game:
/// the defaults stand in, and <see cref="Problem"/> tells what was wrong. Changes are written shortly after the last one.
/// </summary>
public sealed class SettingsFile
{
    private const double SaveDelaySeconds = 0.5;

    private readonly UiSettings _settings;
    private readonly TextWriter _log;
    private int _savedVersion;
    private int _seenVersion;
    private double _wait;

    public SettingsFile(string path, UiSettings settings, TextWriter log)
    {
        Path = System.IO.Path.GetFullPath(path);
        _settings = settings;
        _log = log;
        Load();
        _savedVersion = _seenVersion = settings.Version;
    }

    public string Path { get; }

    /// <summary>What the player should know about the file as it was read; empty when it is fine or there was none yet.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>Where a game's settings go: <c>%APPDATA%/ZEngine/&lt;game&gt;/settings.params</c> (the platform's folder for application data elsewhere).</summary>
    public static string DefaultPath(string game) => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "ZEngine", game, "settings.params");

    /// <summary>Call once per frame: writes changes when none came for a moment.</summary>
    public void Update(double seconds)
    {
        if (_settings.Version != _seenVersion)
        {
            _seenVersion = _settings.Version;
            _wait = SaveDelaySeconds;
            return;
        }
        if (_seenVersion == _savedVersion)
            return;
        _wait -= seconds;
        if (_wait <= 0)
            Save();
    }

    /// <summary>Writes pending changes now (the game ends).</summary>
    public void Flush()
    {
        if (_settings.Version != _savedVersion)
            Save();
    }

    private void Load()
    {
        string text;
        try
        {
            text = File.ReadAllText(Path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            _log.WriteLine($"settings: no file yet, using the defaults ({Path})");
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.WriteLine($"settings: {Path} cannot be read, using the defaults: {e.Message}");
            Problem = "无法读取设置文件，已使用默认设置。";
            return;
        }
        var problems = _settings.Load(text);
        _log.WriteLine($"settings: {Path}");
        if (problems.Count == 0)
            return;
        foreach (var problem in problems)
            _log.WriteLine($"settings: {Path}: {problem} (using the default)");
        Problem = $"设置文件有 {problems.Count} 处无法识别，这几项已恢复默认。";
        KeepBroken(text);
    }

    // The next change overwrites the file; what could not be read stays next to it.
    private void KeepBroken(string text)
    {
        var copy = Path + ".broken";
        try
        {
            File.WriteAllText(copy, text);
            _log.WriteLine($"settings: the unreadable file is kept as {copy}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.WriteLine($"settings: could not keep a copy as {copy}: {e.Message}");
        }
    }

    private void Save()
    {
        _savedVersion = _seenVersion = _settings.Version;
        var temporary = $"{Path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(temporary, _settings.ToText());
            SafeFile.Move(temporary, Path, true);
            _log.WriteLine($"settings: saved {Path}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.WriteLine($"settings: not saved: {Path}: {e.Message}");
        }
    }
}
