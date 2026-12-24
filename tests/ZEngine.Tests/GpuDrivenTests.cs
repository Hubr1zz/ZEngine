using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;
using ZEngine.WebGPU;
using Xunit.Abstractions;

namespace ZEngine.Tests;

/// <summary>S5 GPU-driven instances: CPU parts (packing, templates, layout) and the GPU cull against its CPU reference.</summary>
public sealed class GpuDrivenTests
{
    [Fact]
    public void OctahedralPackingRoundTripsUnitVectors()
    {
        var random = new Random(3);
        for (var i = 0; i < 1000; i++)
        {
            var v = Vector3.Normalize(new Vector3(random.NextSingle() * 2 - 1, random.NextSingle() * 2 - 1, random.NextSingle() * 2 - 1));
            var back = DrawInstancePacking.OctDecode(DrawInstancePacking.OctEncode(v));
            Assert.True(Vector3.Distance(v, back) < 1e-4f, $"{v} -> {back}");
        }
    }

    [Fact]
    public void CardTemplatesReproduceTheBakedFoliageMeshes()
    {
        var uv = new Vector4(0.1f, 0.2f, 0.3f, 0.25f);
        FoliageCard[] cards =
        [
            new(new Vector3(1f, 2f, 3f), new Vector3(0.1f, 1f, 0f), new Vector3(0f, 0f, 1f), 0.4f, 1.2f, 0.3f, 1.1f, uv),
            new(new Vector3(-4f, 0.5f, 2f), new Vector3(0f, -1f, 0.2f), new Vector3(1f, 0f, 0f), 0.3f, 2f, -0.2f, 0.9f, uv),
            new(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector3(0f, 1f, 0f), 0.5f, 0.7f, 0f, 1f, uv),
        ];
        Action<FoliageMeshBuilder, FoliageCard>[] builders = [(b, c) => b.AddCard(c), (b, c) => b.AddHang(c), (b, c) => b.AddFlat(c), (b, c) => b.AddCross(c)];
        Action<List<GpuDrawInstance>, FoliageCard>[] packers = [(l, c) => FoliageInstances.AddCard(l, c, 0), (l, c) => FoliageInstances.AddHang(l, c, 0), (l, c) => FoliageInstances.AddFlat(l, c, 0), (l, c) => FoliageInstances.AddCross(l, c, 0)];
        for (var k = 0; k < builders.Length; k++)
        {
            foreach (var card in cards)
            {
                var builder = new FoliageMeshBuilder(0);
                builders[k](builder, card);
                var mesh = builder.Build("test");
                var instances = new List<GpuDrawInstance>();
                packers[k](instances, card);
                var vertex = 0;
                foreach (var instance in instances)
                {
                    var count = (InstanceTemplates.Segments(instance.Kind) + 1) * 2;
                    for (var v = 0; v < count; v++, vertex++)
                    {
                        // The baked flat quad runs around its corners (TL, TR, BR, BL); the template is a strip (TL, TR, BL, BR).
                        var t = instance.Kind == InstanceKind.Flat && v >= 2 ? 5 - v : v;
                        var expected = new Vector3(mesh.Vertices[vertex * Mesh.FloatsPerVertex], mesh.Vertices[vertex * Mesh.FloatsPerVertex + 1], mesh.Vertices[vertex * Mesh.FloatsPerVertex + 2]);
                        var expectedUv = new Vector2(mesh.Vertices[vertex * Mesh.FloatsPerVertex + 6], mesh.Vertices[vertex * Mesh.FloatsPerVertex + 7]);
                        var expectedSway = mesh.Vertices[vertex * Mesh.FloatsPerVertex + 12];
                        var actual = InstanceTemplates.CardVertex(instance, t);
                        Assert.True(Vector3.Distance(expected, actual.World) < 1e-3f, $"kind {k} vertex {v}: {expected} vs {actual.World}");
                        Assert.True(Vector2.Distance(expectedUv, actual.Uv) < 1e-4f, $"kind {k} uv {v}: {expectedUv} vs {actual.Uv}");
                        Assert.True(MathF.Abs(expectedSway - actual.Sway) < 1e-5f, $"kind {k} sway {v}");
                        var sphere = InstanceTemplates.Sphere(instance);
                        Assert.True(Vector3.Distance(new Vector3(sphere.X, sphere.Y, sphere.Z), actual.World) <= sphere.W, $"kind {k} vertex {v} outside the bounding sphere");
                    }
                }
                Assert.Equal(mesh.VertexCount, vertex);
            }
        }
    }

