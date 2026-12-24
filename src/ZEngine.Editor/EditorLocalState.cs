using System.Text;

namespace ZEngine.Editor;

/// <summary>
/// What belongs to this computer, not to the project: the panel layout (<c>layout.ini</c>), which panels are open and the last
/// scene (<c>editor.local</c>, one <c>key = value</c> per line). Losing it only loses the arrangement.
/// </summary>
internal sealed class EditorLocalState
{
    private const string SceneKey = "scene";
    private const string ClosedKey = "closed.";

    private readonly string _folder;
    private readonly SortedDictionary<string, string> _values = new(StringComparer.Ordinal);

    public EditorLocalState(string folder)
    {
        _folder = folder;
        foreach (var line in ReadLines(StatePath))
        {
            var at = line.IndexOf('=');
            if (at > 0)
                _values[line[..at].Trim()] = line[(at + 1)..].Trim();
        }
    }

    /// <summary>Full path of the scene that was open last, or null.</summary>
    public string? LastScene
    {
        get => _values.GetValueOrDefault(SceneKey);
        set => Set(SceneKey, value ?? "");
    }

    private string StatePath => Path.Combine(_folder, "editor.local");

    private string LayoutPath => Path.Combine(_folder, "layout.ini");

    public bool IsOpen(string panel) => !_values.TryGetValue(Key(panel), out var closed) || closed != "1";

    public void SetOpen(string panel, bool open)
    {
        if (IsOpen(panel) != open)
            Set(Key(panel), open ? "0" : "1");
    }

    /// <summary>For a panel the person has not opened or closed yet.</summary>
    public void SetDefaultOpen(string panel, bool open)
    {
        if (!open && !_values.ContainsKey(Key(panel)))
            _values[Key(panel)] = "1";
    }

    public string? ReadLayout()
    {
        try
        {
            return File.Exists(LayoutPath) ? File.ReadAllText(LayoutPath) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void WriteLayout(string layout) => Write(LayoutPath, layout);

    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);

    // Asked every frame, so the text is only made once.
    private string Key(string panel)
    {
        if (!_keys.TryGetValue(panel, out var key))
            _keys.Add(panel, key = ClosedKey + panel);
        return key;
    }

    private void Set(string key, string value)
    {
        if (_values.TryGetValue(key, out var known) && known == value)
            return;
        _values[key] = value;
        Write(StatePath, string.Concat(_values.Select(entry => $"{entry.Key} = {entry.Value}\n")));
    }

    private static string[] ReadLines(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Write(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only the arrangement is lost.
        }
    }
}
