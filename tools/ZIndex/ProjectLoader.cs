using System.Xml.Linq;

/// <summary>Reads ZEngine.slnx, the project files, source files and tool scripts into a <see cref="CodeIndex"/>.</summary>
static class ProjectLoader
{
    private static readonly string[] _excludedDirectories = ["bin", "obj", "Generated"];
    private static readonly string[] _buildDirectories = ["bin", "obj"];

    public static CodeIndex Load(string root)
    {
        var solution = XDocument.Load(Path.Combine(root, "ZEngine.slnx"));
        var projects = solution.Descendants("Project").Select(element => LoadProject(root, ((string)element.Attribute("Path")!).Replace('\\', '/'))).ToList();
        return new CodeIndex(projects, LoadTools(root));
    }

    private static ProjectEntry LoadProject(string root, string projectPath)
    {
        var directory = Relative(root, Path.GetDirectoryName(Path.Combine(root, projectPath))!);
        var directoryPath = Path.Combine(root, directory);
        var project = XDocument.Load(Path.Combine(root, projectPath)).Descendants();
        var references = project.Where(element => element.Name.LocalName == "ProjectReference" && element.Attribute("Include") is not null).Select(ReferenceName).ToList();
        var packages = project.Where(element => element.Name.LocalName == "PackageReference" && element.Attribute("Include") is not null).Select(element => (string)element.Attribute("Include")!).ToList();
        var files = Find(root, directoryPath, "*.cs", _excludedDirectories).Select(path => SourceScanner.Scan(path, File.ReadAllText(Path.Combine(root, path)))).ToList();
        var generated = Directory.EnumerateDirectories(directoryPath, "Generated", SearchOption.AllDirectories).Select(path => Relative(root, path)).Where(path => !HasDirectory(path, _buildDirectories)).Order(StringComparer.Ordinal).Select(path => new GeneratedDirectory(path, Directory.EnumerateFiles(Path.Combine(root, path), "*.cs", SearchOption.AllDirectories).Count())).ToList();
        var shaders = Find(root, directoryPath, "*.wgsl", _buildDirectories).Select(path => new ShaderFile(path, ShaderDescription(Path.Combine(root, path)))).ToList();
        return new ProjectEntry(Path.GetFileNameWithoutExtension(projectPath), directory, references, packages, files, generated, shaders);
    }

    private static string ReferenceName(XElement reference)
    {
        var name = Path.GetFileNameWithoutExtension(((string)reference.Attribute("Include")!).Replace('\\', '/'));
        if ((string?)reference.Attribute("OutputItemType") == "Analyzer")
            return name + " (analyzer)";
        return name;
    }

    private static List<string> Find(string root, string directoryPath, string pattern, string[] excluded) => Directory.EnumerateFiles(directoryPath, pattern, SearchOption.AllDirectories).Select(path => Relative(root, path)).Where(path => !HasDirectory(path, excluded)).Order(StringComparer.Ordinal).ToList();

    private static bool HasDirectory(string relativePath, string[] names) => relativePath.Split('/').SkipLast(1).Any(segment => names.Contains(segment));

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string? ShaderDescription(string path)
    {
        var first = File.ReadLines(path).FirstOrDefault();
        if (first is null || !first.StartsWith("//", StringComparison.Ordinal))
            return null;
        var text = first.TrimStart('/').Trim();
        return text.Length == 0 ? null : text;
    }

    private static List<ToolScript> LoadTools(string root)
    {
        var directory = Path.Combine(root, "tools");
        if (!Directory.Exists(directory))
            return [];
        return Directory.EnumerateFiles(directory, "*.ps1").Select(path => Relative(root, path)).Order(StringComparer.Ordinal).Select(path => new ToolScript(path, ScriptDescription(File.ReadAllLines(Path.Combine(root, path))))).ToList();
    }

    private static string? ScriptDescription(string[] lines) => Synopsis(lines) ?? FirstComment(lines);

    private static string? Synopsis(string[] lines)
    {
        var inBlock = false;
        var afterSynopsis = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("<#", StringComparison.Ordinal))
                inBlock = true;
            else if (line.StartsWith("#>", StringComparison.Ordinal))
                return null;
            else if (inBlock && line == ".SYNOPSIS")
                afterSynopsis = true;
            else if (afterSynopsis && line.StartsWith('.'))
                return null;
            else if (afterSynopsis && line.Length > 0)
                return line;
        }
        return null;
    }

    private static string? FirstComment(string[] lines) => lines.Select(line => line.Trim()).Where(line => line.StartsWith('#') && !line.StartsWith("#requires", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("#>", StringComparison.Ordinal)).Select(line => line.TrimStart('#').Trim()).FirstOrDefault(text => text.Length > 0);
}
