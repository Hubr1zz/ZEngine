namespace ZCompare;

/// <summary>
/// Read-only git queries on the work tree at <paramref name="root"/>. Every call passes safe.directory for that one
/// path (drives without ownership records make git refuse otherwise); global configuration is never touched.
/// </summary>
internal sealed class Git(string root)
{
    private static readonly TimeSpan _timeout = TimeSpan.FromMinutes(2);
    private readonly string _safeDirectory = "safe.directory=" + root.Replace('\\', '/');

    public RunResult Run(params string[] arguments)
    {
        var result = Runner.Run("git", ["-c", _safeDirectory, "-c", "core.quotepath=false", .. arguments], root, _timeout);
        if (result.TimedOut)
            throw new CheckErrorException($"git {arguments[0]} timed out");
        return result;
    }

    private string Query(params string[] arguments)
    {
        var result = Run(arguments);
        if (result.ExitCode != 0)
            throw new CheckErrorException($"git {string.Join(' ', arguments)} failed: {result.Stderr.Trim()}");
        return result.Stdout;
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Full commit id of a revision, or null when it does not name a commit.</summary>
    public string? ResolveCommit(string revision)
    {
        var result = Run("rev-parse", "--verify", "--quiet", revision + "^{commit}");
        return result.ExitCode == 0 ? result.Stdout.Trim() : null;
    }

    public string? MergeBase(string a, string b)
    {
        var result = Run("merge-base", a, b);
        return result.ExitCode == 0 ? result.Stdout.Trim() : null;
    }

    public string BranchName() => Query("rev-parse", "--abbrev-ref", "HEAD").Trim();

    /// <summary>The repository's shared .git directory (the same for every work tree).</summary>
    public string CommonDirectory() => Path.GetFullPath(Query("rev-parse", "--git-common-dir").Trim(), root);

    /// <summary>Text of a file at a commit (lines joined with \n), or null when the commit has no such file.</summary>
    public string? Show(string commit, string path)
    {
        if (Lines(Query("ls-tree", "--name-only", commit, "--", path)).Length == 0)
            return null;
        return Query("show", $"{commit}:{path}");
    }

    /// <summary>Files under <paramref name="paths"/> whose work-tree content differs from the commit, untracked files included.</summary>
    public List<string> ChangedPaths(string commit, IEnumerable<string> paths)
    {
        string[] pathArguments = ["--", .. paths];
        var changed = Lines(Query(["diff", "--name-only", commit, .. pathArguments])).Where(path => !SameBytes(commit, path));
        var untracked = Lines(Query(["ls-files", "--others", "--exclude-standard", .. pathArguments]));
        return changed.Concat(untracked).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether the work-tree file has byte for byte the content the commit stores. Git calls a file changed when it moved
    /// into Git LFS since that commit (the commit holds the file, the branch a pointer to it) although nothing in it differs.
    /// </summary>
    private bool SameBytes(string commit, string path)
    {
        if (!File.Exists(Path.Combine(root, path)))
            return false;
        var stored = Run("rev-parse", "--verify", "--quiet", $"{commit}:{path}");
        return stored.ExitCode == 0 && stored.Stdout.Trim() == Query("hash-object", "--no-filters", "--", path).Trim();
    }

    /// <summary>Files of a commit matching the pathspec that contain the fixed string.</summary>
    public List<string> FilesContaining(string commit, string needle, params string[] pathspecs)
    {
        var result = Run(["grep", "-l", "-F", "-e", needle, commit, "--", .. pathspecs]);
        if (result.ExitCode == 1)
            return [];
        if (result.ExitCode != 0)
            throw new CheckErrorException($"git grep failed: {result.Stderr.Trim()}");
        return Lines(result.Stdout).Select(line => line[(commit.Length + 1)..]).ToList();
    }

    /// <summary>Writes the tree of a commit as a zip (repository line endings).</summary>
    public void Archive(string commit, string zipPath) => Query("-c", "core.autocrlf=false", "archive", "--format=zip", "-o", zipPath, commit);
}
