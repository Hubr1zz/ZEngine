using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Editor;

/// <summary>A reusable piece of dressing.</summary>
/// <param name="Path">Relative to the project folder; the key of its <see cref="AssetEntry"/> when it is a model.</param>
/// <param name="Name">File name without extension; for a texture also its tile in the atlas.</param>
/// <param name="Thumbnail">Full path of its picture, or null.</param>
internal sealed record DecorItem(string Path, string Name, string Folder, bool IsModel, string? Thumbnail);

/// <summary>
/// The decor libraries: folder <c>decor</c> of every content folder, with <c>models/&lt;kind&gt;/*.glb</c>,
/// <c>textures/&lt;kind&gt;/*.png</c>, <c>thumbs/</c> with a picture per file under the same path (testbed/dressing/gen_decor.py)
/// and <c>decor.params</c> with <c>folder.&lt;kind&gt; = &lt;order&gt; &lt;label&gt;</c>.
/// </summary>
internal sealed class DecorLibrary
{
    public const string FolderName = "decor";
    public const string ThumbsFolder = "thumbs";
    private const string LabelPrefix = "folder.";

    private DecorLibrary(DecorItem[] items, (string Folder, string Label)[] folders)
    {
        Items = items;
        Folders = folders;
    }

    /// <summary>In the order of <see cref="Folders"/>, then by name. An array: the panel goes through it every frame without allocating.</summary>
    public DecorItem[] Items { get; }

    public (string Folder, string Label)[] Folders { get; }

    /// <param name="contentFolders">Full paths; earlier ones label a kind first.</param>
    public static DecorLibrary Scan(string assetRoot, IEnumerable<string> contentFolders)
    {
        var items = new List<DecorItem>();
        var labels = new Dictionary<string, (int Order, string Label)>(StringComparer.OrdinalIgnoreCase);
        foreach (var decor in contentFolders.Select(folder => Path.Combine(folder, FolderName)).Where(Directory.Exists))
        {
            ReadLabels(Path.Combine(decor, "decor.params"), labels);
            Add(items, assetRoot, decor, "models", "*.glb", true);
            Add(items, assetRoot, decor, "textures", "*.png", false);
        }
        var folders = items.Select(item => item.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Select(folder => (Folder: folder, Known: labels.GetValueOrDefault(folder, (int.MaxValue, folder)))).OrderBy(entry => entry.Known.Item1).ThenBy(entry => entry.Folder, StringComparer.OrdinalIgnoreCase).ToArray();
        var order = folders.Select((entry, index) => (entry.Folder, index)).ToDictionary(entry => entry.Folder, entry => entry.index, StringComparer.OrdinalIgnoreCase);
        return new DecorLibrary([.. items.OrderBy(item => order[item.Folder]).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)], [.. folders.Select(entry => (entry.Folder, entry.Known.Item2))]);
    }

    /// <summary>
    /// The .materials files of the libraries whose models a scene uses (<c>decor/models/decor.materials</c>), relative to
    /// the project folder: what the scene's own .materials file includes instead of copying their entries.
    /// </summary>
    public static string[] MaterialsOf(ComposedScene scene, string assetRoot)
    {
        const string models = "/" + FolderName + "/models/";
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, model) in scene.Each<ModelComponent>())
        {
            var at = model.Source.LastIndexOf(models, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                continue;
            var file = model.Source[..(at + models.Length)] + FolderName + MaterialsFile.Extension;
            if (File.Exists(Path.Combine(assetRoot, file)))
                files.Add(file);
        }
        return [.. files];
    }

    private static void Add(List<DecorItem> items, string assetRoot, string decor, string kind, string pattern, bool isModel)
    {
        var root = Path.Combine(decor, kind);
        if (!Directory.Exists(root))
            return;
        foreach (var path in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
        {
            var thumbnail = Path.ChangeExtension(Path.Combine(decor, ThumbsFolder, Path.GetRelativePath(decor, path)), ".png");
            var folder = Path.GetFileName(Path.GetDirectoryName(path))!;
            items.Add(new DecorItem(Path.GetRelativePath(assetRoot, path).Replace('\\', '/'), Path.GetFileNameWithoutExtension(path), folder, isModel, File.Exists(thumbnail) ? thumbnail : null));
        }
    }

    // Labels only: a broken file must not hide the library.
    private static void ReadLabels(string path, Dictionary<string, (int Order, string Label)> labels)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // None, or being written: the kinds keep the names of their folders until the next scan.
            return;
        }
        if (!ParamFile.TryParse(text, out var file, out _))
            return;
        foreach (var key in file.Keys.Where(key => key.StartsWith(LabelPrefix, StringComparison.Ordinal)))
        {
            file.TryGetString(key, out var value);
            var space = value.IndexOf(' ');
            if (space > 0 && int.TryParse(value.AsSpan(0, space), out var order))
                labels.TryAdd(key[LabelPrefix.Length..], (order, value[(space + 1)..].Trim()));
        }
    }
}
