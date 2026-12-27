using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools.Assets;

namespace ZEngine.Tests;

/// <summary>Which files a game's scene text names (<c>ZTestbed scenes refs</c>), and which of them a published game would miss.</summary>
public sealed class ContentReferencesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zengine-refs-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FieldsPrefabsIncludesAndModelFilesAreFollowed()
    {
        Write("game/room.scene", "entity.crate.model.source = game/crate.gltf\nentity.fern.model.source = shared/decor/models/fern.glb\nentity.lamp.prefab = prefab.lamp\nentity.sky.model.source = none\n");
        Write("game/room.materials", MaterialsFile.Write([], [new MaterialsInclude("decor", "shared/decor/models/decor.materials")]));
        Write("game/crate.gltf", """{"asset":{"version":"2.0"},"buffers":[{"uri":"crate.bin"},{"uri":"data:application/octet-stream;base64,AA=="}],"images":[{"uri":"textures/wood%20old.png"}]}""");
        Write("shared/lamp.prefab", "entity.lamp.model.source = elsewhere/lamp.glb\n");
        Write("shared/decor/models/fern.glb", "{}");
        foreach (var file in (string[])["game/crate.bin", "game/textures/wood old.png", "shared/decor/models/decor.materials"])
            Write(file, "");

        // A file that is no model says so instead of a JSON error; a Git LFS pointer in its place says how to get the model.
        Write("game/broken.scene", "entity.broken.model.source = game/broken.glb\n");
        Write("game/broken.glb", "not a model\n");
        Assert.Contains("broken.glb: not a glTF file", Assert.Throws<FormatException>(() => ContentReferences.Collect(_root, "game", new PrefabLibrary(TestScenes.Registry))).Message);
        Write("game/broken.glb", "version https://git-lfs.github.com/spec/v1\noid sha256:0\nsize 1\n");
        Assert.Contains("git lfs pull", Assert.Throws<FormatException>(() => ContentReferences.Collect(_root, "game", new PrefabLibrary(TestScenes.Registry))).Message);
        File.Delete(Path.Combine(_root, "game/broken.scene"));
        File.Delete(Path.Combine(_root, "game/broken.glb"));

        var prefabs = PrefabLibrary.Scan(TestScenes.Registry, Path.Combine(_root, "game"), Path.Combine(_root, "shared"));
        var references = ContentReferences.Collect(_root, "game", prefabs);
        Assert.Equal(["elsewhere/lamp.glb", "game/crate.bin", "game/crate.gltf", "game/textures/wood old.png", "shared/decor/models/decor.materials", "shared/decor/models/fern.glb", "shared/lamp.prefab"], references.Select(reference => reference.File));
        Assert.Contains("room.scene:2: entity.fern.model.source", references.Single(reference => reference.File.EndsWith("fern.glb", StringComparison.Ordinal)).From);
        Assert.Contains("include.decor", references.Single(reference => reference.File.EndsWith("decor.materials", StringComparison.Ordinal)).From);

        // The lamp's model is neither the game's nor in a folder it shares; nothing else is wrong.
        var problem = Assert.Single(ContentReferences.Problems(references, _root, ["game", "shared"]));
        Assert.Contains("lamp.prefab:1: entity.lamp.model.source: 'elsewhere/lamp.glb' is outside the game's content", problem);

        // A published game that was not given the fern.
        File.Delete(Path.Combine(_root, "shared/decor/models/fern.glb"));
        Assert.Contains(ContentReferences.Problems(references, _root, ["game", "shared", "elsewhere"]), line => line.EndsWith("'shared/decor/models/fern.glb' not found", StringComparison.Ordinal));
    }

    [Fact]
    public void AParticleTypeBringsTheTypesOfItsHitLineAndItsCustomModules()
    {
        Write("game/room.scene", "entity.pipe.emitter.type = shared/particles/drip.particle\n");
        Write("shared/particles/drip.particle", "spawn = lifetime\nupdate = gravity wgsl:eddy\ncollide = depth\nhit = splash ripple\nhit.splash.count = 3\nrender = streak\n");
        Write("shared/particles/splash.particle", "spawn = lifetime\nupdate = gravity wgsl:swirl\nrender = streak\n");
        Write("shared/particles/unused.particle", "spawn = lifetime\n");
        var references = ContentReferences.Collect(_root, "game", new PrefabLibrary(TestScenes.Registry));
        Assert.Equal(["shared/particles/drip.particle", "shared/particles/eddy.wgsl", "shared/particles/ripple.particle", "shared/particles/splash.particle", "shared/particles/swirl.wgsl"], references.Select(reference => reference.File));
        Assert.Contains("drip.particle: hit = ripple", references.Single(reference => reference.File.EndsWith("ripple.particle", StringComparison.Ordinal)).From);
        // What is not next to the type file is missing in a published game too.
        Assert.Equal(3, ContentReferences.Problems(references, _root, ["game", "shared"]).Count(line => line.EndsWith("not found", StringComparison.Ordinal)));

        // The rain takes its types from the folder a .params file names; all of them come along, other files there do not.
        Write("game/room.params", "particle.enabled = 1\nparticle.types = ../shared/particles\n");
        Write("shared/particles/notes.txt", "");
        references = ContentReferences.Collect(_root, "game", new PrefabLibrary(TestScenes.Registry));
        Assert.Contains("shared/particles/unused.particle", references.Select(reference => reference.File));
        Assert.DoesNotContain("shared/particles/notes.txt", references.Select(reference => reference.File));
        Assert.Contains("room.params: particle.types", references.Single(reference => reference.File.EndsWith("unused.particle", StringComparison.Ordinal)).From);
        Write("game/room.params", "particle.types = ../shared/rain\n");
        Assert.Contains(ContentReferences.Problems(ContentReferences.Collect(_root, "game", new PrefabLibrary(TestScenes.Registry)), _root, ["game", "shared"]), line => line.EndsWith("'shared/rain' not found", StringComparison.Ordinal));
    }
    [Fact]
    public void AFolderIsNotItsNeighbourWithALongerName()
    {
        Assert.True(ContentReferences.IsUnder("assets/decor/a.glb", "assets"));
        Assert.True(ContentReferences.IsUnder("games/Empty/assets/a.glb", "games/Empty/assets/"));
        Assert.False(ContentReferences.IsUnder("assets2/a.glb", "assets"));
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
