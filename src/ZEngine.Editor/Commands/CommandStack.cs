namespace ZEngine.Editor;

/// <summary>One undoable change. It has already happened when it is pushed; <see cref="Redo"/> runs only after an <see cref="Undo"/>.</summary>
public interface IEditorCommand
{
    /// <summary>What people read in the 编辑 menu, e.g. <c>移动 3 个物体</c>.</summary>
    string Name { get; }

    void Undo();

    void Redo();

    /// <summary>False when only other files are changed: the scene then does not have to be saved because of it.</summary>
    bool ChangesScene => true;
}

/// <summary>The one undo stack of the editor: scene edits, and whatever else the editor or an extension changes. Not saved to disk.</summary>
public sealed class CommandStack
{
    private const int MaxCommands = 500;

    private readonly List<IEditorCommand> _commands = [];

    /// <summary>Oldest first. The ones from <see cref="Position"/> on are undone.</summary>
    public IReadOnlyList<IEditorCommand> Commands => _commands;

    /// <summary>How many commands are in effect.</summary>
    public int Position { get; private set; }

    /// <summary>Changes with every push, undo and redo.</summary>
    public int Version { get; private set; }

    /// <summary>Undo stops here: what was done before play mode began is not taken back while the game runs.</summary>
    internal int Floor { get; set; }

    public IEditorCommand? NextUndo => Position > Floor ? _commands[Position - 1] : null;

    public IEditorCommand? NextRedo => Position < _commands.Count ? _commands[Position] : null;

    /// <summary>Whether a change of the scene is in effect.</summary>
    internal bool HasSceneChanges
    {
        get
        {
            for (var i = 0; i < Position; i++)
            {
                if (_commands[i].ChangesScene)
                    return true;
            }
            return false;
        }
    }

    /// <summary>Adds a change that was just made; what was undone before can no longer be redone.</summary>
    public void Push(IEditorCommand done)
    {
        _commands.RemoveRange(Position, _commands.Count - Position);
        _commands.Add(done);
        if (_commands.Count > MaxCommands)
        {
            _commands.RemoveAt(0);
            Floor = Math.Max(Floor - 1, 0);
        }
        Position = _commands.Count;
        Version++;
    }

    public bool Undo()
    {
        if (NextUndo is not { } command)
            return false;
        command.Undo();
        Position--;
        Version++;
        return true;
    }

    public bool Redo()
    {
        if (NextRedo is not { } command)
            return false;
        command.Redo();
        Position++;
        Version++;
        return true;
    }

    /// <summary>Forgets what was undone.</summary>
    internal void DropRedo()
    {
        _commands.RemoveRange(Position, _commands.Count - Position);
        Version++;
    }

    public void Clear()
    {
        _commands.Clear();
        Position = 0;
        Floor = 0;
        Version++;
    }
}
