using System.Diagnostics;
using System.Text;

namespace ZCompare;

internal sealed record RunResult(int ExitCode, string Stdout, string Stderr, bool TimedOut)
{
    public string Output => Stderr.Length == 0 ? Stdout : Stdout + Stderr;
}

/// <summary>Thrown when the check itself cannot run (environment, git, cache, timeout): exit code 3, not a code problem.</summary>
internal sealed class CheckErrorException(string message) : Exception(message);

internal static class Runner
{
    /// <summary>Runs a child process to its end or the timeout (then the process tree is killed). Lines end with \n.</summary>
    public static RunResult Run(string file, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";   // build output is read as UTF-8; localized text would arrive in the console code page
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => Append(stdout, e.Data);
        process.ErrorDataReceived += (_, e) => Append(stderr, e.Data);
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new CheckErrorException($"cannot start '{file}': {e.Message}");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(true);
            process.WaitForExit();
            return new RunResult(-1, stdout.ToString(), stderr.ToString(), true);
        }
        process.WaitForExit();
        return new RunResult(process.ExitCode, stdout.ToString(), stderr.ToString(), false);
    }

    private static void Append(StringBuilder builder, string? line)
    {
        if (line == null)
            return;
        lock (builder)
            builder.Append(line).Append('\n');
    }
}
