using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Render;
using ZEngine.Streaming;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>First-fit ranges of the mesh pool and the slot table.</summary>
public sealed class RangeAllocatorTests
{
    [Fact]
    public void ItTakesTheFirstFittingRangeAndMergesFreedNeighbours()
    {
        var allocator = new RangeAllocator(100);
        Assert.True(allocator.TryAllocate(10, out var a));
        Assert.True(allocator.TryAllocate(20, out var b));
        Assert.True(allocator.TryAllocate(30, out var c));
        Assert.Equal((0u, 10u, 30u), (a, b, c));
        Assert.Equal(60u, allocator.Used);
        allocator.Free(b, 20);
        // First fit: the hole at 10 takes a range that fits, a larger one goes to the end.
        Assert.True(allocator.TryAllocate(15, out var d));
        Assert.Equal(10u, d);
        Assert.True(allocator.TryAllocate(6, out var e));
        Assert.Equal(60u, e);
        Assert.False(allocator.TryAllocate(40, out _));
        allocator.Free(d, 15);
        allocator.Free(a, 10);
        allocator.Free(c, 30);
        // 0..60 merged into one range again: 0..60 free, 60..66 used, 66..100 free.
        Assert.Equal(new (uint, uint)[] { (0, 60), (66, 34) }, allocator.FreeRanges.ToArray());
        Assert.True(allocator.TryAllocate(60, out var f));
        Assert.Equal(0u, f);
        allocator.Free(f, 60);
        allocator.Free(e, 6);
        Assert.Equal(new (uint, uint)[] { (0, 100) }, allocator.FreeRanges.ToArray());
        Assert.Equal(0u, allocator.Used);
    }

    [Fact]
    public void GrowingExtendsTheTrailingFreeRange()
    {
        var allocator = new RangeAllocator(10);
        Assert.True(allocator.TryAllocate(4, out _));
        Assert.False(allocator.TryAllocate(10, out _));
        allocator.Grow(20);
        Assert.Equal(new (uint, uint)[] { (4, 16) }, allocator.FreeRanges.ToArray());
        Assert.True(allocator.TryAllocate(10, out var start));
        Assert.Equal(4u, start);
        allocator.Grow(40);
        Assert.Equal(new (uint, uint)[] { (14, 26) }, allocator.FreeRanges.ToArray());
        Assert.True(allocator.TryAllocate(0, out _));
    }

    [Fact]
    public void FreeingWhatIsNotTakenThrows()
    {
        var allocator = new RangeAllocator(10);
        Assert.True(allocator.TryAllocate(5, out var start));
        allocator.Free(start, 5);
        Assert.Throws<InvalidOperationException>(() => allocator.Free(start, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => allocator.Free(8, 5));
    }
}

/// <summary><see cref="GpuMeshInstance"/> (and the WGSL helpers it mirrors) against System.Numerics.</summary>
public sealed class GpuMeshInstanceTests
{
    [Fact]
    public void ItTransformsLikeTheMatrixAndNormalsLikeTheInverseTranspose()
    {
        var random = new Random(5);
        for (var k = 0; k < 500; k++)
        {
            var scale = new Vector3(0.2f + random.NextSingle() * 3f, 0.2f + random.NextSingle() * 3f, 0.2f + random.NextSingle() * 3f);
            if (k % 3 == 0)
                scale.X = -scale.X;
            var shear = Matrix4x4.Identity;
            shear.M21 = random.NextSingle() - 0.5f;
            shear.M31 = random.NextSingle() - 0.5f;
            shear.M32 = random.NextSingle() - 0.5f;
            var rotation = Matrix4x4.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() * 6f, random.NextSingle() * 6f);
            var world = Matrix4x4.CreateScale(scale) * shear * rotation * Matrix4x4.CreateTranslation(random.NextSingle() * 50f - 25f, random.NextSingle() * 10f, random.NextSingle() * 50f - 25f);
            var instance = GpuMeshInstance.From(world, new Vector4(0.1f, 0.2f, 0.3f, 1f), 7);
            Assert.Equal((new Vector3(0.1f, 0.2f, 0.3f), 7u), (instance.BaseColor, instance.Material));
            var p = new Vector3(random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f);
            AssertNear(Vector3.Transform(p, world), instance.Point(p), 1e-4f);
            AssertNear(Vector3.TransformNormal(p, world), instance.Vector(p), 1e-4f);
            Assert.True(Matrix4x4.Invert(world, out var inverse));
            var n = Vector3.Normalize(p + new Vector3(0.01f));
            var expected = Vector3.Normalize(Vector3.TransformNormal(n, Matrix4x4.Transpose(inverse)));
            AssertNear(expected, Vector3.Normalize(instance.Normal(n)), 1e-4f);
        }
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance) => Assert.True(Vector3.Distance(expected, actual) <= tolerance * MathF.Max(1f, expected.Length()), $"expected {expected}, got {actual}");
}

