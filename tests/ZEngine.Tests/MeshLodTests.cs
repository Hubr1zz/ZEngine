using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Streaming;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>Models with levels of detail for tests: glTF files of boxes, and meshes.</summary>
internal static class LodModels
{
    /// <summary>A box standing on the ground, <paramref name="size"/> wide and high.</summary>
    public static Mesh Box(string name, float size) => BuiltinScenes.Box(name, new Vector3(-size / 2f, 0f, -size / 2f), new Vector3(size / 2f, size, size / 2f));

    /// <summary><paramref name="mesh"/> with coarser levels and the box around them all.</summary>
    public static Mesh With(Mesh mesh, params Mesh[] lods)
    {
        Mesh[] levels = [mesh, .. lods];
        mesh.SetLods(lods, levels.Select(level => level.BoundsMin).Aggregate(Vector3.Min), levels.Select(level => level.BoundsMax).Aggregate(Vector3.Max));
        return mesh;
    }

    /// <summary>A node per entry; its mesh has a box of the given size per part, in one of two materials.</summary>
    public static string Write(string folder, params (string Name, Vector3 Move, (float Size, int Material)[] Parts)[] nodes)
    {
        var bytes = new List<byte>();
        var accessors = new List<object>();
        var views = new List<object>();
        var meshes = new List<object>();
        foreach (var node in nodes)
        {
            var primitives = new List<object>();
            foreach (var (size, material) in node.Parts)
            {
                var box = Box("", size);
                var positions = Enumerable.Range(0, box.VertexCount).Select(i => new Vector3(box.Vertices[i * Mesh.FloatsPerVertex], box.Vertices[i * Mesh.FloatsPerVertex + 1], box.Vertices[i * Mesh.FloatsPerVertex + 2])).ToArray();
                primitives.Add(new { attributes = new { POSITION = Add<Vector3>(positions, 5126, "VEC3", box) }, indices = Add<uint>(box.Indices, 5125, "SCALAR", null), material });
            }
            meshes.Add(new { name = node.Name, primitives });
        }
        var json = JsonSerializer.Serialize(new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = Enumerable.Range(0, nodes.Length) } },
            nodes = nodes.Select((node, i) => new { name = node.Name, mesh = i, translation = new[] { node.Move.X, node.Move.Y, node.Move.Z } }),
            materials = new[] { "wood", "leaf" }.Select(name => new { name, pbrMetallicRoughness = new { baseColorFactor = new[] { 0.6f, 0.5f, 0.4f, 1f } } }),
            meshes,
            accessors,
            bufferViews = views,
            buffers = new[] { new { byteLength = bytes.Count, uri = "data:application/octet-stream;base64," + Convert.ToBase64String([.. bytes]) } },
        });
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "model.gltf");
        File.WriteAllText(path, json);
        return path;

        int Add<T>(T[] values, int component, string type, Mesh? bounds) where T : unmanaged
        {
            var data = MemoryMarshal.AsBytes(values.AsSpan());
            views.Add(new { buffer = 0, byteOffset = bytes.Count, byteLength = data.Length });
            bytes.AddRange(data);
            if (bounds == null)
                accessors.Add(new { bufferView = views.Count - 1, componentType = component, count = values.Length, type });
            else
                accessors.Add(new { bufferView = views.Count - 1, componentType = component, count = values.Length, type, min = Floats(bounds.BoundsMin), max = Floats(bounds.BoundsMax) });
            return accessors.Count - 1;
        }

        static float[] Floats(Vector3 v) => [v.X, v.Y, v.Z];
    }
}

