using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>One thing the asset panel offers. <paramref name="Key"/> is the project-relative path, or <c>item:name</c> for a built-in one.</summary>
internal sealed record AssetEntry(string Key, string Label, string Group, UiIcon Icon, float Clearance, IAssetImporter? Importer, BuiltinItem? Item)
{
    /// <summary>The prefab this file is, or null.</summary>
    public string? PrefabId { get; } = Key.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase) ? SceneFile.PrefabIdOf(Key) : null;
}

/// <summary>
/// The files of the project an importer knows, the open document's prefabs (unsaved ones too) and the built-in items. Scanned
/// again when a file appears or disappears.
/// </summary>
internal sealed class AssetCatalog : IAssetSource, IDisposable
{
    public const string ItemPrefix = "item:";

    /// <summary>Pictures of <see cref="DecorLibrary"/> are not assets.</summary>
    private static readonly string _thumbs = Path.Combine(DecorLibrary.FolderName, DecorLibrary.ThumbsFolder) + Path.DirectorySeparatorChar;

    private readonly EditorContext _editor;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, IReadOnlyList<UiAsset>> _byKind = new(StringComparer.Ordinal);
    private readonly HashSet<string> _exists = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, AssetEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private EditorExtensions _extensions;
    private volatile bool _stale = true;
    private volatile bool _contentChanged;

    public AssetCatalog(EditorContext editor, EditorExtensions extensions)
    {
        _editor = editor;
        _extensions = extensions;
        foreach (var folder in editor.Host.AssetFolders.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            watcher.Created += (_, _) => Touch();
            watcher.Deleted += (_, _) => Touch();
            watcher.Renamed += (_, _) => Touch();
            watcher.Changed += (_, _) => _contentChanged = true;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
    }

    /// <summary>Changes with the contents, so views can keep what they derived.</summary>
    public int Version { get; private set; }

    /// <summary>Built-in items first, then files by name.</summary>
    public List<AssetEntry> Entries { get; private set; } = [];

    /// <summary>Headings in display order.</summary>
    public List<string> Groups { get; private set; } = [];

    /// <summary>True once after a file below the asset folders was written.</summary>
    public bool TakeContentChange()
    {
        var changed = _contentChanged;
        _contentChanged = false;
        return changed;
    }

    /// <summary>The document or the extensions changed.</summary>
    public void Invalidate(EditorExtensions extensions)
    {
        _extensions = extensions;
        _stale = true;
    }

    /// <summary>Call once per frame.</summary>
    public void Poll()
    {
        if (!_stale)
            return;
        _stale = false;
        var entries = new List<AssetEntry>();
        foreach (var item in _extensions.Items)
            entries.Add(new AssetEntry(ItemPrefix + item.Name, item.Label, item.Group, item.Icon, item.Clearance, null, item));
        foreach (var path in Files())
        {
            if (!path.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase))
                AddFile(entries, path);
        }
        foreach (var id in _editor.Document.Prefabs.Ids)
            AddFile(entries, _editor.Document.Prefabs.PathOf(id));
        _entries = entries.DistinctBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(entry => entry.Key, StringComparer.OrdinalIgnoreCase);
        Entries = [.. entries.Where(entry => entry.Item != null), .. _entries.Values.Where(entry => entry.Item == null).OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)];
        Groups = [.. Entries.Select(entry => entry.Group).Distinct()];
        _byKind.Clear();
        _exists.Clear();
        Version++;
    }

    public string? NameOf(string key) => _entries.TryGetValue(key, out var entry) ? entry.Label : null;

    public float ClearanceOf(string key) => _entries.TryGetValue(key, out var entry) ? entry.Clearance : 0f;

    /// <summary>Adds the entity dragging <paramref name="key"/> into the picture creates.</summary>
    public string? Place(SceneEdit edit, string key, Matrix4x4 world)
    {
        if (!_entries.TryGetValue(key, out var entry))
            return null;
        return entry.Item != null ? entry.Item.Place(edit, world) : entry.Importer!.Place(edit, new AssetFile(entry.Key, Path.Combine(_editor.AssetRoot, entry.Key)), world);
    }

    /// <summary>Files for a component field; <paramref name="kind"/> is its list of extensions.</summary>
    public IReadOnlyList<UiAsset> List(string kind)
    {
        if (_byKind.TryGetValue(kind, out var known))
            return known;
        // Fields may name types nobody imports (height maps), so the folders are searched, not only the entries.
        var extensions = kind.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<UiAsset> list = [.. Files().Where(path => extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))).Select(Relative).Order(StringComparer.OrdinalIgnoreCase).Select(AssetOf)];
        _byKind.Add(kind, list);
        return list;
    }

    /// <summary>Asked every frame for the fields on screen, so files found once are remembered.</summary>
    public bool TryGet(string id, out UiAsset asset)
    {
        asset = AssetOf(id);
        if (_entries.ContainsKey(id) || _exists.Contains(id))
            return true;
        if (!File.Exists(Path.Combine(_editor.AssetRoot, id)))
            return false;
        _exists.Add(id);
        return true;
    }

    private IEnumerable<string> Files() => _editor.Host.AssetFolders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)).Where(path => !path.Contains(_thumbs, StringComparison.OrdinalIgnoreCase));

    private UiAsset AssetOf(string path)
    {
        if (_editor.Palettes.Knows(path))
            return new UiAsset(path, UiIcon.Palette, Colors: _editor.Palettes.Get(path).Strip);
        return new UiAsset(path, _entries.TryGetValue(path, out var entry) ? entry.Icon : UiIcon.Image);
    }

    private void AddFile(List<AssetEntry> entries, string path)
    {
        if (_extensions.ImporterOf(path) is { } importer)
            entries.Add(new AssetEntry(Relative(path), Path.GetFileNameWithoutExtension(path), importer.Group, importer.Icon, importer.Clearance, importer, null));
    }

    private string Relative(string path) => Path.GetRelativePath(_editor.AssetRoot, Path.GetFullPath(path)).Replace('\\', '/');

    private void Touch()
    {
        _stale = true;
        _contentChanged = true;
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
            watcher.Dispose();
    }
}
