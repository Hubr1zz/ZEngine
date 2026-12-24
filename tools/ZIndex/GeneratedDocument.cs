using System.Text;

/// <summary>A Markdown file generated from the code: written, or compared with what the code gives now. Shared with tools/ZCapabilities.</summary>
static class GeneratedDocument
{
    private const string SolutionFile = "ZEngine.slnx";

    /// <summary>Runs a generator with its command line. Exit codes: 0 ok, 1 stale (--check), 3 error.</summary>
    /// <param name="render">Repository root → the text, with LF line ends, and a note for the "wrote" line.</param>
    public static int Run(string tool, string relativePath, string[] args, Func<string, (string Text, string Note)> render)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            if (args.Length > 1 || (args.Length == 1 && args[0] != "--check"))
                throw new ArgumentException("the only argument is --check");
            var root = FindRoot(Environment.CurrentDirectory) ?? FindRoot(AppContext.BaseDirectory) ?? throw new FileNotFoundException($"{SolutionFile} not found");
            var (expected, note) = render(root);
            var outputPath = Path.Combine(root, relativePath);
            if (args.Length == 1)
                return Check(tool, expected, outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, expected, new UTF8Encoding(false));
            Console.WriteLine($"{tool}: wrote {relativePath} ({note})");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"{tool}: error: {exception.Message}");
            return 3;
        }
    }

    private static int Check(string tool, string expected, string outputPath)
    {
        var actual = File.Exists(outputPath) ? File.ReadAllText(outputPath).Replace("\r\n", "\n") : null;
        if (actual == expected)
        {
            Console.WriteLine($"{tool}: up to date");
            return 0;
        }
        var expectedLines = expected.Split('\n');
        var actualLines = actual?.Split('\n') ?? [];
        var line = 0;
        while (line < expectedLines.Length && line < actualLines.Length && expectedLines[line] == actualLines[line])
            line++;
        Console.WriteLine($"{tool}: stale, first difference at line {line + 1}");
        Console.WriteLine($"  expected: {(line < expectedLines.Length ? expectedLines[line] : "<missing>")}");
        Console.WriteLine($"  actual:   {(line < actualLines.Length ? actualLines[line] : "<missing>")}");
        return 1;
    }

    private static string? FindRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, SolutionFile)))
                return directory.FullName;
        return null;
    }
}
