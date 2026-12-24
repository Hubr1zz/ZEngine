using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>What a scene's meshes need of the pool, and the message when one buffer cannot hold it.</summary>
public sealed class MeshPoolSizeTests
{
    private const ulong Limit = 1UL << 20;
    private const int LimitVertices = (int)Limit / Mesh.Stride;
    private const int LimitIndices = (int)Limit / sizeof(uint);

    private static Mesh Make(string name, int vertices, int indices) => new(name, new float[vertices * Mesh.FloatsPerVertex], new uint[indices]);

    [Fact]
    public void EveryUploadedMeshCountsOnceUpToTheLimit()
    {
        var half = Make("half", LimitVertices / 2, LimitIndices / 2);
        // The same object again takes no room, and a mesh without triangles is never uploaded.
        var meshes = new[] { half, half, Make("rest", LimitVertices / 2, LimitIndices / 2), Make("points", 100, 0) };
        Assert.Equal(((uint)LimitVertices, (uint)LimitIndices), MeshPool.Require(meshes, Limit));
        Assert.Equal((0u, 0u), MeshPool.Require([], Limit));
    }

    [Fact]
    public void TooManyVerticesNameTheTotalTheLimitAndTheLargestMeshes()
    {
        var meshes = new[] { Make("small", 16, 3), Make("c", LimitVertices / 4, 3), Make("a", LimitVertices, 3), Make("b", LimitVertices / 2, 3) };
        var error = Assert.Throws<MeshPoolFullException>(() => MeshPool.Require(meshes, Limit));
        Assert.Equal("the meshes of the scene do not fit into one GPU buffer (at most 1 MiB): 1.8 MiB of vertices in 4 mesh(es), the largest 'a' 1 MiB, 'b' 0.5 MiB, 'c' 0.3 MiB", error.Message);
    }

    [Fact]
    public void TooManyIndicesAreNamedToo()
    {
        var error = Assert.Throws<MeshPoolFullException>(() => MeshPool.Require([Make("dense", 3, LimitIndices + 3)], Limit));
        Assert.Contains("1.1 MiB of indices in 1 mesh(es), the largest 'dense'", error.Message);
        Assert.DoesNotContain("vertices", error.Message);
        error = Assert.Throws<MeshPoolFullException>(() => MeshPool.Require([Make("both", LimitVertices + 1, LimitIndices + 3)], Limit));
        Assert.Contains("of vertices", error.Message);
        Assert.Contains("of indices", error.Message);
    }
}