/// <summary>Which level is drawn (<see cref="MeshLodMath"/>), the lod.* params and the levels in glTF files.</summary>
public sealed class MeshLodTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"lod-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    // The sphere of a model that covers the given share of the screen height.
    private static Vector4 At(in MeshLodUniforms lod, float size) => new(lod.Camera + new Vector3(0f, 0f, -lod.Scale / size), 1f);

    [Fact]
    public void EveryPixelBelongsToExactlyOneLevel()
    {
        var lod = MeshLodUniforms.From(new MeshLodSettings { Fade = 0.1f, Cull = 0f }, new Vector3(3f, 2f, 1f), 60f, 4);
        for (var last = 1; last < Mesh.MaxLevels; last++)
        {
            var most = 0;
            for (var size = 0.9f; size > 0.005f; size *= 0.997f)
            {
                var sphere = At(lod, size);
                var end = 0f;
                var drawn = 0;
                // From the coarser level to the finer one the noise values follow each other without a gap.
                for (var level = last; level >= 0; level--)
                {
                    var flags = MeshLodMath.Flags(level, last);
                    if (!MeshLodMath.Selected(lod, 0, flags, sphere, out var margin))
                        continue;
                    var pixels = MeshLodMath.Pixels(lod, flags, sphere);
                    if (margin > 1e-4f)
                        Assert.Equal(end, pixels.X, 3);
                    end = pixels.Y;
                    drawn++;
                }
                Assert.InRange(drawn, 1, 2);
                Assert.Equal(1f, end);
                most = Math.Max(most, drawn);
            }
            Assert.Equal(2, most);
        }
    }

    [Theory]
    [InlineData(0.5f, 0, 0, 0)]
    [InlineData(0.2f, 1, 1, 2)]
    [InlineData(0.05f, 2, 2, 2)]
    [InlineData(0.015f, 2, -1, -1)]
    [InlineData(0.003f, -1, -1, -1)]
    public void ShadowsAreCoarserInTheFarCascades(float size, int picture, int nearShadow, int farShadow)
    {
        // Views: 0 picture, 1..4 cascades, 5 a lamp. 0.5: the second cascade is one level coarser than the picture.
        var lod = MeshLodUniforms.From(new MeshLodSettings { Fade = 0f, ShadowBias = 1 }, Vector3.Zero, 60f, 4);
        if (size == 0.5f)
            farShadow = 1;
        Assert.Equal([picture, nearShadow, farShadow, farShadow, farShadow, nearShadow], Enumerable.Range(0, 6).Select(view => Drawn(lod, view, size)));
        // The smallest sizes and the bias are for models with levels only.
        Assert.True(MeshLodMath.Selected(lod, 3, 0, At(lod, size), out _));
    }

    private static int Drawn(MeshLodUniforms lod, int view, float size) => Enumerable.Range(0, 3).Where(level => MeshLodMath.Selected(lod, view, MeshLodMath.Flags(level, 2), At(lod, size), out _)).DefaultIfEmpty(-1).Single();

    [Fact]
    public void AForcedLevelIgnoresTheSize()
    {
        foreach (var (settings, level) in ((MeshLodSettings, int)[])[(new MeshLodSettings { Force = 1, ShadowBias = 1 }, 1), (new MeshLodSettings { Force = 3 }, 2), (new MeshLodSettings { Enabled = false, Force = 1 }, 0)])
        {
            var lod = MeshLodUniforms.From(settings, Vector3.Zero, 60f, 4);
            Assert.False(settings.IsFading);
            foreach (var size in (float[])[0.9f, 0.1f, 0.0001f])
                Assert.All(Enumerable.Range(0, 6), view => Assert.Equal(level, Drawn(lod, view, size)));
        }
    }

    [Fact]
    public void ParamsKeepTheSwitchesApart()
    {
        var settings = new RenderSettings();
        Assert.True(ParamFile.TryParse("lod.switch = 0.2 0.5 0.19\nlod.fade = 7\nlod.shadow_bias = 9\nlod.force = 12\nlod.cull = nan\n", out var file, out var error), error);
        settings.Apply(file);
        var lod = settings.Lod;
        Assert.Equal(0.2f, lod.Switch.X);
        Assert.True(lod.Switch.Y * (1f + lod.Fade) < lod.Switch.X * (1f - lod.Fade) + 1e-3f);
        Assert.True(lod.Switch.Z < lod.Switch.Y);
        Assert.Equal((0.1f, 3, 3, new MeshLodSettings().Cull), (lod.Fade, lod.ShadowBias, lod.Force, lod.Cull));
        Assert.True(lod.Enabled);
    }

    private (Scene Scene, string Log) Load(params (string Name, Vector3 Move, (float Size, int Material)[] Parts)[] nodes)
    {
        using var log = new StringWriter(CultureInfo.InvariantCulture);
        return (GltfLoader.Load(LodModels.Write(_folder, nodes), log), log.ToString());
    }

    [Fact]
    public void NodesNamedAfterLevelsAreOneObject()
    {
        var at = new Vector3(4f, 0f, 2f);
        // Level 2 has no leaves left; the levels are not in order in the file.
        var (scene, log) = Load(("Tree_LOD1", at, [(2f, 1), (1f, 0)]), ("Stone", default, [(1f, 0)]), ("Tree_LOD0", at, [(1.1f, 0), (1.9f, 1)]), ("tree_lod2", at, [(0.9f, 0)]));
        Assert.DoesNotContain("warning", log);
        Assert.Equal(3, scene.Instances.Count);
        var stone = scene.Meshes[scene.Instances[0].MeshIndex];
        var wood = scene.Meshes[scene.Instances[1].MeshIndex];
        var leaf = scene.Meshes[scene.Instances[2].MeshIndex];
        Assert.Empty(stone.Lods);
        Assert.Equal((1.1f, 1f, 0.9f), (wood.BoundsMax.Y, wood.Lods[0].BoundsMax.Y, wood.Lods[1].BoundsMax.Y));
        Assert.Equal((1.9f, 2f, 0), (leaf.BoundsMax.Y, leaf.Lods[0].BoundsMax.Y, leaf.Lods[1].VertexCount));
        // Both parts switch together, by the box around everything.
        Assert.Equal((wood.CullMin, wood.CullMax), (leaf.CullMin, leaf.CullMax));
        Assert.Equal(new Vector3(1f, 2f, 1f), wood.CullMax);
        Assert.Equal(at, scene.Instances[1].World.Translation);
    }

    [Theory]
    [InlineData("LOD1,LOD2", "LOD1")]
    [InlineData("LOD0,LOD2", "LOD0")]
    [InlineData("LOD0,LOD0", "LOD0")]
    [InlineData("LOD0,LOD1@moved", "LOD0")]
    [InlineData("LOD0,LOD1@leaf", "LOD0")]
    public void ABrokenChainKeepsOnlyItsFinestLevel(string levels, string kept)
    {
        var nodes = levels.Split(',').Select((level, i) => ($"Bush_{level.Split('@')[0]}", level.EndsWith("@moved", StringComparison.Ordinal) ? Vector3.UnitX : default, new[] { (1f - i * 0.1f, level.EndsWith("@leaf", StringComparison.Ordinal) ? 1 : 0) })).ToArray();
        var (scene, log) = Load(nodes);
        Assert.Contains("warning: levels of detail of", log);
        var mesh = scene.Meshes[Assert.Single(scene.Instances).MeshIndex];
        Assert.StartsWith($"Bush_{kept}#", mesh.Name);
        Assert.Equal(1f, mesh.BoundsMax.Y);
        Assert.Empty(mesh.Lods);
    }

    [Fact]
    public void MoreLevelsThanFitAreLeftOut()
    {
        var (scene, log) = Load([.. Enumerable.Range(0, 6).Select(i => ($"Bush_LOD{i}.001", default(Vector3), new[] { (1f - i * 0.1f, 0) }))]);
        Assert.Contains("only the first 4 are used", log);
        Assert.Equal(3, scene.Meshes[Assert.Single(scene.Instances).MeshIndex].Lods.Count);
    }
}

