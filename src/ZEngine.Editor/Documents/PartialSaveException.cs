namespace ZEngine.Editor;

/// <summary>
/// <see cref="SceneDocument.Save"/> replaced some files and then could not go on: <see cref="Written"/> are on disk, the
/// others are as before and still count as unsaved. The inner exception is what stopped it.
/// </summary>
public sealed class PartialSaveException(IReadOnlyList<string> written, Exception inner) : IOException(inner.Message, inner)
{
    /// <summary>The paths that were written or deleted before the save stopped.</summary>
    public IReadOnlyList<string> Written { get; } = written;
}
