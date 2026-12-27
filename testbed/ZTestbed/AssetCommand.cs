using ZEngine.Runtime;
using ZEngine.Tools.Assets;

namespace ZTestbed;

/// <summary>
/// <c>ZTestbed assets check</c>: checks the checked-in models, textures and sounds against <c>docs/素材规范.md</c>, whose
/// numbers are in <c>tools/asset-spec.params</c>. With <c>--baseline</c> only findings that the baseline does not list count
/// (<c>tools/check.ps1</c> runs it so). Exit codes: 0 nothing found, 1 findings or a file that cannot be read, 2 bad arguments.
/// </summary>
internal static class AssetCommand
{
    public const string Name = "assets";

    public const string Usage = """
        ZTestbed assets check [--spec <file>] [--baseline <file>] [<file or folder> ...]   check models (.glb), textures (.png) and sounds (.flac, .sound) against the asset spec (default: tools/asset-spec.params) and print one line per finding; default: the assets of every game, of the testbed and the shared ones (assets/). With --baseline only findings that the file does not list are printed and fail (tools/asset-baseline.txt); without paths, a line of it that is fixed fails too
        ZTestbed assets check --write-baseline <file>   write the findings of all assets as the baseline; only to remove fixed lines or when the author accepts new ones
        """;

    private const string GamesFolder = "games";
    private const string GameAssets = "assets";

    public static int Run(string[] args, string? root)
    {
        if (root == null)
        {
            Console.Error.WriteLine("error: repository root not found (no ZEngine.slnx above the executable or working directory)");
            return ExitCodes.ArgumentError;
        }
        var rest = args.ToList();
        var specPath = Path.Combine(root, AssetSpec.DefaultPath);
        specPath = Option(rest, "--spec") ?? specPath;
        var baselinePath = Option(rest, "--baseline");
        var writePath = Option(rest, "--write-baseline");
        if (writePath != null && (baselinePath != null || rest.Count > 1))
        {
            Console.Error.WriteLine(Usage);
            return ExitCodes.ArgumentError;
        }
        if (rest.Count == 0 || rest[0] != "check" || rest.Any(value => value.StartsWith("--", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine(Usage);
            return ExitCodes.ArgumentError;
        }
        var paths = rest.Count > 1 ? rest.Skip(1).Select(path => ContentPaths.Resolve(path, root) ?? path).ToArray() : DefaultFolders(root);
        var missing = paths.FirstOrDefault(path => !File.Exists(path) && !Directory.Exists(path));
        if (missing != null)
        {
            Console.Error.WriteLine($"error: no such file or folder: {missing}");
            return ExitCodes.ArgumentError;
        }
        try
        {
            var report = AssetCheck.Run(root, paths, AssetSpec.Load(specPath));
            if (writePath != null)
                return WriteBaseline(report, writePath);
            if (baselinePath != null)
                return PrintNew(report, baselinePath, rest.Count == 1);
            return Print(report);
        }
        catch (Exception e) when (e is FormatException or IOException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
    }

    /// <summary>Takes <paramref name="name"/> and its value out of <paramref name="args"/>; null when it is not there.</summary>
    private static string? Option(List<string> args, string name)
    {
        var index = args.IndexOf(name);
        if (index < 0 || index + 1 >= args.Count)
            return null;
        var value = args[index + 1];
        args.RemoveRange(index, 2);
        return value;
    }

    private static string[] DefaultFolders(string root)
    {
        var games = Directory.EnumerateDirectories(Path.Combine(root, GamesFolder)).Select(game => Path.Combine(game, GameAssets)).Where(Directory.Exists).Order(StringComparer.Ordinal);
        return [.. games, .. TestContent.Folders.Select(folder => Path.Combine(root, folder)).Where(Directory.Exists)];
    }

    private static int Print(AssetReport report)
    {
        foreach (var finding in report.Findings)
            Console.WriteLine(AssetBaseline.Line(finding));
        var rules = report.Findings.GroupBy(finding => finding.Rule).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} {group.Count()}");
        var files = report.Findings.Select(finding => finding.Path).Distinct(StringComparer.Ordinal).Count();
        if (report.Findings.Count == 0)
        {
            Console.WriteLine($"assets: {report.Files} files checked, nothing found");
            return ExitCodes.Success;
        }
        Console.WriteLine($"assets: {report.Files} files checked, {report.Findings.Count} findings in {files} files ({string.Join(", ", rules)})");
        return ExitCodes.RuntimeError;
    }

    private static int WriteBaseline(AssetReport report, string path)
    {
        File.WriteAllText(path, AssetBaseline.Write(report.Findings));
        Console.WriteLine($"assets: {report.Files} files checked, {report.Findings.Count} findings written to {path}");
        return ExitCodes.Success;
    }

    /// <summary><paramref name="all"/>: every asset was checked, so a baseline line without a finding is one that was fixed.</summary>
    private static int PrintNew(AssetReport report, string path, bool all)
    {
        var baseline = AssetBaseline.Load(path);
        var added = baseline.New(report.Findings);
        var gone = all ? baseline.Gone(report.Findings) : [];
        foreach (var finding in added)
            Console.WriteLine(AssetBaseline.Line(finding));
        foreach (var line in gone)
            Console.WriteLine($"{path}: fixed, remove from the baseline: {line}");
        var known = report.Findings.Count - added.Count;
        Console.WriteLine($"assets: {report.Files} files checked, {added.Count} new findings, {known} known in {path}, {gone.Count} fixed but still listed");
        if (added.Count == 0 && gone.Count == 0)
            return ExitCodes.Success;
        return ExitCodes.RuntimeError;
    }
}