/// <summary>The same on a real device with its real limit: the message comes instead of a wgpu error, and what was drawn before still is.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class MeshPoolLimitTests : IDisposable
{
    private const int BlockBytes = 60 << 20;

    // Shared by the meshes, which count (and upload) one by one.
    private static readonly uint[] _blockIndices = new uint[BlockBytes / sizeof(uint)];

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-pool-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Blocks of 60 MiB of indices.</summary>
    private static Mesh[] Blocks(int count) => [.. Enumerable.Range(0, count).Select(i => new Mesh($"block{i}", new float[3 * Mesh.FloatsPerVertex], _blockIndices))];

    private static Scene SceneOf(params Mesh[] meshes)
    {
        var scene = BuiltinScenes.Triangle();
        scene.Meshes.AddRange(meshes);
        return scene;
    }

    private static byte[] Draw(Renderer renderer, GpuDevice gpu)
    {
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var readback = new Readback(gpu, 64, 64);
        renderer.Render(target, BuiltinScenes.Triangle().DefaultCamera(), new RenderSettings { TaaEnabled = false, ProbeEnabled = false }, readback);
        return readback.Pixels.ToArray();
    }

    [Fact]
    public void ASceneThatIsTooLargeIsRefusedBeforeWgpuSeesIt()
    {
        using var gpu = GpuDevice.Create(null);
        var shared = new float[BlockBytes / sizeof(float)];
        var vertices = Enumerable.Range(0, 5).Select(i => new Mesh($"city{i}", shared, [0, 1, 2])).ToArray();
        var error = Assert.Throws<MeshPoolFullException>(() => new Renderer(gpu, SceneOf(vertices), WGPUTextureFormat.RGBA8Unorm, TextWriter.Null));
        Assert.Contains("MiB of vertices in 6 mesh(es), the largest 'city0' 60 MiB", error.Message);
        error = Assert.Throws<MeshPoolFullException>(() => new Renderer(gpu, SceneOf(Blocks(5)), WGPUTextureFormat.RGBA8Unorm, TextWriter.Null));
        Assert.Contains("MiB of indices in 6 mesh(es), the largest 'block0' 60 MiB", error.Message);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void SpareRoomIsCutToWhatOneBufferMayHave()
    {
        using var gpu = GpuDevice.Create(null);
        using var pool = new MeshPool(gpu, [], uint.MaxValue, 100);
        Assert.Equal(gpu.MaxBufferSize, pool.VertexBytes);
        Assert.Equal(100u, pool.IndexCapacity);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void ARefusedSwapLeavesTheRendererAsItWas()
    {
        using var gpu = GpuDevice.Create(null);
        using var renderer = new Renderer(gpu, SceneOf(), WGPUTextureFormat.RGBA8Unorm, TextWriter.Null);
        var before = Draw(renderer, gpu);
        var used = (renderer.MeshPool.VerticesUsed, renderer.MeshPool.IndicesUsed);
        Assert.Throws<MeshPoolFullException>(() => renderer.ReplaceScene(SceneOf(Blocks(5))));
        Assert.Equal(used, (renderer.MeshPool.VerticesUsed, renderer.MeshPool.IndicesUsed));
        Assert.Equal(before, Draw(renderer, gpu));
        Assert.True(renderer.ReplaceScene(SceneOf()));
        Assert.Equal(before, Draw(renderer, gpu));
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void ASceneThatFitsOnlyWithoutGapsGetsANewPool()
    {
        using var gpu = GpuDevice.Create(null);
        var blocks = Blocks(4);
        using var renderer = new Renderer(gpu, SceneOf(blocks), WGPUTextureFormat.RGBA8Unorm, TextWriter.Null);
        var before = Draw(renderer, gpu);
        // 120 MiB become free in two pieces of 60; 100 more do not fit behind the 240 there are.
        var large = new Mesh("large", new float[3 * Mesh.FloatsPerVertex], new uint[(100 << 20) / sizeof(uint)]);
        Assert.True(renderer.ReplaceScene(SceneOf(blocks[1], blocks[3], large)));
        Assert.All(renderer.MeshRanges, range => Assert.False(range.IsEmpty));
        Assert.Equal((220u << 20) / sizeof(uint) + 3, renderer.MeshPool.IndicesUsed);
        Assert.Equal(before, Draw(renderer, gpu));
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void TheEditorKeepsThePictureAndSaysWhy()
    {
        using var gpu = GpuDevice.Create(null);
        using var view = View(gpu, "crate");
        var scene = view.Scene;
        var renderer = view.Renderer;
        view.Show(Compose("huge"), dragging: false);
        Assert.Contains("at most 256 MiB", view.Error);
        Assert.Same(scene, view.Scene);
        Assert.Same(renderer, view.Renderer);
        Draw(view.Renderer, gpu);
        // As in a play session: the copy for it is just as large.
        Assert.Throws<MeshPoolFullException>(() => view.ShowPlay(view.CopyForPlay()));
        Assert.Same(scene, view.Scene);
        view.Show(Compose("post"), dragging: false);
        Assert.Null(view.Error);
        Assert.Equal(["entity.post"], view.Scene.InstanceOwners);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void TheEditorOpensASceneThatIsTooLargeEmpty()
    {
        using var gpu = GpuDevice.Create(null);
        using var view = View(gpu, "huge");
        Assert.Contains("at most 256 MiB", view.Error);
        Draw(view.Renderer, gpu);
        view.Show(Compose("crate"), dragging: false);
        Assert.Null(view.Error);
        Assert.Equal(["entity.crate"], view.Scene.InstanceOwners);
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>The scene behind a streamed picture is drawn when that ends, so it must not become too large meanwhile.</summary>
    [Fact]
    public void AnEditBehindAStreamedPictureIsRefusedToo()
    {
        using var gpu = GpuDevice.Create(null);
        using var view = View(gpu, "crate");
        view.ShowStreamed(BuiltinScenes.Triangle());
        view.Show(Compose("huge"), dragging: false);
        Assert.Contains("at most 256 MiB", view.Error);
        view.EndStreamed();
        Assert.Equal(["entity.crate"], view.Scene.InstanceOwners);
        view.Show(Compose("huge"), dragging: false);
        Assert.Contains("at most 256 MiB", view.Error);
        Assert.Equal(0, gpu.ErrorCount);
    }

    private ComposedScene Compose(string name)
    {
        var path = Path.Combine(_folder, "room.scene");
        File.WriteAllText(path, $"entity.{name}.box.size = 1 1 1\n");
        return ComposedScene.Load(path, new PrefabLibrary(TestScenes.Registry));
    }

    // A scene with the entity "huge" gets more meshes than fit.
    private SceneView View(GpuDevice gpu, string name)
    {
        var builder = new SceneBuilder(_folder, null, null, 1, _ => new PaletteSet(Palette.Default, Palette.Default, RegionPalettes.None))
        {
            AddExtras = (scene, source) =>
            {
                if (source.Find("entity.huge") != null)
                    scene.Meshes.AddRange(Blocks(5));
            },
        };
        return new SceneView(gpu, WGPUTextureFormat.RGBA8Unorm, builder, new RenderSettings { ProbeEnabled = false }, Path.Combine(_folder, "bake"), Compose(name), TextWriter.Null);
    }
}