    [Fact]
    public void BatchTemplatesRepeatTheStripTrianglesPerCard()
    {
        var (indices, first) = InstanceTemplates.BuildIndices();
        for (var k = 0; k < InstanceTemplates.KindCount; k++)
        {
            var kind = (InstanceKind)k;
            var segments = InstanceTemplates.Segments(kind);
            var perCard = InstanceTemplates.IndicesPerCard(kind);
            for (var i = 0; i < InstanceTemplates.BatchSize * perCard; i++)
            {
                var (slot, strip) = InstanceTemplates.BatchVertex(2, (int)indices[first[k] + i], segments);
                var local = i % perCard;
                var a = local / 6 * 2;
                int[] corners = [a, a + 1, a + 3, a, a + 3, a + 2];
                Assert.Equal(2 * InstanceTemplates.BatchSize + i / perCard, slot);
                Assert.Equal(corners[local % 6], strip);
            }
        }
    }

    [Fact]
    public void LayoutPadsCellsToWholeWorkgroupsAndSizesTheDraws()
    {
        var instances = GpuDrivenScene.RandomInstances(5000, 3);
        var layout = InstanceLayout.Build(instances, GpuDrivenSettings.CellSize, grassSlots: 4, grassSlotCapacity: 512);
        Assert.Equal(0, layout.Instances.Length % InstanceLayout.GroupSize);
        Assert.Equal(layout.GroupCount * InstanceLayout.GroupSize, layout.Instances.Length);
        Assert.Equal(instances.Count(i => !i.IsEmpty), layout.StaticCount);
        Assert.Equal(layout.StaticCount, layout.Instances.Take(layout.GrassFirstInstance).Count(i => !i.IsEmpty));
        for (var g = 0; g < layout.GroupCount; g++)
        {
            var cell = layout.Cells[layout.Groups[g * 2]];
            for (var i = g * InstanceLayout.GroupSize; i < (g + 1) * InstanceLayout.GroupSize; i++)
            {
                if (!layout.Instances[i].IsEmpty)
                    Assert.Equal(layout.Groups[g * 2], layout.Instances[i].Cell);
            }
            Assert.True(cell.First <= g * InstanceLayout.GroupSize);
        }
        Assert.Equal(layout.Draws.Sum(d => (int)d.Capacity), layout.VisibleCount);
        Assert.Equal(4 * 512, layout.Instances.Length - layout.GrassFirstInstance);
    }

    [Fact]
    public void HizBuildKeepsTheFarthestDepthOfEveryFootprint()
    {
        var random = new Random(5);
        var (w, h) = (37, 21);
        var depth = Enumerable.Range(0, w * h).Select(_ => random.NextSingle()).ToArray();
        var hiz = HizLevels.Build(depth, w, h);
        Assert.Equal(HizLevels.LevelCount(w, h), hiz.Count);
        Assert.Equal(1, hiz.Width(hiz.Count - 1));
        Assert.Equal(1, hiz.Height(hiz.Count - 1));
        for (var level = 0; level < hiz.Count; level++)
        {
            var span = 2 << level;
            for (var y = 0; y < hiz.Height(level); y++)
            {
                for (var x = 0; x < hiz.Width(level); x++)
                {
                    var max = 0f;
                    for (var py = y * span; py < Math.Min((y + 1) * span, h); py++)
                    {
                        for (var px = x * span; px < Math.Min((x + 1) * span, w); px++)
                            max = MathF.Max(max, depth[py * w + px]);
                    }
                    Assert.Equal(max, hiz.Load(level, x, y));
                }
            }
        }
    }
}

