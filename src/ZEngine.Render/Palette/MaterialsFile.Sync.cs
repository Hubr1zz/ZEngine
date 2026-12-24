using System.Text;
using System.Text.RegularExpressions;
using ZEngine.Core;

namespace ZEngine.Render;

public static partial class MaterialsFile
{
    private const string Parked = "#~ ";

    [GeneratedRegex(@"^(#~ )?material\.(.+)\.[a-z0-9_]+\s*=")]
    private static partial Regex EntryLine();

    /// <summary>
    /// Brings the existing .materials file of a scene in line with its materials after an edit, because
    /// <see cref="Apply"/> wants exactly one entry per material: new ones get an import's defaults, entries whose material is
    /// gone are parked as comments (<c>#~ material...</c>) and come back with it. All other lines stay as they are. Returns the
    /// names that were added; writes only when something changed.
    /// </summary>
    /// <param name="owner">Only the materials this scene file placed (<see cref="Scene.MaterialFiles"/>); null = all of the scene.</param>
    public static IReadOnlyList<string> Sync(Scene scene, string scenePath, string? owner = null)
    {
        var path = PathFor(scenePath);
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        var lines = text.Split('\n').ToList();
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
        var added = needed.Keys.Where(name => !known.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        foreach (var name in added)
        {
            var block = Write([NewEntry(needed[name], scene.PaletteOpen)]).Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            var at = lines.FindIndex(line => EntryLine().Match(line) is { Success: true } match && string.CompareOrdinal(match.Groups[2].Value, name) > 0);
            lines.InsertRange(at < 0 ? EndOf(lines) : at, block);
        }
        var result = string.Join('\n', lines);
        if (result != text)
            Replace(path, result);
        return added;
    }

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
