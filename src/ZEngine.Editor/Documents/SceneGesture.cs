using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>
/// A change in progress, e.g. while the mouse drags a handle: each <see cref="Apply"/> starts again from the state at the
/// beginning, so it can compute its result from the whole way dragged. Ends with <see cref="Commit"/> or, on
/// <see cref="Dispose"/> without it, by taking everything back.
/// </summary>
public sealed class SceneGesture : IDisposable
{
    private readonly SceneDocument _document;
    private readonly IReadOnlyList<string> _selectedBefore;
    private readonly SceneFile[] _openBefore;
    private readonly WorldState? _worldBefore;
    private IReadOnlyList<FileChange> _changes = [];
    private bool _ended;

    internal SceneGesture(SceneDocument document, string name, FileSnapshot snapshot, IReadOnlyList<string> selectedBefore)
    {
        _document = document;
        Name = name;
        Snapshot = snapshot;
        _selectedBefore = selectedBefore;
        _openBefore = [.. document.Open.Select(open => open.File)];
        _worldBefore = document.WorldState;
    }

    /// <summary>Shown in the 编辑 menu; may change until <see cref="Commit"/>.</summary>
    public string Name { get; set; }

    internal FileSnapshot Snapshot { get; }

    private bool HasChanges => _changes.Count > 0 || _document.WorldState != _worldBefore;

    /// <summary>Replaces what this gesture did so far. False when it was refused; the scene is then as at the beginning.</summary>
    public bool Apply(Action<SceneEdit> change)
    {
        if (_ended)
            throw new InvalidOperationException("the drag has ended");
        var hadChanges = HasChanges;
        if (hadChanges)
        {
            TakeBack();
            _document.Recompose();
        }
        bool ok;
        ComposedScene? composed;
        try
        {
            ok = _document.TryChange(change, out composed);
        }
        catch
        {
            // A mistake in an extension or a file that cannot be read: no half of the change may stay.
            _changes = Changes();
            TakeBack();
            _document.Recompose();
            throw;
        }
        _changes = Changes();
        if (!ok)
            TakeBack();
        // The check of a change that holds composed the files as they are now; taking it back changed them again.
        if (HasChanges || hadChanges || !ok)
            _document.Recompose(ok ? composed : null);
        return ok;
    }

    /// <summary>Makes it one undo step; true also when nothing changed (then there is no step).</summary>
    public bool Commit()
    {
        End();
        if (!HasChanges)
            return true;
        _document.Forget(_changes);
        _document.History.Push(new SceneCommand(_document, Name, _changes, _selectedBefore, [.. _document.Selection.Ids], _openBefore, [.. _document.Open.Select(open => open.File)], _worldBefore, _document.WorldState));
        return true;
    }

    /// <summary>Ends it; without <see cref="Commit"/> everything is taken back.</summary>
    public void Dispose()
    {
        if (_ended)
            return;
        End();
        if (!HasChanges)
            return;
        TakeBack();
        _document.Recompose();
        _document.Selection.Set([.. _selectedBefore]);
        _document.Selection.Keep(id => _document.Composed.Find(id) != null);
    }

    private void End()
    {
        _ended = true;
        _document.EndGesture();
    }

    private IReadOnlyList<FileChange> Changes() => Snapshot.Changes(_document.AllFiles());

    private void TakeBack()
    {
        _document.Restore(_changes, forward: false);
        if (_worldBefore != null && _document.WorldState != _worldBefore)
            _document.SetWorld(_worldBefore);
        _document.Reopen(_openBefore);
        _changes = [];
    }
}

/// <summary>A scene edit on the undo stack: the entities before and after in every file it touched, the world around them, and what was selected.</summary>
internal sealed class SceneCommand(SceneDocument document, string name, IReadOnlyList<FileChange> changes, IReadOnlyList<string> selectedBefore, IReadOnlyList<string> selectedAfter, IReadOnlyList<SceneFile> openBefore, IReadOnlyList<SceneFile> openAfter, WorldState? worldBefore, WorldState? worldAfter) : IEditorCommand
{
    private IReadOnlyList<string> _selectedAfter = selectedAfter;

    public string Name { get; } = name;

    public IReadOnlyList<FileChange> Changes { get; } = changes;

    public void Undo()
    {
        // A command selects what it made only after it was pushed; redoing it should bring that selection back.
        if (document.Selection.Count > 0)
            _selectedAfter = [.. document.Selection.Ids];
        Run(false, openBefore, selectedBefore);
    }

    public void Redo() => Run(true, openAfter, _selectedAfter);

    private void Run(bool forward, IReadOnlyList<SceneFile> open, IReadOnlyList<string> selected)
    {
        document.Restore(Changes, forward);
        if (worldBefore != worldAfter)
            document.SetWorld((forward ? worldAfter : worldBefore)!);
        document.Forget(Changes);
        document.Reopen(open);
        document.Recompose();
        document.Selection.Set([.. selected.Where(id => document.Composed.Find(id) != null)]);
    }
}
