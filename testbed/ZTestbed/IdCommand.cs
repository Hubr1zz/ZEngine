using System.Diagnostics;
using System.Text;
using ZEngine.Core.Ids;
using ZEngine.Runtime;

namespace ZTestbed;

/// <summary>
/// <c>ZTestbed ids ...</c>: the D17 id tools (<c>docs/并行开发设计.md</c> 4.3, 4.4). Files come from git (tracked plus
/// untracked, not ignored); the base commit defaults to the merge base of HEAD with main (or master, or origin's).
/// Exit codes: 0 success, 1 check failed or command refused, 2 bad arguments, 3 git unavailable.
/// </summary>
internal static class IdCommand
{
    public const string Name = "ids";
    public const int EnvironmentError = 3;

    public const string Usage = """
        ZTestbed ids list                       all declared ids with their locations
        ZTestbed ids refs <id>                  declaration and textual references of an id
        ZTestbed ids rename <old> <new>         rewrite every reference, append a rename record to ids/<module>.ids
        ZTestbed ids delete <id>                refuse while referenced; else reserve the name in ids/<module>.ids
        ZTestbed ids apply                      rewrite leftover renamed-away names to their new ids (after a rebase)
        ZTestbed ids check [--base <rev>]       compare with the base commit's ids, resolve all references
        """;

    public static int Run(string[] args, string? root)
    {
        if (root == null)
        {
            Console.Error.WriteLine("error: repository root not found (no ZEngine.slnx above the executable or working directory)");
            return ExitCodes.ArgumentError;
        }
        var command = args.Length > 0 ? args[0] : "";
        var baseRev = TakeOption(ref args, "--base");
        var expected = command switch
        {
            "list" or "check" or "apply" => 1,
            "refs" or "delete" => 2,
            "rename" => 3,
            _ => -1,
        };
        if (expected != args.Length || (baseRev != null && command is not ("check" or "delete")))
        {
            Console.Error.WriteLine("error: bad arguments");
            Console.Error.WriteLine(Usage);
            return ExitCodes.ArgumentError;
        }
        try
        {
            var workspace = new IdWorkspace(root, Git.ListFiles(root));
            return command switch
            {
                "list" => List(workspace),
                "refs" => Refs(workspace, args[1]),
                "rename" => Print(workspace.Rename(args[1], args[2])),
                "apply" => Print(workspace.ApplyRenames()),
                "delete" => Print(workspace.Delete(args[1], Git.BaseDeclarations(root, baseRev).Select(d => d.Id).ToHashSet(StringComparer.Ordinal))),
                _ => Check(workspace, root, baseRev),
            };
        }
        catch (GitException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return EnvironmentError;
        }
    }

    private static int List(IdWorkspace workspace)
    {
        foreach (var declaration in workspace.Declarations.OrderBy(d => d.Id, StringComparer.Ordinal))
            Console.WriteLine($"{declaration.Id}  {declaration.Location}");
        return ExitCodes.Success;
    }

    private static int Refs(IdWorkspace workspace, string id)
    {
        foreach (var declaration in workspace.Declarations.Where(d => d.Id == id))
            Console.WriteLine($"declared {declaration.Location}");
        var retired = workspace.RetiredReason(id);
        if (retired != null)
            Console.WriteLine($"{id} is {retired}");
        foreach (var reference in workspace.References(id))
            Console.WriteLine(reference);
        var mentions = workspace.DocumentMentions(id);
        if (mentions.Count > 0)
            Console.WriteLine("mentioned in docs (not references, never rewritten):");
        foreach (var mention in mentions)
            Console.WriteLine("  " + mention);
        return ExitCodes.Success;
    }

