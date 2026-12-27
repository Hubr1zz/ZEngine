using System.Text;
using System.Text.RegularExpressions;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>What <see cref="MaterialsFile.Sync"/> wrote: the materials that got an entry with an import's defaults, and the files it now includes.</summary>
public readonly record struct MaterialsSync(IReadOnlyList<string> Added, IReadOnlyList<string> Included);

public static partial class MaterialsFile
{
    private const string Parked = "#~ ";

    [GeneratedRegex(@"^(#~ )?material\.(.+)\.[a-z0-9_]+\s*=")]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"^include\.([a-z0-9_]+)\s*=\s*(\S+)")]
    private static partial Regex IncludeLine();

    /// <summary>
    /// Brings the existing .materials file of a scene in line with its materials after an edit, because
    /// <see cref="Apply"/> wants exactly one entry per material: new ones get an import's defaults, entries whose material is
    /// gone are parked as comments (<c>#~ material...</c>) and come back with it. A material an included file has needs no
    /// entry and gets none. All other lines stay as they are. Writes only when something changed.
    /// </summary>
    /// <param name="owner">Only the materials this scene file placed (<see cref="Scene.MaterialFiles"/>); null = all of the scene.</param>
    /// <param name="libraries">.materials files of the model libraries the scene uses, relative to the content root: each gets an include line when the file has none for it.</param>
    public static MaterialsSync Sync(Scene scene, string scenePath, string? owner = null, IReadOnlyList<string>? libraries = null)
    {
        var path = PathFor(scenePath);
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        var lines = text.Split('\n').ToList();
        var included = Include(lines, libraries ?? []);
        var library = MaterialsLibrary.Load([.. IncludesIn(lines).OrderBy(include => include.Name, StringComparer.Ordinal)], scene.AssetRoot, path);
        var needed = scene.Materials.Where((material, i) => IsFileMaterial(material) && IsOwned(scene, i, owner)).DistinctBy(material => material.Name).ToDictionary(material => material.Name, StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            if (EntryLine().Match(lines[i]) is not { Success: true } match)
                continue;
            var name = match.Groups[2].Value;
            known.Add(name);
            var isParked = match.Groups[1].Success;
            if (isParked && needed.ContainsKey(name))
                lines[i] = lines[i][Parked.Length..];
            else if (!isParked && !needed.ContainsKey(name))
                lines[i] = Parked + lines[i];
        }
        var added = needed.Keys.Where(name => !known.Contains(name) && library.Find(name) == null).Order(StringComparer.Ordinal).ToArray();
        foreach (var name in added)
        {
            var block = Write([NewEntry(needed[name], scene.PaletteOpen)]).Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            var at = lines.FindIndex(line => EntryLine().Match(line) is { Success: true } match && string.CompareOrdinal(match.Groups[2].Value, name) > 0);
            lines.InsertRange(at < 0 ? EndOf(lines) : at, block);
        }
        var result = string.Join('\n', lines);
        if (result != text)
            Replace(path, result);
        return new MaterialsSync(added, included);
    }

    // An include line for every library the text does not include yet, above the entries; returns those libraries.
    private static List<string> Include(List<string> lines, IReadOnlyList<string> libraries)
    {
        var present = IncludesIn(lines);
        var added = new List<string>();
        foreach (var library in libraries)
        {
            if (present.Any(include => string.Equals(include.Path, library, StringComparison.OrdinalIgnoreCase)))
                continue;
            var stem = new string([.. Path.GetFileNameWithoutExtension(library).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
            var name = stem;
            for (var i = 2; present.Any(include => include.Name == name); i++)
                name = $"{stem}_{i}";
            var at = lines.FindIndex(line => EntryLine().IsMatch(line) || (IncludeLine().Match(line) is { Success: true } match && string.CompareOrdinal(match.Groups[1].Value, name) > 0));
            lines.Insert(at < 0 ? EndOf(lines) : at, $"{IncludePrefix}{name} = {library}");
            present.Add(new MaterialsInclude(name, library));
            added.Add(library);
        }
        return added;
    }

    private static List<MaterialsInclude> IncludesIn(List<string> lines) => [.. lines.Select(line => IncludeLine().Match(line)).Where(match => match.Success).Select(match => new MaterialsInclude(match.Groups[1].Value, match.Groups[2].Value))];

    // Written beside the file and moved over it: a write that stops halfway must not leave a cut-off .materials.
    private static void Replace(string path, string text)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            SafeFile.Move(temporary, path, true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static bool IsOwned(Scene scene, int material, string? owner) => owner == null || (material < scene.MaterialFiles.Count && scene.MaterialFiles[material] == owner);

    private static int EndOf(List<string> lines) => lines.Count > 0 && lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
}
