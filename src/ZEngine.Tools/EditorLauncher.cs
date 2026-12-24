#if DEBUG
using System.ComponentModel;
using System.Diagnostics;

namespace ZEngine.Tools;

/// <summary>Opens a file in an external editor: VS Code at the line when <c>code.cmd</c> is on PATH, else the shell default.</summary>
internal static class EditorLauncher
{
    /// <summary>Starts the editor without waiting for it; failures to start are ignored.</summary>
    public static void Open(string path, int line)
    {
        var info = HasCode() ? new ProcessStartInfo("cmd.exe", $"/c code -g \"{path}:{Math.Max(line, 1)}\"") { UseShellExecute = false, CreateNoWindow = true } : new ProcessStartInfo(path) { UseShellExecute = true };
        try
        {
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
        }
    }

    private static bool HasCode()
    {
        var paths = Environment.GetEnvironmentVariable("PATH") ?? "";
        return paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(directory => File.Exists(Path.Combine(directory, "code.cmd")));
    }
}
#endif