/// <summary>Meshes with levels of detail on a real device. That the cull picks the same as the CPU is in <see cref="MeshDrawGpuTests"/>.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class MeshLodGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    private static readonly CameraPose _camera = new(new Vector3(0f, 1.6f, 6f), 0f, -0.05f);

    /// <summary>Rows of two-material things from near to far, on a ground under a sun with shadows; <paramref name="thing"/> makes the mesh.</summary>
    private static Scene Rows(Func<Mesh> thing)
    {
        var scene = new Scene("lod_rows") { Camera = _camera };
        var ground = scene.DefaultMaterialIndex();
        scene.Materials.Add(new Material("red", 0, 0f, new Vector3(0.8f, 0.3f, 0.2f), false));
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-60f, -0.1f, -120f), new Vector3(60f, 0f, 20f)));
        scene.Meshes.Add(thing());
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, ground));
        for (var i = 0; i < 160; i++)
            scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateRotationY(i) * Matrix4x4.CreateTranslation(i % 8 * 2.2f - 8f + i / 8 * 0.3f, 0f, 2f - i / 8 * (1f + i * 0.02f)), new Vector4(0.7f, 0.8f, 0.6f, 1f), i % 3 == 0 ? ground : ground + 1));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, -0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        return scene;
    }

    private static RenderSettings Settings(MeshLodSettings lod, bool taa = false) => new() { TaaEnabled = taa, BloomEnabled = false, FogEnabled = false, ProbeEnabled = false, Lod = lod };

    private static Mesh Three() => LodModels.With(LodModels.Box("thing", 1f), LodModels.Box("thing 1", 0.8f), LodModels.Box("thing 2", 0.5f));

    private static byte[] Picture(Scene scene, RenderSettings settings, int frames = 2)
    {
        var result = Headless.Render(scene, Width, Height, settings, _camera, frames);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    [Fact]
    public void AForcedLevelLooksLikeThatMeshAlone()
    {
        var pictures = new List<byte[]>();
        foreach (var (force, size) in (ReadOnlySpan<(int, float)>)[(0, 1f), (1, 0.8f), (2, 0.5f)])
        {
            var forced = Picture(Rows(Three), Settings(new MeshLodSettings { Force = force }));
            Assert.True(forced.SequenceEqual(Picture(Rows(() => LodModels.Box("thing", size)), Settings(new MeshLodSettings()))), $"level {force}");
            pictures.Add(forced);
        }
        Assert.False(pictures[0].SequenceEqual(pictures[1]) || pictures[1].SequenceEqual(pictures[2]));
        Assert.True(pictures[0].SequenceEqual(Picture(Rows(Three), Settings(new MeshLodSettings { Enabled = false }))));
    }

    /// <summary>With the same shape in every level nothing may tell where one gives way to the next: no pixel is left out or drawn by a wrong level.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FadingLevelsLeaveNoHoles(bool taa)
    {
        var lod = new MeshLodSettings { Fade = 0.1f, Cull = 0f, ShadowCull = 0f };
        var plain = Picture(Rows(() => LodModels.Box("thing", 1f)), Settings(lod, taa), 5);
        var levels = Rows(() => LodModels.With(LodModels.Box("thing", 1f), LodModels.Box("thing 1", 1f), LodModels.Box("thing 2", 1f)));
        Assert.True(plain.SequenceEqual(Picture(levels, Settings(lod, taa), 5)));
        // The scene does have instances between two levels.
        var fading = Headless.Render(levels, Width, Height, Settings(lod, taa), _camera, 2, gpuTiming: true).MeshLevels.Sum(level => level.Draws);
        var single = Headless.Render(levels, Width, Height, Settings(lod with { Fade = 0f }, taa), _camera, 2, gpuTiming: true).MeshLevels.Sum(level => level.Draws);
        output.WriteLine($"{fading} draws with fading, {single} without");
        Assert.True(fading > single + 5);
    }

    [Fact]
    public void CullingChangesNothingWithLevelsEither()
    {
        var scene = Rows(Three);
        var settings = Settings(new MeshLodSettings { ShadowBias = 1 }, taa: true);
        byte[]? first = null;
        foreach (var (cull, occlusion) in (ReadOnlySpan<(bool, bool)>)[(false, false), (true, false), (true, true), (false, true)])
        {
            settings.CullEnabled = cull;
            settings.CullOcclusion = occlusion;
            var moved = _camera with { Position = _camera.Position + new Vector3(0.8f, 0.2f, -1.5f), Yaw = 0.3f };
            var result = Headless.Render(scene, Width, Height, settings, _camera, 10, gpuTiming: true, cameraTo: moved);
            output.WriteLine($"cull {cull}, occlusion {occlusion}: {result.MeshDraws} drawn, {result.MeshDrawsCulled} left out; triangles {string.Join(" ", result.MeshLevels.Select(level => level.Triangles))}, in shadows {string.Join(" ", result.MeshLevels.Select(level => level.ShadowTriangles))}");
            Assert.Equal(0, result.GpuErrors);
            first ??= result.Pixels;
            Assert.True(first.SequenceEqual(result.Pixels), $"cull {cull}, occlusion {occlusion}");
            Assert.True(result.MeshLevels[0].Draws > 0 && result.MeshLevels[1].Draws > 0 && result.MeshLevels[2].Draws > 0);
        }
    }

    [Fact]
    public void AMovedInstanceTakesAllItsLevelsAlong()
    {
        static Matrix4x4 Place(int i) => Matrix4x4.CreateTranslation(i % 5 - 2f, 0.3f, -i * 0.8f);
        var scene = Rows(Three);
        var settings = Settings(new MeshLodSettings());
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var readback = new Readback(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        renderer.Render(target, _camera, settings, null);
        for (var i = 1; i < 40; i++)
            renderer.SetInstanceTransform(i, Place(i));
        renderer.Render(target, _camera, settings, null);
        // The run table made anew keeps them moving.
        renderer.Meshes.MarkRunsChanged();
        renderer.Render(target, _camera, settings, readback);
        Assert.Equal(0, gpu.ErrorCount);
        var fresh = Rows(Three);
        for (var i = 1; i < 40; i++)
            fresh.Instances[i] = fresh.Instances[i] with { World = Place(i) };
        Assert.True(readback.Pixels.SequenceEqual(Picture(fresh, settings)));
        var flags = GpuDrivenCullTests.ReadBuffer<uint>(gpu, renderer.Meshes.FlagBuffer, (int)renderer.Meshes.SlotCapacity);
        Assert.Equal(39 * 3, flags.Count(value => MeshMotionMath.DynamicIndex(value) >= 0));
        Assert.All(flags.Where(value => MeshMotionMath.DynamicIndex(value) >= 0).GroupBy(MeshMotionMath.DynamicIndex), group => Assert.Equal([0, 1, 2], group.Select(MeshLodMath.LevelOf).Order()));
    }

    /// <summary>A model larger than a cell stays whole in a streamed world, and is drawn with the level its size asks for.</summary>
    [Fact]
    public void AStreamedModelHasItsLevels()
    {
        using var world = new WorldFolder();
        var model = LodModels.Write(world.PathOf("model"), ("Tree_LOD0", default, [(20f, 0), (18f, 1)]), ("Tree_LOD1", default, [(19f, 0), (17f, 1)]), ("Tree_LOD2", default, [(16f, 0)])).Replace('\\', '/');
        File.AppendAllText(world.PathOf("hall.scene"), $"\nentity.tree.transform.position = 1 -30 0\nentity.tree.transform.rotation = 0 0 0\nentity.tree.transform.scale = 1 1 1\nentity.tree.model.source = {model}\n");
        using var rooms = world.Open();
        var trees = rooms.Content.Regions.SelectMany(region => region.Index.Meshes).Distinct().Select(rooms.Content.LoadMesh).Where(mesh => mesh.Lods.Count > 0).OrderByDescending(mesh => mesh.BoundsMax.Y).ToArray();
        Assert.Equal([20f, 18f], trees.Select(mesh => mesh.BoundsMax.Y));
        Assert.Equal([19f, 16f], trees[0].Lods.Select(mesh => mesh.BoundsMax.Y));
        Assert.Equal([17f, float.MinValue], trees[1].Lods.Select(mesh => mesh.BoundsMax.Y));
        Assert.All(trees, tree => Assert.Equal(new Vector3(10f, 20f, 10f), tree.CullMax));

        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var presentation = new WorldPresentation(rooms.Content, palette, rooms.Queue, true, rooms.Log, allowGaps: true);
        presentation.Scene.PaletteOpen = palette;
        presentation.Scene.PaletteClosed = palette;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            var camera = new CameraPose(new Vector3(0f, 1.6f, 0f), 0f, 0f);
            renderer.Meshes.CollectStats = true;
            foreach (var force in (int[])[-1, 0, 1, 2])
            {
                renderer.Render(target, camera, Settings(new MeshLodSettings { Force = force }), null);
                var drawn = renderer.Meshes.Levels.Select(level => level.Draws + level.ShadowDraws).ToArray();
                output.WriteLine($"force {force}: draws per level {string.Join(" ", drawn)}, {renderer.Meshes.LiveCount} slots of {renderer.Meshes.InstanceCount} instances");
                Assert.Equal(3, renderer.Meshes.LiveCount - renderer.Meshes.InstanceCount);
                Assert.Equal(force > 0, drawn[1] + drawn[2] > 0);
            }
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void TheDebugViewShowsTheLevels()
    {
        var settings = Settings(new MeshLodSettings { Force = 1 });
        settings.DebugView = DebugView.Lod;
        settings.CullBackFaces = false;
        var pixels = Picture(Rows(Three), settings);
        // Yellow: red and green well above blue.
        var yellow = Enumerable.Range(0, Width * Height).Count(i => pixels[i * 4] > pixels[i * 4 + 2] + 60 && pixels[i * 4 + 1] > pixels[i * 4 + 2] + 60);
        output.WriteLine($"{yellow} yellow pixels");
        Assert.True(yellow > 2000);
    }
}
