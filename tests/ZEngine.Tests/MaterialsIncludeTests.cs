using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The include lines of .materials files: a scene borrows the entries of a shared library instead of copying them.</summary>
public sealed class MaterialsIncludeTests : IDisposable
{
    private const string Library = "shared/decor.materials";

    private readonly string _root = Directory.CreateTempSubdirectory("zengine-include-").FullName;
    private readonly string _scenePath;

    public MaterialsIncludeTests()
    {
        _scenePath = Path.Combine(_root, "game", "room.scene");
        Directory.CreateDirectory(Path.Combine(_root, "game"));
        Directory.CreateDirectory(Path.Combine(_root, "shared"));
        WriteLibrary(Library, Entry("Leaf") with { Transmission = 0.5f }, Entry("Rust"), Entry("Stone"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ABorrowedEntryIsUsedUnlessTheFileWritesItsOwn()
    {
        var text = MaterialsFile.Write([Entry("Stone") with { A = 0.5f }], [new MaterialsInclude("decor", Library)]);
        Assert.StartsWith(MaterialsFile.Header + "\ninclude.decor = shared/decor.materials\nmaterial.Stone.", text);
        var read = MaterialsFile.Read(text, "test");
        Assert.Equal([new MaterialsInclude("decor", Library)], read.Includes);
        Assert.Equal(text, MaterialsFile.Write(read.Entries, read.Includes));
        File.WriteAllText(MaterialsFile.PathFor(_scenePath), text);

        // Rust of the library is used by nothing: fine. Stone is written here: the whole entry is this file's.
        var scene = SceneWith("Leaf", "Stone");
        Assert.NotNull(MaterialsFile.ApplyIfPresent(scene, _scenePath, Palette.Default));
        Assert.Equal(0.5f, scene.Materials[0].Transmission);
        Assert.Equal(0.5f, scene.Materials[1].CoeffA);

        // The library is part of what the scene was made from (bake cache key).
        WriteLibrary(Library, Entry("Leaf") with { Transmission = 0.25f }, Entry("Rust"), Entry("Stone"));
        var changed = SceneWith("Leaf", "Stone");
        MaterialsFile.ApplyIfPresent(changed, _scenePath, Palette.Default);
        Assert.Equal(0.25f, changed.Materials[0].Transmission);
        Assert.NotEqual(scene.SourceHash, changed.SourceHash);
    }

    [Fact]
    public void WhatDoesNotResolveIsAnErrorThatNamesTheFiles()
    {
        var path = MaterialsFile.PathFor(_scenePath);
        File.WriteAllText(path, MaterialsFile.Write([Entry("Gone")], [new MaterialsInclude("decor", Library)]));
        Assert.Contains("Gone", Assert.Throws<FormatException>(() => MaterialsFile.ApplyIfPresent(SceneWith("Leaf"), _scenePath, Palette.Default)).Message);

        File.WriteAllText(path, MaterialsFile.Write([], [new MaterialsInclude("decor", Library)]));
        Assert.Contains("no entry for material 'Wall'", Assert.Throws<FormatException>(() => MaterialsFile.ApplyIfPresent(SceneWith("Leaf", "Wall"), _scenePath, Palette.Default)).Message);

        WriteLibrary("shared/other.materials", Entry("Leaf"));
        File.WriteAllText(path, MaterialsFile.Write([], [new MaterialsInclude("decor", Library), new MaterialsInclude("other", "shared/other.materials")]));
        var twice = Assert.Throws<FormatException>(() => MaterialsFile.ApplyIfPresent(SceneWith("Leaf"), _scenePath, Palette.Default)).Message;
        Assert.Contains("'Leaf' is in two included files", twice);
        Assert.Contains("other.materials", twice);

        File.WriteAllText(Path.Combine(_root, "shared", "nested.materials"), MaterialsFile.Write([], [new MaterialsInclude("decor", Library)]));
        File.WriteAllText(path, MaterialsFile.Write([], [new MaterialsInclude("nested", "shared/nested.materials")]));
        Assert.Contains("cannot include", Assert.Throws<FormatException>(() => MaterialsFile.ApplyIfPresent(SceneWith("Leaf"), _scenePath, Palette.Default)).Message);

        File.WriteAllText(path, MaterialsFile.Write([], [new MaterialsInclude("decor", "shared/missing.materials")]));
        Assert.Contains("shared/missing.materials", Assert.Throws<FileNotFoundException>(() => MaterialsFile.ApplyIfPresent(SceneWith("Leaf"), _scenePath, Palette.Default)).Message);
    }

    [Theory]
    [InlineData("include.Decor = shared/decor.materials")]
    [InlineData("include.decor = shared/decor.params")]
    [InlineData("include.decor = shared\\decor.materials")]
    [InlineData("include.decor = C:/shared/decor.materials")]
    public void AnIncludeLineNamesAMaterialsFileBelowTheContentRoot(string line)
    {
        Assert.Contains("include.", Assert.Throws<FormatException>(() => MaterialsFile.Read(MaterialsFile.Header + "\n" + line + "\n", "test")).Message);
    }

    [Fact]
    public void SyncIncludesTheLibraryInsteadOfWritingDefaultEntries()
    {
        var path = MaterialsFile.PathFor(_scenePath);
        File.WriteAllText(path, MaterialsFile.Write([Entry("Wall")]));
        var scene = SceneWith("Leaf", "Stone", "Wall", "Floor");
        var sync = MaterialsFile.Sync(scene, _scenePath, null, [Library]);
        Assert.Equal([Library], sync.Included);
        Assert.Equal(["Floor"], sync.Added);
        var text = File.ReadAllText(path);
        Assert.Equal(text, MaterialsFile.Write(MaterialsFile.Read(text, path).Entries, MaterialsFile.Read(text, path).Includes));
        Assert.DoesNotContain("material.Leaf.", text);
        MaterialsFile.ApplyIfPresent(scene, _scenePath, Palette.Default);
        Assert.Equal(0.5f, scene.Materials[0].Transmission);

        // Nothing more to do; a second library of the same file name gets another name.
        sync = MaterialsFile.Sync(scene, _scenePath, null, [Library]);
        Assert.Empty(sync.Included);
        Assert.Empty(sync.Added);
        Assert.Equal(text, File.ReadAllText(path));
        Directory.CreateDirectory(Path.Combine(_root, "more"));
        WriteLibrary("more/decor.materials", Entry("Glass"));
        Assert.Equal(["more/decor.materials"], MaterialsFile.Sync(scene, _scenePath, null, [Library, "more/decor.materials"]).Included);
        Assert.Contains("\ninclude.decor_2 = more/decor.materials\n", File.ReadAllText(path));
    }

    [Fact]
    public void ImportKeepsTheIncludeLinesAndWritesNoEntryForBorrowedMaterials()
    {
        var includes = new[] { new MaterialsInclude("decor", Library) };
        Assert.True(ParamFile.TryParse(MaterialsFile.Write([Entry("Stone") with { A = 0.5f }], includes), out var existing, out _));
        var library = MaterialsLibrary.Load(MaterialsFile.Includes(existing), _root, "test");
        var entries = MaterialsFile.Import(SceneWith("Leaf", "Stone", "Wall"), existing, Palette.Default, TextWriter.Null, library);
        Assert.Equal(["Stone", "Wall"], entries.Select(entry => entry.Name));
        Assert.Equal(0.5f, entries[0].A);
    }

    private void WriteLibrary(string file, params MaterialEntry[] entries) => File.WriteAllText(Path.Combine(_root, file), MaterialsFile.Write(entries));

    private Scene SceneWith(params string[] materials)
    {
        var scene = new Scene("test") { AssetRoot = _root };
        foreach (var name in materials)
            scene.Materials.Add(Material(name));
        return scene;
    }

    private static Material Material(string name) => new(name, 0, 0f, OkLab.SrgbToLinear(new Vector3(128f / 255f)), false);

    private static MaterialEntry Entry(string name) => MaterialsFile.NewEntry(Material(name), Palette.Default);
}
