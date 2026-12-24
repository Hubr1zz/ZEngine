using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tools;

/// <summary>
/// One <c>.atmos</c> file in the 大气 panel. <see cref="Set"/> shows a change at once; <see cref="Commit"/>, called when the
/// mouse or the text field is let go, writes it into the file as it is on disk by then, so other lines and other people's
/// changes stay. Nothing lives only in the tool.
/// </summary>
internal sealed class AtmosphereEdit
{
    private readonly AtmosphereSource _source;
    private readonly RenderSettings _settings;
    private readonly Dictionary<string, (string? Value, bool Tuned)> _pending = new(StringComparer.Ordinal);
    private readonly Stack<(string Before, string After)> _undo = [];
    private ParamDocument _document;

    public AtmosphereEdit(AtmosphereSource source, RenderSettings settings, string path)
    {
        (_source, _settings, Path) = (source, settings, path);
        _document = ParamDocument.Parse("");
        Reload();
    }

    public string Path { get; }

    /// <summary>Changes with what <see cref="TryGet"/> says.</summary>
    public int Revision { get; private set; }

    /// <summary>Why the last change is not in the file, or "".</summary>
    public string Error { get; private set; } = "";

    public bool CanUndo => _undo.Count > 0;

    /// <summary>The line of a key with the changes that are not written yet; false = the file leaves it out.</summary>
    public bool TryGet(string key, out ParamEntry entry) => _document.TryGet(key, out entry);

    /// <param name="value">Null deletes the line.</param>
    public void Set(string key, string? value, bool tuned)
    {
        _pending[key] = (value, tuned);
        Error = "";
        Show();
    }

    /// <summary>Writes what <see cref="Set"/> changed. A failure is in <see cref="Error"/>, and the change stays for the next try.</summary>
    public void Commit()
    {
        if (_pending.Count == 0 || Error.Length > 0)
            return;
        Try(() =>
        {
            var before = TextFile.Read(Path, out var hasBom);
            var document = ParamDocument.Parse(before);
            Apply(document);
            // The game refuses a file with a wrong value in it, so none is written.
            _ = AtmosphereFile.Parse(document.Text, System.IO.Path.GetFileNameWithoutExtension(Path), Path);
            if (document.Text != before)
            {
                TextFile.Write(Path, document.Text, hasBom);
                _undo.Push((before, document.Text));
            }
            _pending.Clear();
            _document = document;
            Revision++;
        });
    }

    /// <summary>Tries <see cref="Commit"/> again after a failure.</summary>
    public void Retry()
    {
        Error = "";
        Commit();
    }

    /// <summary>Takes the last written change back, unless the file was changed by somebody else since.</summary>
    public void Undo()
    {
        if (!_undo.TryPop(out var step))
            return;
        Try(() =>
        {
            if (TextFile.Read(Path, out var hasBom) != step.After)
            {
                _undo.Clear();
                throw new IOException("文件已在外部改过，撤销不了");
            }
            TextFile.Write(Path, step.Before, hasBom);
            _pending.Clear();
            Reload();
        });
    }

    /// <summary>The file changed on disk: reads it again, with the changes that are not written yet on top.</summary>
    public void Reload()
    {
        try
        {
            if (!ParamDocument.TryParse(TextFile.Read(Path, out _), out var document, out _))
                return; // the source tells the error
            _document = document;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        Show();
    }

    private void Show()
    {
        Apply(_document);
        Revision++;
        try
        {
            _source.Preview(_settings, Path, _document.Text);
        }
        catch (FormatException e) when (_pending.Count > 0)
        {
            Error = e.Message;
        }
        catch (FormatException)
        {
            // Wrong on disk, not changed here: the source tells it.
        }
    }

    private void Apply(ParamDocument document)
    {
        foreach (var (key, (value, tuned)) in _pending)
        {
            if (value == null)
                document.Remove(key);
            else if (document.TryGet(key, out _))
                document.Set(key, value, tuned);
            else
                document.Add(key, value, tuned);
        }
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Error = e.Message;
        }
    }
}