    private static int Check(IdWorkspace workspace, string root, string? baseRev)
    {
        var problems = workspace.Check(Git.BaseDeclarations(root, baseRev));
        foreach (var problem in problems)
            Console.WriteLine(problem);
        return problems.Count == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private static int Print(IdToolResult result)
    {
        var output = result.Success ? Console.Out : Console.Error;
        foreach (var message in result.Messages)
            output.WriteLine(message);
        return result.Success ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private static string? TakeOption(ref string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0 || index + 1 >= args.Length)
            return null;
        var value = args[index + 1];
        args = [.. args[..index], .. args[(index + 2)..]];
        return value;
    }

    private sealed class GitException(string message) : Exception(message);

    private static class Git
    {
        public static IEnumerable<string> ListFiles(string root) => Run(root, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"]).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal);

        /// <summary>Declarations in the .cs files of the base commit (--base, else merge-base of HEAD and main/master).</summary>
        public static List<IdDeclaration> BaseDeclarations(string root, string? baseRev)
        {
            var commit = ResolveBase(root, baseRev);
            var blobs = new List<(string Sha, string Path)>();
            foreach (var entry in Run(root, ["ls-tree", "-r", "-z", commit]).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // "<mode> blob <sha>\t<path>"
                var tab = entry.IndexOf('\t');
                var fields = entry[..tab].Split(' ');
                var path = entry[(tab + 1)..];
                if (fields[1] == "blob" && IdScan.IsCSharp(path))
                    blobs.Add((fields[2], path));
            }
            var declarations = new List<IdDeclaration>();
            var texts = CatFiles(root, blobs.Select(b => b.Sha).ToList());
            for (var i = 0; i < blobs.Count; i++)
                declarations.AddRange(IdScan.Declarations(blobs[i].Path, texts[i], CSharpText.Regions(texts[i])));
            return declarations;
        }

        private static string ResolveBase(string root, string? baseRev)
        {
            if (baseRev != null)
                return Run(root, ["rev-parse", "--verify", baseRev + "^{commit}"]).Trim();
            foreach (var trunk in (ReadOnlySpan<string>)["refs/heads/main", "refs/heads/master", "refs/remotes/origin/main", "refs/remotes/origin/master"])
            {
                if (TryRun(root, ["rev-parse", "--verify", "--quiet", trunk], out _))
                    return Run(root, ["merge-base", "HEAD", trunk]).Trim();
            }
            throw new GitException("no main or master branch to compare ids with; pass --base <rev>");
        }

        // One "git cat-file --batch" process for all blobs.
        private static List<string> CatFiles(string root, List<string> shas)
        {
            using var process = Start(root, ["cat-file", "--batch"], redirectInput: true);
            // feeds a child process's stdin while this thread reads its stdout: I/O, not CPU-parallel work
#pragma warning disable RS0030
            var writer = Task.Run(() =>
            {
                using var input = process.StandardInput;
                foreach (var sha in shas)
                    input.Write(sha + "\n");
            });
#pragma warning restore RS0030
            var stdout = process.StandardOutput.BaseStream;
            var texts = new List<string>(shas.Count);
            foreach (var sha in shas)
            {
                var header = ReadLine(stdout);
                var parts = header.Split(' ');
                if (parts.Length != 3 || parts[0] != sha)
                    throw new GitException($"git cat-file: unexpected header '{header}'");
                var bytes = new byte[int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)];
                stdout.ReadExactly(bytes);
                stdout.ReadByte();
                var skip = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
                texts.Add(Encoding.UTF8.GetString(bytes, skip, bytes.Length - skip));
            }
            writer.Wait();
            process.WaitForExit();
            return texts;
        }

        private static string ReadLine(Stream stream)
        {
            var bytes = new List<byte>();
            for (var b = stream.ReadByte(); b != '\n'; b = stream.ReadByte())
            {
                if (b < 0)
                    throw new GitException("git cat-file: unexpected end of output");
                bytes.Add((byte)b);
            }
            return Encoding.UTF8.GetString([.. bytes]);
        }

        private static string Run(string root, string[] args)
        {
            if (!TryRun(root, args, out var output))
                throw new GitException($"git {string.Join(' ', args)} failed: {output.Trim()}");
            return output;
        }

        private static bool TryRun(string root, string[] args, out string output)
        {
            using var process = Start(root, args, redirectInput: false);
            var error = process.StandardError.ReadToEndAsync();
            output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
                return true;
            output = error.Result;
            return false;
        }

        private static Process Start(string root, string[] args, bool redirectInput)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = redirectInput,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
            };
            // safe.directory for this one work tree (drives without ownership records make git refuse otherwise); global configuration is never touched
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("safe.directory=" + root.Replace('\\', '/'));
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("core.quotepath=off");
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            try
            {
                return Process.Start(info) ?? throw new GitException("could not start git");
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new GitException($"could not start git: {e.Message}");
            }
        }
    }
}