/// <summary>A synthetic GPU-driven scene: ground, occluding walls and random dressing cards over 160 x 160 m.</summary>
internal static class GpuDrivenScene
{
    public static List<GpuDrawInstance> RandomInstances(int count, int seed)
    {
        var random = new Random(seed);
        var list = new List<GpuDrawInstance>();
        var kinds = new Action<List<GpuDrawInstance>, FoliageCard>[] { (l, c) => FoliageInstances.AddCard(l, c, 1), (l, c) => FoliageInstances.AddHang(l, c, 1), (l, c) => FoliageInstances.AddFlat(l, c, 1), (l, c) => FoliageInstances.AddCross(l, c, 1) };
        for (var i = 0; i < count; i++)
        {
            var position = new Vector3(random.NextSingle() * 160f - 80f, random.NextSingle() * 4f, random.NextSingle() * 160f - 80f);
            var normal = Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, 0.2f, random.NextSingle() - 0.5f));
            var card = new FoliageCard(position, Vector3.UnitY, normal, 0.2f + random.NextSingle(), 0.3f + random.NextSingle() * 2f, random.NextSingle() * 0.4f - 0.2f, 1f, new Vector4(0f, 0f, 1f, 1f));
            kinds[random.Next(kinds.Length)](list, card);
        }
        return list;
    }

    public static Scene Create(int count, int seed)
    {
        var scene = new Scene("gpu_driven_test");
        var material = scene.DefaultMaterialIndex();
        scene.Materials.Add(new Material("foliage", 0, 0f, Vector3.One, false) { Foliage = true, AlphaCutoff = 0.5f, DoubleSided = true, Wind = 1f });
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-90f, -1f, -90f), new Vector3(90f, 0f, 90f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, material));
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-0.5f, 0f, -12f), new Vector3(0.5f, 8f, 12f)));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateTranslation(6f, 0f, 0f), Vector4.One, material));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(0f, 0f, -10f), Vector4.One, material));
        scene.DrawInstances.AddRange(RandomInstances(count, seed));
        scene.DrawInstanceBounds = (new Vector3(-90f, 0f, -90f), new Vector3(90f, 8f, 90f));
        scene.Camera = new CameraPose(new Vector3(0f, 1.7f, 4f), 0.6f, -0.05f);
        return scene;
    }
}