/// <summary>The GPU-driven mesh draws (mesh_cull.wgsl and the indirect passes) on a real device.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class MeshDrawGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>
    /// 20,000 random boxes of 12 meshes in 4 materials (one that casts no shadow) on a ground, two walls in front of the
    /// camera, a sun with 4 cascades and two shadowed spot lamps: main view plus 6 shadow views. <paramref name="hasLods"/>:
    /// two thirds of the meshes have one or three coarser levels of detail.
    /// </summary>
    private static Scene CullScene(bool hasLods)
    {
        var scene = new Scene("mesh_cull_test");
        var first = scene.DefaultMaterialIndex();
        scene.Materials.Add(new Material("red", 1, 0f, new Vector3(0.8f, 0.3f, 0.2f), false));
        scene.Materials.Add(new Material("blue", 2, 0f, new Vector3(0.2f, 0.3f, 0.8f), false));
        scene.Materials.Add(new Material("ghost", 3, 0f, new Vector3(0.6f), false) { CastsShadows = false });
        int[] materials = [first, first + 1, first + 2, first + 3];
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-90f, -1f, -90f), new Vector3(90f, 0f, 90f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, first));
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-0.5f, 0f, -12f), new Vector3(0.5f, 8f, 12f)));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateTranslation(6f, 0f, 0f), Vector4.One, first));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(0f, 0f, -10f), Vector4.One, first));
        for (var m = 0; m < 12; m++)
            scene.Meshes.Add(BuiltinScenes.Box($"box{m}", new Vector3(-0.3f - m * 0.02f, 0f, -0.3f), new Vector3(0.3f, 0.6f + m * 0.1f, 0.3f + m * 0.03f)));
        for (var m = 0; m < 12 && hasLods; m++)
        {
            if (m % 3 > 0)
                LodModels.With(scene.Meshes[2 + m], [.. Enumerable.Range(1, m % 3 * 2 - 1).Select(level => LodModels.Box($"box{m} {level}", 0.6f - level * 0.1f))]);
        }
        var random = new Random(23);
        for (var i = 0; i < 20000; i++)
        {
            var scale = new Vector3(0.5f + random.NextSingle(), 0.5f + random.NextSingle() * 2f, 0.5f + random.NextSingle());
            if (i % 7 == 0)
                scale.Z = -scale.Z;
            var position = new Vector3(random.NextSingle() * 160f - 80f, 0f, random.NextSingle() * 160f - 80f);
            // Not around the camera (0, 1.7, 4): a box there would fill the view.
            if (Vector2.Distance(new Vector2(position.X, position.Z), new Vector2(0f, 4f)) < 5f)
                position.X += 10f;
            var world = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationY(random.NextSingle() * 6.28f) * Matrix4x4.CreateTranslation(position);
            scene.Instances.Add(new MeshInstance(2 + random.Next(12), world, new Vector4(0.5f + random.NextSingle() * 0.5f), materials[random.Next(4)]));
        }
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, 0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        scene.Lights.Add(new Light(LightType.Spot, new Vector3(2f, 6f, -3f), Vector3.Normalize(new Vector3(0.2f, -1f, -0.3f)), new Vector3(1f, 0.8f, 0.6f), 400f, 30f, 0.3f, 0.6f));
        scene.Lights.Add(new Light(LightType.Spot, new Vector3(-4f, 5f, 2f), Vector3.Normalize(new Vector3(-0.2f, -1f, 0.2f)), new Vector3(0.6f, 0.8f, 1f), 300f, 25f, 0.3f, 0.6f));
        scene.Camera = new CameraPose(new Vector3(0f, 1.7f, 4f), 0.6f, -0.05f);
        return scene;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeshCullMatchesTheCpuReference(bool hasLods)
    {
        var scene = CullScene(hasLods);
        var settings = new RenderSettings { TaaEnabled = false, WindStrength = 0f, BloomEnabled = false, FogEnabled = false, ProbeEnabled = false };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.Camera!.Value;
        renderer.Render(target, camera, settings, null);
        var prevHiz = ReadPyramid(gpu, renderer.GpuDriven);
        renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        var hiz = ReadPyramid(gpu, renderer.GpuDriven);
        var meshes = renderer.Meshes;
        Assert.Equal(6, renderer.Shadows.Views.Count);
        Assert.Equal(7, meshes.CullViewCount);
        Assert.True(meshes.LateActive, "the second frame tests occlusion against the first frame's pyramid");
        var cull = meshes.CurrentCull;
        var capacity = (int)meshes.SlotCapacity;
        var flags = GpuDrivenCullTests.ReadBuffer<uint>(gpu, meshes.FlagBuffer, capacity);
        Assert.Equal(meshes.Flags.ToArray(), flags);
        var bounds = GpuDrivenCullTests.ReadBuffer<Vector4>(gpu, meshes.BoundsBuffer, capacity);
        var args = GpuDrivenCullTests.ReadBuffer<uint>(gpu, meshes.ArgsBuffer, meshes.ArgsLength);
        var visible = GpuDrivenCullTests.ReadBuffer<uint>(gpu, meshes.VisibleBuffer, capacity * (meshes.ViewSlots + 2));
        var counts = GpuDrivenCullTests.ReadBuffer<uint>(gpu, meshes.CountBuffer, meshes.ViewSlots + 2);
        var runs = meshes.Runs.ToArray();
        var input = new MeshCullMath.Input(bounds, flags, meshes.CurrentPlanes.ToArray(), meshes.CullViewCount, runs, cull, meshes.CurrentLod, prevHiz, hiz, meshes.ArgsLength);
        var reference = MeshCullMath.Run(input);

        int[] views = [.. Enumerable.Range(0, meshes.CullViewCount), (int)cull.LateView];
        var ambiguous = 0;
        foreach (var view in views)
        {
            var region = visible.AsSpan(view * capacity, (int)counts[view]).ToArray();
            var skip = reference.Ambiguous[view];
            ambiguous += skip.Count;
            var expected = reference.Visible[view].Where(slot => !skip.Contains(slot)).ToArray();
            var actual = region.Where(slot => !skip.Contains(slot)).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"view {view}: GPU {actual.Length} vs CPU {expected.Length} (unambiguous)");
            if (skip.Count == 0)
                Assert.Equal(reference.Visible[view].Count, (int)counts[view]);
            foreach (var run in runs)
            {
                var draw = MeshCullMath.Draw(run, view, cull);
                if (draw == GpuMeshRun.None)
                    continue;
                var at = (int)draw * 5;
                Assert.Equal((run.IndexCount, run.FirstIndex, run.BaseVertex), (args[at], args[at + 2], args[at + 3]));
                var drawn = visible.AsSpan((int)args[at + 4], (int)args[at + 1]).ToArray();
                Assert.All(drawn, slot => Assert.InRange(slot, run.FirstSlot, run.FirstSlot + run.Count - 1));
                var want = reference.Visible[view].Where(slot => slot >= run.FirstSlot && slot < run.FirstSlot + run.Count && !skip.Contains(slot));
                Assert.True(want.SequenceEqual(drawn.Where(slot => !skip.Contains(slot))), $"view {view}, run at slot {run.FirstSlot}: arguments do not cover its visible slots");
                if (skip.Count == 0)
                    Assert.Equal(reference.Args.AsSpan(at, 5).ToArray(), args.AsSpan(at, 5).ToArray());
            }
        }
        // Shadow views never list a slot that casts no shadow.
        for (var view = 1; view < meshes.CullViewCount; view++)
            Assert.All(visible.AsSpan(view * capacity, (int)counts[view]).ToArray(), slot => Assert.Equal(MeshCullMath.Live | MeshCullMath.Casts, flags[slot] & 3u));
        if (hasLods)
        {
            Assert.Equal(20003, meshes.InstanceCount);
            Assert.All(Enumerable.Range(0, Mesh.MaxLevels), level => Assert.Contains(reference.Visible[0], slot => MeshLodMath.LevelOf(flags[slot]) == level));
            // The far cascades are a level coarser: some instance is in the second cascade with another level than in the picture.
            Assert.Contains(reference.Visible[2], slot => MeshLodMath.LevelOf(flags[slot]) == 1);
        }
        var retested = reference.Retest.Sum(word => System.Numerics.BitOperations.PopCount(word));
        output.WriteLine($"slots {meshes.LiveCount}, runs {runs.Length} ({meshes.ShadowRunCount} casting), main {counts[0]}, retested {retested}, recovered {counts[cull.LateView]}, shadow {string.Join(" ", Enumerable.Range(1, 6).Select(v => counts[v]))}, ambiguous {ambiguous}");
        Assert.True(ambiguous < meshes.LiveCount / 50, $"{ambiguous} ambiguous slots");
        Assert.True(retested > 0, "the walls occlude some instances");
        Assert.True(counts[0] > 0 && counts[0] < meshes.LiveCount / 2, $"{counts[0]} of {meshes.LiveCount} drawn: the frustum and the walls remove most");
    }

    /// <summary>The pyramid as the GPU holds it, at the logical size of every level.</summary>
    private static HizLevels ReadPyramid(GpuDevice gpu, GpuDrivenResources resources)
    {
        var (width, height) = resources.HizDepthSize;
        var count = resources.HizLevelCount;
        var widths = new int[count];
        var heights = new int[count];
        var depths = new float[count][];
        for (var level = 0; level < count; level++)
        {
            width = (width + 1) / 2;
            height = (height + 1) / 2;
            widths[level] = width;
            heights[level] = height;
            depths[level] = GpuDrivenCullTests.ReadR32(gpu, resources.Hiz!, level, width, height);
        }
        return new HizLevels(widths, heights, depths);
    }

    /// <summary>a2_shaft as the testbed builds it (materials, dressing, moisture, weathering, particles), probes off.</summary>
    private static (Scene Scene, RenderSettings Settings) Shaft()
    {
        var assets = Path.Combine(TestRepo.Root, "testbed", "assets");
        var paramsPath = Path.Combine(assets, "a2_shaft.params");
        var open = PaletteFile.Load(Path.Combine(assets, "palettes", "a2_shaft.open.palette"));
        var closed = PaletteFile.Load(Path.Combine(assets, "palettes", "a2_shaft.closed.palette"));
        var builder = new SceneBuilder(TestRepo.Root, paramsPath, null, 1, _ => new PaletteSet(open, closed, RegionPalettes.None));
        var scene = builder.Load(ComposedScene.Load(Path.Combine(assets, "a2_shaft.scene"), TestScenes.Prefabs()), new SceneCache(), TextWriter.Null);
        var settings = new RenderSettings();
        settings.Apply(ParamFile.Load(paramsPath), TextWriter.Null);
        settings.ProbeEnabled = false;
        return (scene, settings);
    }

    private static RenderSettings With(RenderSettings settings, bool cull, bool occlusion)
    {
        var copy = settings.Copy();
        copy.CullEnabled = cull;
        copy.CullOcclusion = occlusion;
        return copy;
    }

    [Fact]
    public void TheShaftLooksTheSameWithAndWithoutCulling()
    {
        var (scene, settings) = Shaft();
        // Their blending order may change from run to run (ParticlePass).
        scene.Particles = null;
        Assert.True(scene.Cameras.Count >= 3);
        var start = scene.Cameras[0].Pose;
        var moved = start with { Position = start.Position + new Vector3(0.6f, 0.1f, -0.8f), Yaw = start.Yaw + 0.35f };
        (string Name, CameraPose Pose, CameraPose? To, int Frames)[] poses =
        [
            (scene.Cameras[0].Name, start, null, 2),
            (scene.Cameras[1].Name, scene.Cameras[1].Pose, null, 2),
            (scene.Cameras[2].Name, scene.Cameras[2].Pose, null, 2),
            ("moving", start, moved, 10),
        ];
        settings.TaaEnabled = true;
        foreach (var (name, pose, to, frames) in poses)
        {
            var all = Headless.Render(scene, Width, Height, With(settings, false, false), pose, frames, gpuTiming: true, cameraTo: to);
            var frustum = Headless.Render(scene, Width, Height, With(settings, true, false), pose, frames, gpuTiming: true, cameraTo: to);
            var occlusion = Headless.Render(scene, Width, Height, With(settings, true, true), pose, frames, gpuTiming: true, cameraTo: to);
            var offWithOcclusion = Headless.Render(scene, Width, Height, With(settings, false, true), pose, frames, gpuTiming: true, cameraTo: to);
            output.WriteLine($"{name}: drawn all {all.MeshDraws}, frustum {frustum.MeshDraws} ({frustum.MeshDrawsCulled} culled), occlusion {occlusion.MeshDraws} ({occlusion.MeshDrawsCulled} culled, {occlusion.MeshLateDraws} by the second phase)");
            Assert.Equal(0, all.GpuErrors + frustum.GpuErrors + occlusion.GpuErrors + offWithOcclusion.GpuErrors);
            Assert.True(all.Pixels.SequenceEqual(frustum.Pixels), $"{name}: frustum culling changed the picture");
            Assert.True(all.Pixels.SequenceEqual(occlusion.Pixels), $"{name}: occlusion culling changed the picture");
            Assert.True(all.Pixels.SequenceEqual(offWithOcclusion.Pixels), $"{name}: cull.occlusion without cull.enabled changed the picture");
            Assert.Equal(all.MeshDraws + all.MeshDrawsCulled, frustum.MeshDraws + frustum.MeshDrawsCulled);
            Assert.Equal(all.MeshDraws + all.MeshDrawsCulled, occlusion.MeshDraws + occlusion.MeshDrawsCulled);
            Assert.True(frustum.MeshDrawsCulled > all.MeshDrawsCulled, $"{name}: the frustum culled nothing");
            Assert.True(occlusion.MeshDrawsCulled >= frustum.MeshDrawsCulled, $"{name}: occlusion drew more than the frustum alone");
        }
    }

    private static WorldPresentation Present(OpenWorld rooms)
    {
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var presentation = new WorldPresentation(rooms.Content, palette, rooms.Queue, true, rooms.Log);
        presentation.Scene.PaletteOpen = palette;
        presentation.Scene.PaletteClosed = palette;
        return presentation;
    }

    private static readonly CameraPose Hall = new(new Vector3(-6.5f, 2.6f, 4.5f), -1.13f, -0.14f);

    [Fact]
    public void TheStreamedWorldLooksTheSameWithAndWithoutCulling()
    {
        byte[]? reference = null;
        var unculled = (Total: 0, Culled: 0);
        foreach (var (cull, occlusion) in (ReadOnlySpan<(bool, bool)>)[(false, false), (true, false), (true, true)])
        {
            using var rooms = OpenWorld.Rooms();
            var presentation = Present(rooms);
            using var gpu = GpuDevice.Create(null);
            using var target = new OffscreenTarget(gpu, Width, Height);
            using var readback = new Readback(gpu, Width, Height);
            var settings = new RenderSettings { TaaEnabled = false, CullEnabled = cull, CullOcclusion = occlusion };
            using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
            {
                renderer.Meshes.CollectStats = true;
                for (var i = 0; i < 3; i++)
                    renderer.Render(target, Hall, settings, null);
                renderer.Render(target, Hall, settings, readback);
                output.WriteLine($"cull {cull}, occlusion {occlusion}: {renderer.Meshes.LiveCount} live slots, drawn {renderer.Meshes.Drawn}, culled {renderer.Meshes.Culled}, second phase {renderer.Meshes.LateDrawn}");
                Assert.True(renderer.Meshes.LiveCount > 0);
                if (reference == null)
                {
                    // Without culling only slots that cast no shadow are left out of the shadow views.
                    reference = (byte[])readback.Pixels.Clone();
                    unculled = (renderer.Meshes.Drawn + renderer.Meshes.Culled, renderer.Meshes.Culled);
                }
                else
                {
                    Assert.True(reference.SequenceEqual(readback.Pixels), $"cull {cull}, occlusion {occlusion} changed the picture");
                    Assert.Equal(unculled.Total, renderer.Meshes.Drawn + renderer.Meshes.Culled);
                    Assert.True(renderer.Meshes.Culled > unculled.Culled, "the cull left nothing out");
                }
            }
            Assert.Equal(0, gpu.ErrorCount);
        }
    }

    // A box of 1 m and an upright square of 1 m beside it whose front side looks away from the camera (at +Z).
    private static Scene Sides(bool doubleSided, Matrix4x4 box)
    {
        var scene = new Scene("sides") { Camera = new CameraPose(new Vector3(0.6f, 0.8f, 4f), 0f, -0.1f) };
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(0.3f)), new PaletteStop(1f, new Vector3(0.9f))], new Vector3(0.6f), 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("one", 0, 0f, Vector3.One, false) { DoubleSided = doubleSided });
        scene.Meshes.Add(BuiltinScenes.Box("box", new Vector3(-0.5f), new Vector3(0.5f)));
        var whole = BuiltinScenes.Box("whole", new Vector3(0.7f, -0.5f, -0.1f), new Vector3(1.7f, 0.5f, 0f));
        // Of the thin box only the triangles that face -Z.
        var back = whole.Indices.Chunk(3).Where(corner => whole.Vertices[(int)corner[0] * Mesh.FloatsPerVertex + 5] < -0.5f).SelectMany(corner => corner).ToArray();
        scene.Meshes.Add(new Mesh("back", whole.Vertices, back));
        scene.Instances.Add(new MeshInstance(0, box, Vector4.One, 0));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, Vector4.One, 0));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(-0.4f, -0.6f, -1f)), Vector3.One, 1f, 0f, 0f, 0f));
        return scene;
    }

    private static byte[] SidesPicture(bool doubleSided, Matrix4x4 box, bool cull)
    {
        var settings = new RenderSettings { TaaEnabled = false, BloomEnabled = false, FogEnabled = false, CullBackFaces = cull, ClearColor = new Vector3(0f, 0f, 1f) };
        var result = Headless.Render(Sides(doubleSided, box), Width, Height, settings);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    // Pixels that are not the blue background, left (box) and right (square) of the gap between the two.
    private static (int Box, int Square) Covered(byte[] pixels)
    {
        var (box, square) = (0, 0);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 2] > pixels[i] + 80)
                continue;
            if (i / 4 % Width < Width / 2)
                box++;
            else
                square++;
        }
        return (box, square);
    }

    /// <summary>cull.backfaces: a closed mesh looks the same, a one-sided square is gone from behind, a double-sided one stays.</summary>
    [Fact]
    public void BackFacesAreOnlyLeftOutOfOneSidedMaterials()
    {
        var turned = Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-0.6f, 0f, 0f);
        var all = Covered(SidesPicture(false, turned, false));
        var culled = Covered(SidesPicture(false, turned, true));
        output.WriteLine($"all {all}, culled {culled}");
        Assert.True(all.Box > 500 && all.Square > 500);
        Assert.Equal((all.Box, 0), culled);
        Assert.Equal(SidesPicture(true, turned, false), SidesPicture(true, turned, true));
    }

    /// <summary>A mirrored instance is not drawn inside out, also when it is mirrored while the renderer runs.</summary>
    [Fact]
    public void MirroredInstancesKeepTheirFrontFaces()
    {
        var plain = Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-0.6f, 0f, 0f);
        var mirrored = Matrix4x4.CreateScale(-1f, 1f, 1f) * plain;
        var expected = SidesPicture(false, mirrored, false);
        var got = SidesPicture(false, mirrored, true);
        Assert.Equal(Covered(expected).Box, Covered(got).Box);
        for (var i = 0; i < got.Length; i++)
        {
            if (i / 4 % Width < Width / 2)
                Assert.Equal(expected[i], got[i]);
        }

        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        var scene = Sides(false, plain);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        renderer.Render(target, scene.Camera!.Value, new RenderSettings(), null);
        Assert.Equal([true], renderer.Meshes.Groups.ToArray().Select(group => group.OneSided));
        renderer.SetInstanceTransform(0, mirrored);
        renderer.Render(target, scene.Camera!.Value, new RenderSettings(), null);
        Assert.Equal([false, true], renderer.Meshes.Groups.ToArray().Select(group => group.OneSided));
        renderer.SetInstanceTransform(0, plain);
        renderer.Render(target, scene.Camera!.Value, new RenderSettings(), null);
        Assert.Equal([true], renderer.Meshes.Groups.ToArray().Select(group => group.OneSided));
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void SteadyShaftFramesAllocateNoManagedMemory()
    {
        var (scene, settings) = Shaft();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.Camera!.Value;
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        Assert.True(renderer.Meshes.MainRunCount > 0);
        const int frames = 120;
        var perFrame = ManagedAllocation.PerFrame(frames, i =>
        {
            renderer.Render(target, camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
    }

    [Fact]
    public void SteadyStreamedFramesAllocateNoManagedMemory()
    {
        using var rooms = OpenWorld.Rooms();
        var presentation = Present(rooms);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        var settings = new RenderSettings();
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            for (var i = 0; i < 8; i++)
                renderer.Render(target, Hall, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
            Assert.True(renderer.Meshes.MainRunCount > 0);
            const int frames = 120;
            var perFrame = ManagedAllocation.PerFrame(frames, i =>
            {
                renderer.Render(target, Hall, settings, null);
                WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
            });
            output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames");
            Assert.Equal(0.0, perFrame);
        }
        Assert.Equal(0, gpu.ErrorCount);
    }
}
