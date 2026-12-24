namespace ZEngine.Core.Scenes;

/// <summary>
/// Closes the scene and prefab files an editor has open: every method that changes them throws unless one of the editor's
/// commands is running. So nothing, extensions included, can change a scene without an undo step.
/// </summary>
internal sealed class SceneEditLock
{
    public bool IsOpen { get; set; }

    public void Check(string path)
    {
        if (!IsOpen)
            throw new InvalidOperationException($"{path} is open in the editor; change it inside a command (SceneDocument.Edit), so it can be undone");
    }
}
