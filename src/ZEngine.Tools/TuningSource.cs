using ZEngine.Core;

namespace ZEngine.Tools;

/// <summary>
/// One parameter file in the tuning panel: the document as on disk plus unsaved edits. Every edit is applied at once
/// through the same callback as file hot reload; <see cref="Save"/> re-reads the file and rewrites only the edited
/// lines (D19: values saved from the panel carry <c>@tuned</c>, the per-row toggle can add or remove it), so other
/// lines, comments, order and concurrent edits by others stay byte for byte. Nothing lives only in the tool: unsaved
/// edits are shown as such and are lost on exit.
/// </summary>
public sealed class TuningSource
{
    private readonly Action<ParamFile> _apply;
    private readonly ParamWatcher? _watcher;
    private readonly Dictionary<string, Edit> _edits = new(StringComparer.Ordinal);
    private ParamDocument _document;
    private int _seenVersion;

    private readonly record struct Edit(string Value, bool Tuned);

    /// <param name="apply">Applies a full parameter set (the hot reload path, e.g. <c>RenderSettings.Apply</c>).</param>
    /// <param name="watcher">The file's hot reload watcher; its reloads refresh this source (see <see cref="Poll"/>).</param>
    public TuningSource(string path, Action<ParamFile> apply, ParamWatcher? watcher = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _apply = apply;
        _watcher = watcher;
        _seenVersion = watcher?.Version ?? 0;
        _document = ParamDocument.Parse(File.ReadAllText(Path));
    }

    public string Path { get; }

    /// <summary>Changes whenever <see cref="Entries"/> or the edits changed, so views can keep what they derived.</summary>
    public int Revision { get; private set; }

    /// <summary>Entries as saved on disk, in file order.</summary>
    public IReadOnlyList<ParamEntry> Entries => _document.Entries;

    /// <summary>Keys whose value or tag differ from the file.</summary>
    public int EditCount => _edits.Count;

    /// <summary>True when the file changed on disk while there were unsaved edits (they were kept on top of it).</summary>
    public bool ChangedOnDiskWhileEdited { get; private set; }

    /// <summary>The entry as shown: the unsaved edit if any, else the file value.</summary>
    public ParamEntry Current(ParamEntry entry)
    {
        if (!_edits.TryGetValue(entry.Key, out var edit))
            return entry;
        return entry with { Value = edit.Value, Tuned = edit.Tuned };
    }

    public bool IsEdited(string key) => _edits.ContainsKey(key);

    /// <summary>Human edit of a value: applied immediately, marked <c>@tuned</c> on save.</summary>
    public void SetValue(string key, string value)
    {
        if (!ParamDocument.IsValidValue(value))
            return;
        Record(key, value, true);
        _apply(Effective());
    }

    /// <summary>Adds or removes the <c>@tuned</c> mark of a key (written on save; values are unchanged).</summary>
    public void SetTuned(string key, bool tuned)
    {
        if (!_document.TryGet(key, out var entry))
            return;
        Record(key, Current(entry).Value, tuned);
    }

    /// <summary>Drops the unsaved edit of one key and applies its file value again.</summary>
    public void Discard(string key)
    {
        if (!_edits.Remove(key))
            return;
        Revision++;
        ChangedOnDiskWhileEdited &= _edits.Count > 0;
        _apply(Effective());
    }

    /// <summary>Drops all unsaved edits and applies the file values again.</summary>
    public void Revert()
    {
        if (_edits.Count == 0)
            return;
        _edits.Clear();
        Revision++;
        ChangedOnDiskWhileEdited = false;
        _apply(_document.ToParamFile());
    }

    /// <summary>
    /// Writes the unsaved edits into the file as it is now on disk; returns the number of changed lines. Keys removed
    /// from the file meanwhile are skipped and reported in <paramref name="missing"/>. Throws <see cref="IOException"/>,
    /// with the edits kept, when the file is empty on disk (another program is rewriting it).
    /// </summary>
    public int Save(out IReadOnlyList<string> missing)
    {
        var skipped = new List<string>();
        missing = skipped;
        if (_edits.Count == 0)
            return 0;
        var text = TextFile.Read(Path, out var hasBom);
        // Same moment as in Reload: saving now would report every key as missing and drop the edits.
        if (text.Length == 0 && _document.Entries.Count > 0)
            throw new IOException("文件现在是空的，可能正被别的程序改写，稍后再保存");
        var document = ParamDocument.Parse(text);
        var changed = 0;
        foreach (var (key, edit) in _edits)
        {
            if (!document.TryGet(key, out var entry))
            {
                skipped.Add(key);
                continue;
            }
            if (entry.Value == edit.Value && entry.Tuned == edit.Tuned)
                continue;
            document.Set(key, edit.Value, edit.Tuned);
            changed++;
        }
        if (changed > 0)
            TextFile.Write(Path, document.Text, hasBom);
        _document = document;
        Revision++;
        _edits.Clear();
        ChangedOnDiskWhileEdited = false;
        return changed;
    }

    /// <summary>Picks up a reload of the watcher (the file changed on disk).</summary>
    public void Poll()
    {
        if (_watcher == null || _watcher.Version == _seenVersion)
            return;
        _seenVersion = _watcher.Version;
        Reload();
    }

    /// <summary>
    /// Re-reads the file. Edits that now equal the file are dropped; the remaining ones are applied again on top of the
    /// new file values (the hot reload has just applied the file alone).
    /// </summary>
    public void Reload()
    {
        string text;
        try
        {
            text = File.ReadAllText(Path);
        }
        catch (IOException)
        {
            return;
        }
        // Empty: truncated by a program that is about to write it. Taking it would drop every edit as "key gone".
        if (text.Length == 0)
            return;
        if (!ParamDocument.TryParse(text, out var document, out _))
            return; // the watcher has logged the error and keeps the previous values
        _document = document;
        Revision++;
        foreach (var key in _edits.Keys.ToArray())
        {
            if (!document.TryGet(key, out var entry) || (entry.Value == _edits[key].Value && entry.Tuned == _edits[key].Tuned))
                _edits.Remove(key);
        }
        if (_edits.Count == 0)
            return;
        ChangedOnDiskWhileEdited = true;
        _apply(Effective());
    }

    private void Record(string key, string value, bool tuned)
    {
        if (!_document.TryGet(key, out var entry))
            return;
        Revision++;
        if (entry.Value == value && entry.Tuned == tuned)
            _edits.Remove(key);
        else
            _edits[key] = new Edit(value, tuned);
    }

    private ParamFile Effective()
    {
        var document = ParamDocument.Parse(_document.Text);
        foreach (var (key, edit) in _edits)
            document.Set(key, edit.Value, edit.Tuned);
        return document.ToParamFile();
    }
}
