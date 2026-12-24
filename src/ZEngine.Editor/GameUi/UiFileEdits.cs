using ZEngine.Core;
using ZEngine.UI;

namespace ZEngine.Editor;

/// <summary>
/// The <c>.ui</c> file open in the 界面 panel. A change is written to the file at once and becomes one undo step; while a
/// widget is still dragged it is only shown (<see cref="Preview"/>). A text the game could not load is never written.
/// </summary>
internal sealed class UiFileEdits
{
    private const double PollSeconds = 0.25;

    private readonly UiScreens _screens;
    private readonly Func<CommandStack> _history;
    private readonly Action<string> _tell;
    private string _saved;
    private string _pendingName = "";
    private DateTime _written;
    private double _wait;

    /// <param name="history">The undo stack in use; another one once another scene is open.</param>
    /// <param name="tell">Shows a problem to the person.</param>
    /// <exception cref="FormatException">The file cannot be used as it is.</exception>
    public UiFileEdits(UiScreenFile file, UiScreens screens, Func<CommandStack> history, Action<string> tell)
    {
        File = file;
        _screens = screens;
        _history = history;
        _tell = tell;
        _written = System.IO.File.GetLastWriteTimeUtc(file.Path);
        _saved = System.IO.File.ReadAllText(file.Path);
        Screen = screens.Build(file, _saved);
    }

    public UiScreenFile File { get; }

    /// <summary>The screen as it is shown: the last text that could be loaded, unsaved dragging included.</summary>
    public UiScreen Screen { get; private set; }

    public UiDocument Document => Screen.Document;

    /// <summary>Why the text on disk cannot be used (<c>path:line: problem</c>), or null. The panel then shows the last good text and takes no edits.</summary>
    public string? Error { get; private set; }

    /// <summary>Goes up when <see cref="Screen"/> is another one.</summary>
    public int Version { get; private set; }

    /// <summary>A dragged value is shown but not written yet.</summary>
    public bool IsPreviewing => Document.Text != _saved && Error == null;

    /// <summary>Makes a change that is complete: writes it and adds the undo step. False when it was refused.</summary>
    public bool Edit(string name, Func<UiDocument, string> change) => Preview(name, change) && Commit();

    /// <summary>Shows a change of a widget that is still being used; <see cref="Commit"/> writes the last one.</summary>
    public bool Preview(string name, Func<UiDocument, string> change)
    {
        if (Error != null || !File.IsGame)
            return false;
        try
        {
            Show(_screens.Build(File, change(Document)));
            _pendingName = name;
            return true;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or KeyNotFoundException)
        {
            _tell($"没有改：{e.Message}");
            return false;
        }
    }

    /// <summary>Writes what <see cref="Preview"/> showed, as one undo step; true when the file now says it.</summary>
    public bool Commit()
    {
        if (!IsPreviewing)
            return true;
        var step = new UiFileEdit(_pendingName, File, _saved, Document.Text, _tell);
        if (!step.Write(_saved, Document.Text))
        {
            Read();
            return false;
        }
        _saved = Document.Text;
        _written = System.IO.File.GetLastWriteTimeUtc(File.Path);
        _history().Push(step);
        return true;
    }

    /// <summary>Takes over what another program or an undo wrote.</summary>
    /// <param name="now">Looks at once instead of a few times per second.</param>
    public void Poll(double seconds, bool now)
    {
        _wait -= seconds;
        if (IsPreviewing || !now && _wait > 0)
            return;
        _wait = PollSeconds;
        if (System.IO.File.GetLastWriteTimeUtc(File.Path) != _written)
            Read();
    }

    /// <summary>Builds the screen again (the style changed); this can also make the file usable, or stop it being so.</summary>
    public void Rebuild()
    {
        Commit();
        Read();
    }

    private void Read()
    {
        try
        {
            _written = System.IO.File.GetLastWriteTimeUtc(File.Path);
            var text = System.IO.File.ReadAllText(File.Path);
            var screen = _screens.Build(File, text);
            (_saved, Error) = (text, null);
            Show(screen);
        }
        catch (FormatException e)
        {
            Error = e.Message;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            Error = $"{File.Shown} 已被删除";
        }
        catch (UnauthorizedAccessException e)
        {
            Error = e.Message;
        }
        catch (IOException)
        {
            _written = default; // still being written: the next poll reads it
        }
    }

    private void Show(UiScreen screen)
    {
        Screen = screen;
        Version++;
    }
}

/// <summary>One change of a <c>.ui</c> file. It is only taken back while the file still says what the change wrote.</summary>
internal sealed class UiFileEdit(string name, UiScreenFile file, string before, string after, Action<string> tell) : IEditorCommand
{
    public string Name => $"{name}（{file.Name}.ui）";

    public bool ChangesScene => false;

    public void Undo() => Write(after, before);

    public void Redo() => Write(before, after);

    /// <summary>Replaces the text of the file; false, with a message, when it no longer is <paramref name="expected"/> or cannot be written.</summary>
    public bool Write(string expected, string wanted)
    {
        try
        {
            if (File.ReadAllText(file.Path) != expected)
            {
                tell($"{file.Shown} 在别处被改过，没有动它");
                return false;
            }
            Save(file.Path, wanted);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            tell($"写不了 {file.Shown}：{e.Message}");
            return false;
        }
    }

    /// <summary>Writes a <c>.ui</c> file whole or not at all.</summary>
    public static void Save(string path, string text)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text);
        SafeFile.Move(temporary, path, replace: true);
    }
}