/// <summary>The GPU cull (instance_cull.wgsl) against <see cref="InstanceCullMath"/>, and its depth pyramid against <see cref="HizLevels.Build"/>.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class GpuDrivenCullTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    [Fact]
    public void GpuCullMatchesTheCpuReference()
    {
        var scene = GpuDrivenScene.Create(20000, 11);
        var settings = new RenderSettings { TaaEnabled = false, WindStrength = 0f, BloomEnabled = false, FogEnabled = false };
        settings.GpuDriven.CardDistance = 70f;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        renderer.Render(target, camera, settings, null);
        renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        var resources = renderer.GpuDriven;
        var layout = resources.Layout;
        Assert.True(resources.OcclusionActive, "the second frame tests occlusion against the first frame's pyramid");

        var args = ReadBuffer<uint>(gpu, resources.ArgsBuffer, layout.Draws.Length * 5);
        var counts = ReadBuffer<uint>(gpu, resources.CountBuffer, layout.Draws.Length);
        var visible = ReadBuffer<uint>(gpu, resources.VisibleBuffer, layout.VisibleCount);
        var depth = ReadDepth(gpu, renderer.Graph.Texture(renderer.Graph.Layout.Depth.Name));
        var cpuHiz = HizLevels.Build(depth, Width, Height);
        // The GPU pyramid after frame 2 equals the one frame 2 culled against (static scene, no wind, no jitter).
        for (var level = 0; level < cpuHiz.Count; level++)
        {
            var gpuLevel = ReadR32(gpu, resources.Hiz!, level, cpuHiz.Width(level), cpuHiz.Height(level));
            for (var y = 0; y < cpuHiz.Height(level); y++)
            {
                for (var x = 0; x < cpuHiz.Width(level); x++)
                    Assert.Equal(cpuHiz.Load(level, x, y), gpuLevel[y * cpuHiz.Width(level) + x]);
            }
        }

        var cull = resources.CurrentCull;
        var segments = resources.CurrentSegments.ToArray();
        var reference = InstanceCullMath.Run(layout, layout.Instances, layout.Cells, segments, cull, cpuHiz);
        var noOcclusion = InstanceCullMath.Run(layout, layout.Instances, layout.Cells, segments, cull with { HizValid = 0 }, null);
        // A cell near a threshold makes its whole workgroup (up to 256 instances) ambiguous.
        Assert.True(reference.Ambiguous.Count < layout.StaticCount / 20, $"{reference.Ambiguous.Count} ambiguous instances");
        var occluded = 0;
        var drawn = 0;
        for (var d = 0; d < layout.Draws.Length; d++)
        {
            var count = (int)counts[d];
            var gpuList = visible.AsSpan((int)layout.Draws[d].VisibleBase, count).ToArray();
            var expected = reference.Visible[d].Where(i => !reference.Ambiguous.Contains(i)).ToArray();
            var actual = gpuList.Where(i => !reference.Ambiguous.Contains(i)).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"draw {layout.DrawNames[d]}: GPU {actual.Length} vs CPU {expected.Length} (unambiguous)");
            Assert.Equal(layout.Draws[d].IndexCount, args[d * 5]);
            Assert.Equal((uint)((count + InstanceTemplates.BatchSize - 1) / InstanceTemplates.BatchSize), args[d * 5 + 1]);
            Assert.Equal(layout.Draws[d].FirstIndex, args[d * 5 + 2]);
            var padded = (int)args[d * 5 + 1] * InstanceTemplates.BatchSize;
            Assert.All(visible.AsSpan((int)layout.Draws[d].VisibleBase + count, padded - count).ToArray(), entry => Assert.Equal(InstanceLayout.NoInstance, entry));
            if (layout.DrawNames[d].EndsWith(".main", StringComparison.Ordinal))
            {
                occluded += noOcclusion.Visible[d].Count - reference.Visible[d].Count;
                drawn += count;
            }
        }
        output.WriteLine($"instances {layout.StaticCount}, main drawn {drawn}, occluded {occluded}, ambiguous {reference.Ambiguous.Count}");
        Assert.True(occluded > 0, "the walls occlude some instances");
        Assert.True(drawn > 0 && drawn < layout.StaticCount / 2, $"{drawn} of {layout.StaticCount} drawn: the frustum and distance cull remove most");
    }

    /// <summary>
    /// Runtime path (no readback, no GPU timing): managed bytes allocated per frame on the render thread after warm-up,
    /// measured with GC.GetAllocatedBytesForCurrentThread over 120 frames.
    /// </summary>
    [Fact]
    public void SteadyFramesAllocateNoManagedMemory()
    {
        var scene = GpuDrivenScene.Create(20000, 11);
        var settings = new RenderSettings();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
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

    internal static T[] ReadBuffer<T>(GpuDevice gpu, WGPUBufferImpl* source, int count) where T : unmanaged
    {
        var bytes = (ulong)(count * sizeof(T));
        var buffer = gpu.CreateBuffer("test.read", Math.Max(bytes, 4), WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            if (bytes > 0)
                WGPU.CommandEncoderCopyBufferToBuffer(encoder, source, 0, buffer, 0, bytes);
            Submit(gpu, encoder);
            return Map<T>(gpu, buffer, count);
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }

    internal static float[] ReadDepth(GpuDevice gpu, GpuTexture texture) => ReadTexture(gpu, texture.Texture, 0, texture.Width, texture.Height, WGPUTextureAspect.DepthOnly);

    internal static float[] ReadR32(GpuDevice gpu, GpuTexture texture, int mip, int width, int height) => ReadTexture(gpu, texture.Texture, mip, width, height, WGPUTextureAspect.All);

    private static float[] ReadTexture(GpuDevice gpu, WGPUTextureImpl* texture, int mip, int width, int height, WGPUTextureAspect aspect)
    {
        var row = (uint)((width * 4 + 255) / 256 * 256);
        var bytes = (ulong)(row * height);
        var buffer = gpu.CreateBuffer("test.texture", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            var source = new WGPUTexelCopyTextureInfo { texture = texture, mipLevel = (uint)mip, aspect = aspect };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = row, rowsPerImage = (uint)height } };
            var extent = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = 1 };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            Submit(gpu, encoder);
            var raw = Map<byte>(gpu, buffer, (int)bytes);
            var result = new float[width * height];
            for (var y = 0; y < height; y++)
                MemoryMarshal.Cast<byte, float>(raw.AsSpan((int)(y * row), width * 4)).CopyTo(result.AsSpan(y * width));
            return result;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }

    private static void Submit(GpuDevice gpu, WGPUCommandEncoderImpl* encoder)
    {
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);
        WGPU.QueueSubmit(gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
    }

    private static T[] Map<T>(GpuDevice gpu, WGPUBufferImpl* buffer, int count) where T : unmanaged
    {
        var bytes = (nuint)(count * sizeof(T));
        Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, Math.Max(bytes, 4), out var message), message);
        var data = new ReadOnlySpan<T>(WGPU.BufferGetConstMappedRange(buffer, 0, Math.Max(bytes, 4)), count).ToArray();
        WGPU.BufferUnmap(buffer);
        return data;
    }
}
