using System.Text;

namespace ZEngine.Render;

/// <summary>
/// The entries a .materials file borrows through its include lines (format: header comment of MaterialsFile.cs), by
/// material name.
/// </summary>
public sealed class MaterialsLibrary
{
    private readonly Dictionary<string, (MaterialEntry Entry, string Path)> _entries = new(StringComparer.Ordinal);
    private readonly List<byte[]> _sources = [];

    private MaterialsLibrary()
    {
    }

    /// <summary>What a file without include lines borrows.</summary>
    public static MaterialsLibrary Empty { get; } = new();

    /// <summary>The bytes of the included files, in the order of their include names.</summary>
    public IReadOnlyList<byte[]> Sources => _sources;

    /// <summary>The borrowed entry of a material and the full path of the file it is written in, or null.</summary>
    public (MaterialEntry Entry, string Path)? Find(string material) => _entries.TryGetValue(material, out var found) ? found : null;

    /// <summary>
    /// Reads the included files. Throws <see cref="FileNotFoundException"/> for one that is not there and
    /// <see cref="FormatException"/> when one includes files itself or two have the same material.
    /// </summary>
    /// <param name="assetRoot">The content root the include paths are relative to.</param>
    /// <param name="source">The including file, for messages.</param>
    public static MaterialsLibrary Load(IReadOnlyList<MaterialsInclude> includes, string assetRoot, string source)
    {
        if (includes.Count == 0)
            return Empty;
        var library = new MaterialsLibrary();
        foreach (var include in includes)
        {
            var path = Path.GetFullPath(Path.Combine(assetRoot, include.Path));
            if (!File.Exists(path))
                throw new FileNotFoundException($"{source}: include.{include.Name}: '{include.Path}' not found ({path})");
            var bytes = File.ReadAllBytes(path);
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            var text = MaterialsFile.Read(reader.ReadToEnd(), path);
            if (text.Includes.Count > 0)
                throw new FormatException($"{source}: include.{include.Name}: '{include.Path}' has include lines itself; an included file cannot include");
            foreach (var entry in text.Entries)
            {
                if (library._entries.TryGetValue(entry.Name, out var other))
                    throw new FormatException($"{source}: material '{entry.Name}' is in two included files ({other.Path} and {path}); write its entry in this file to choose");
                library._entries.Add(entry.Name, (entry, path));
            }
            library._sources.Add(bytes);
        }
        return library;
    }
}
