using System.Text.RegularExpressions;

namespace ZEngine.Render;

/// <summary>
/// Loads WGSL sources embedded from Shaders/*.wgsl (manifest resources are AOT safe). Each loaded file is wrapped in
/// marker comments (<c>// #file name</c> ... <c>// #end name</c>) so a compile error in a concatenated module maps back
/// to the file and line (<see cref="MapLocation"/>), and hot reload knows which modules include a file
/// (<see cref="Includes"/>, <see cref="Substitute"/>). In development builds a host can point
/// <see cref="SourceDirectory"/> at the source folder so edits are read from disk (hot reload layer 1).
/// </summary>
public static partial class ShaderLibrary
{
    private const string FileMarker = "// #file ";
    private const string EndMarker = "// #end ";

#if DEBUG
    /// <summary>Folder the .wgsl files are read from instead of the embedded copies (window runs, development builds); null = embedded.</summary>
    public static string? SourceDirectory { get; set; }
#endif

    public static string Load(string fileName) => $"{FileMarker}{fileName}\n{LoadRaw(fileName)}\n{EndMarker}{fileName}\n";

    private static string LoadRaw(string fileName)
    {
#if DEBUG
        if (SourceDirectory != null)
        {
            var path = Path.Combine(SourceDirectory, fileName);
            if (File.Exists(path))
                return File.ReadAllText(path);
        }
#endif
        var resource = $"ZEngine.Render.Shaders.{fileName}";
        using var stream = typeof(ShaderLibrary).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded shader '{resource}' not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Shader files included in an assembled module, in order.</summary>
    public static IReadOnlyList<string> Includes(string source)
    {
        var files = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            if (line.StartsWith(FileMarker, StringComparison.Ordinal))
                files.Add(line[FileMarker.Length..].Trim());
        }
        return files;
    }

    /// <summary>
    /// Maps a 1-based line of an assembled module to (file, line in that file); file is null for generated lines
    /// outside any included file.
    /// </summary>
    public static (string? File, int Line) MapLine(string source, int line)
    {
        var lines = source.Split('\n');
        if (line < 1 || line > lines.Length)
            return (null, line);
        for (var i = line - 1; i >= 0; i--)
        {
            if (lines[i].StartsWith(EndMarker, StringComparison.Ordinal) && i < line - 1)
                return (null, line);
            if (lines[i].StartsWith(FileMarker, StringComparison.Ordinal))
                return (lines[i][FileMarker.Length..].Trim(), line - 1 - i);
        }
        return (null, line);
    }

    /// <summary>
    /// Finds the first <c>:line:column</c> naga reports in <paramref name="error"/> (e.g. <c>wgsl:120:5</c>) and maps it
    /// through <see cref="MapLine"/>. Line 0 when the error carries no position.
    /// </summary>
    public static (string? File, int Line, int Column) MapLocation(string source, string error)
    {
        var match = PositionPattern().Match(error);
        if (!match.Success)
            return (null, 0, 0);
        var (file, line) = MapLine(source, int.Parse(match.Groups[1].Value));
        return (file, line, int.Parse(match.Groups[2].Value));
    }

    /// <summary>Replaces every included copy of <paramref name="fileName"/> in <paramref name="source"/> with <paramref name="loaded"/> (a <see cref="Load"/> result).</summary>
    public static string Substitute(string source, string fileName, string loaded)
    {
        var start = $"{FileMarker}{fileName}\n";
        var end = $"{EndMarker}{fileName}\n";
        var position = 0;
        while (true)
        {
            var begin = source.IndexOf(start, position, StringComparison.Ordinal);
            if (begin < 0)
                return source;
            var finish = source.IndexOf(end, begin, StringComparison.Ordinal);
            if (finish < 0)
                return source;
            source = string.Concat(source.AsSpan(0, begin), loaded, source.AsSpan(finish + end.Length));
            position = begin + loaded.Length;
        }
    }

    [GeneratedRegex(@"wgsl:(\d+):(\d+)")]
    private static partial Regex PositionPattern();
}
