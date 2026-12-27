using ZEngine.Editor;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The decor library of the repository (<c>assets/decor</c>) as the 素材库 panel reads it.</summary>
public sealed class DecorLibraryTests
{
    private static readonly string _content = Path.Combine(TestRepo.Root, "assets");

    private static readonly DecorLibrary _library = DecorLibrary.Scan(TestRepo.Root, [_content]);

    [DecorFact]
    public void EveryItemHasAPictureAndEveryKindALabel()
    {
        Assert.NotEmpty(_library.Items);
        Assert.Empty(_library.Items.Where(item => item.Thumbnail == null).Select(item => item.Path));
        Assert.Empty(_library.Folders.Where(entry => entry.Folder == entry.Label).Select(entry => entry.Folder));
        Assert.All(_library.Items, item => Assert.True(File.Exists(Path.Combine(TestRepo.Root, item.Path)), item.Path));
    }

    [DecorFact]
    public void EveryPictureBelongsToAnItem()
    {
        var used = _library.Items.Select(item => Path.GetFullPath(item.Thumbnail!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pictures = Directory.EnumerateFiles(Path.Combine(_content, DecorLibrary.FolderName, DecorLibrary.ThumbsFolder), "*.png", SearchOption.AllDirectories);
        Assert.DoesNotContain(pictures, path => !used.Contains(Path.GetFullPath(path)));
    }

    [DecorFact]
    public void EveryModelLoadsAndItsMaterialsHaveRows()
    {
        var path = Path.Combine(_content, DecorLibrary.FolderName, "models", "decor.materials");
        var known = MaterialsFile.Parse(File.ReadAllText(path), path).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var used = _library.Items.Where(item => item.IsModel).SelectMany(item => GltfLoader.Load(Path.Combine(TestRepo.Root, item.Path), TextWriter.Null).Materials).Select(material => material.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(known.Order(StringComparer.Ordinal), used.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AFolderWithoutLibraryIsEmpty()
    {
        var library = DecorLibrary.Scan(TestRepo.Root, [Path.Combine(TestRepo.Root, "docs"), Path.Combine(TestRepo.Root, "missing")]);
        Assert.Empty(library.Items);
        Assert.Empty(library.Folders);
    }
}

/// <summary>Skips when the checkout has no models of the decor library (a copy of the engine without the shared assets; its README may be there).</summary>
public sealed class DecorFactAttribute : FactAttribute
{
    public DecorFactAttribute()
    {
        var folder = Path.Combine(TestRepo.Root, "assets", DecorLibrary.FolderName, "models");
        if (!Directory.Exists(folder))
            Skip = $"{folder} not found: this checkout has no decor library";
    }
}
