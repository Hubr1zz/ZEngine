namespace ZEngine.Core;

/// <summary>
/// The only place allowed to rename a file over an existing one (BannedSymbols.txt at the repository root). Doing that while
/// another thread closes the same file can deadlock the exFAT driver of Windows: every program that touches the drive hangs
/// until the power is cut. One replacement runs at a time, across all ZEngine processes of the user session.
/// </summary>
public static class SafeFile
{
    private static readonly Mutex _replacing = new(false, "ZEngine.SafeFile.Replace");

    /// <summary>Moves the finished, closed file <paramref name="temporary"/> to <paramref name="path"/>; an existing file is an error unless <paramref name="replace"/> is set.</summary>
    public static void Move(string temporary, string path, bool replace)
    {
        try
        {
            _replacing.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // Another process ended inside Move. The mutex is ours now, and a rename leaves no half-done state behind.
        }
        try
        {
#pragma warning disable RS0030 // the serialized call the ban points to
            File.Move(temporary, path, replace);
#pragma warning restore RS0030
        }
        finally
        {
            _replacing.ReleaseMutex();
        }
    }
}
