using System.Numerics;
using ZEngine.Render;
using ZEngine.WebGPU;
using Xunit.Abstractions;

namespace ZEngine.Tests;

/// <summary>S5 grass: field grid, CPU blade mirror, the meadow scene file.</summary>
public sealed class GrassTests
{
    public const string Meadow = "testbed/assets/meadow/meadow.scene";

    public static Scene LoadMeadow() => TestScenes.Load(Meadow);

    [Fact]
    public void FieldGridSamplesCornerAlignedAndBilinear()
    {
        var grid = new FieldGrid(new Vector2(-2f, -2f), 4f, 3, 3, [0, 1, 2, 3, 4, 5, 6, 7, 8]);
        Assert.Equal(0f, grid.Sample(-2f, -2f));
        Assert.Equal(8f, grid.Sample(2f, 2f));
        Assert.Equal(4f, grid.Sample(0f, 0f));
        Assert.Equal(3.5f, grid.Sample(-1f, 0f), 5);
        Assert.Equal(8f, grid.Sample(9f, 9f));
    }

    [Fact]
    public void BladesFollowTheDensityMapAndRepeat()
    {
        var ground = new FieldGrid(new Vector2(-16f), 32f, 2, 2, [1, 1, 1, 1]);
        var full = new FieldGrid(new Vector2(-16f), 32f, 2, 2, [1, 1, 1, 1]);
        var empty = new FieldGrid(new Vector2(-16f), 32f, 2, 2, [0, 0, 0, 0]);
        var blades = new GrassBlades(16, 0.3f, 0.6f, 0.05f, 0.2f, 3);
        var dense = new GrassField(ground, full, empty, blades, 3);
        var bare = new GrassField(ground, empty, empty, blades, 3);
        for (var index = 0u; index < 256; index++)
        {
            var blade = GrassMath.Blade(dense, -1, 0, index, out _, out _);
            Assert.False(blade.IsEmpty);
            Assert.Equal(InstanceKind.Blade, blade.Kind);
            Assert.Equal(3, blade.Material);
            Assert.InRange(blade.Position.X, -8f, 0f);
            Assert.InRange(blade.Position.Z, 0f, 8f);
            Assert.Equal(1f, blade.Position.Y);
            Assert.InRange(blade.Height, 0.3f, 0.6f);
            Assert.Equal(blade, GrassMath.Blade(dense, -1, 0, index, out _, out _));
            Assert.True(GrassMath.Blade(bare, -1, 0, index, out _, out _).IsEmpty);
        }
        Assert.True(GrassMath.Blade(dense, -1, 0, 256, out _, out _).IsEmpty, "past grid² candidates");
        Assert.True(GrassMath.Blade(dense, 5, 0, 0, out _, out _).IsEmpty, "outside the field");
    }

    [Fact]
    public void MeadowLoadsWithGrassAndAMover()
    {
        var scene = LoadMeadow();
        var grass = Assert.IsType<GrassField>(scene.Grass);
        Assert.Equal(11, grass.RingSize);
        Assert.Equal(0, grass.SlotCapacity % InstanceLayout.GroupSize);
        Assert.Contains(scene.Materials, material => material.Name == FieldScene.GrassMaterial && material.Foliage);
        var mover = Assert.Single(scene.Movers);
        var position = mover.PositionAt(1.25f, scene.Field);
        Assert.Equal(scene.Field!.Sample(position.X, position.Z) + mover.Radius, position.Y, 4);
        // The ground mesh puts a vertex on every height sample.
        var ground = scene.Meshes[0];
        Assert.Equal(grass.Ground.Width * grass.Ground.Height, ground.VertexCount);
        Assert.Equal(grass.Ground.At(5, 7), ground.Vertices[(7 * grass.Ground.Width + 5) * Mesh.FloatsPerVertex + 1]);
    }

    [Fact]
    public void ChunkBoundsHoldEveryBlade()
    {
        var grass = LoadMeadow().Grass!;
        foreach (var (cx, cz) in new[] { (0, 0), (-3, 2), (5, -6), (-12, -12) })
        {
            var (min, max) = grass.ChunkBounds(cx, cz);
            for (var index = 0u; index < grass.Blades.Grid * grass.Blades.Grid; index++)
            {
                var blade = GrassMath.Blade(grass, cx, cz, index, out _, out _);
                if (blade.IsEmpty)
                    continue;
                var sphere = InstanceTemplates.Sphere(blade);
                var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
                Assert.True(Vector3.Min(center - new Vector3(sphere.W), min) == min && Vector3.Max(center + new Vector3(sphere.W), max) == max, $"chunk ({cx}, {cz}) blade {index}");
            }
        }
    }
}

/// <summary>S5 grass on the GPU: generation against the CPU mirror, the cull of the blades, steady-state allocation.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class GrassGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    [Fact]
    public void GrassGenerationAndCullMatchTheCpuMirror()
    {
        var scene = GrassTests.LoadMeadow();
        var settings = new RenderSettings { TaaEnabled = false, WindStrength = 0f, BloomEnabled = false, FogEnabled = false };
        settings.GpuDriven.Occlusion = false;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        var resources = renderer.GpuDriven;
        var layout = resources.Layout;
        var grass = resources.Grass!;
        var field = grass.Field;
        var instances = ReadBuffer<GpuDrawInstance>(gpu, resources.InstanceBuffer, layout.Instances.Length);
        var cells = ReadBuffer<GpuCullCell>(gpu, resources.CellBuffer, layout.Cells.Length);

        var compared = 0;
        var skipped = 0;
        for (var slot = 0; slot < layout.GrassSlots; slot++)
        {
            Assert.True(grass.SlotAssigned[slot]);
            var (cx, cz) = grass.SlotChunks[slot];
            var cell = cells[layout.GrassFirstCell + slot];
            Assert.Equal(field.ChunkInField(cx, cz), cell.Count != 0);
            if (cell.Count == 0)
                continue;
            for (var index = 0; index < layout.GrassSlotCapacity; index++)
            {
                var gpuBlade = instances[layout.GrassFirstInstance + slot * layout.GrassSlotCapacity + index];
                var cpuBlade = GrassMath.Blade(field, cx, cz, (uint)index, out var keepValue, out var density);
                if (MathF.Abs(keepValue - density) < 1e-4f)
                {
                    skipped++;
                    continue;
                }
                Assert.Equal(cpuBlade.IsEmpty, gpuBlade.IsEmpty);
                if (cpuBlade.IsEmpty)
                    continue;
                Assert.True(Vector3.Distance(cpuBlade.Position, gpuBlade.Position) < 1e-4f, $"slot {slot} blade {index}: {cpuBlade.Position} vs {gpuBlade.Position}");
                Assert.True(MathF.Abs(cpuBlade.Height - gpuBlade.Height) < 1e-4f, $"slot {slot} blade {index}: height {cpuBlade.Height} vs {gpuBlade.Height}, density {density}");
                Assert.Equal(cpuBlade.Width, gpuBlade.Width, 5);
                Assert.Equal(cpuBlade.Seed, gpuBlade.Seed);
                Assert.Equal(cpuBlade.MaterialKind, gpuBlade.MaterialKind);
                Assert.Equal((uint)(layout.GrassFirstCell + slot), gpuBlade.Cell);
                Assert.True(Math.Abs((int)cpuBlade.Extra - (int)gpuBlade.Extra) <= 1);
                Assert.True(Vector3.Distance(DrawInstancePacking.OctDecode(cpuBlade.Facing), DrawInstancePacking.OctDecode(gpuBlade.Facing)) < 1e-3f);
                compared++;
            }
        }

        // The cull of this frame against the CPU reference on the GPU's own instances and cells.
        var cull = resources.CurrentCull;
        var segments = resources.CurrentSegments.ToArray();
        var reference = InstanceCullMath.Run(layout, instances, cells, segments, cull, null);
        var counts = ReadBuffer<uint>(gpu, resources.CountBuffer, layout.Draws.Length);
        var visible = ReadBuffer<uint>(gpu, resources.VisibleBuffer, layout.VisibleCount);
        var drawn = new int[layout.Draws.Length];
        for (var d = 0; d < layout.Draws.Length; d++)
        {
            var gpuList = visible.AsSpan((int)layout.Draws[d].VisibleBase, (int)counts[d]).ToArray();
            var expected = reference.Visible[d].Where(i => !reference.Ambiguous.Contains(i)).ToArray();
            var actual = gpuList.Where(i => !reference.Ambiguous.Contains(i)).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"draw {layout.DrawNames[d]}: GPU {actual.Length} vs CPU {expected.Length} (unambiguous)");
            drawn[d] = gpuList.Length;
        }
        var main = drawn[segments[layout.GrassSegment].DrawMain];
        var alt = drawn[segments[layout.GrassSegment].DrawAlt];
        output.WriteLine($"blades compared {compared}, near-threshold skipped {skipped}; drawn main {main}, alt {alt}, ambiguous {reference.Ambiguous.Count}");
        Assert.True(compared > 100000, $"{compared} blades compared");
        Assert.True(main > 1000 && alt > 0, $"main {main}, alt {alt}");
        // A grass cell near a threshold makes all its blades (one chunk, ~4000) ambiguous, as for the static cells.
        Assert.True(reference.Ambiguous.Count < compared / 20, $"{reference.Ambiguous.Count} ambiguous");
    }

    /// <summary>
    /// Meadow runtime path with the camera crossing chunk borders (ring regeneration) and the scripted mover moving the
    /// displacement window: managed bytes per frame after warm-up (GC.GetAllocatedBytesForCurrentThread, 120 frames).
    /// </summary>
    [Fact]
    public void MeadowFramesAllocateNoManagedMemory()
    {
        var scene = GrassTests.LoadMeadow();
        var settings = new RenderSettings();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        var start = camera.Position;
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        const int frames = 120;
        var regenerated = 0;
        var perFrame = ManagedAllocation.PerFrame(frames, i =>
        {
            camera = camera with { Position = start + new Vector3(i * 0.4f, 0f, -i * 0.3f) };
            renderer.Render(target, camera, settings, null);
            regenerated += renderer.GpuDriven.Grass!.JobCount;
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames, {regenerated} chunk(s) regenerated");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.True(regenerated > 0, "the camera crossed chunk borders");
        Assert.Equal(0.0, perFrame);
    }

    /// <summary>
    /// A mover standing in the grass presses it by the time that passed, not by frames: after 3/60 s the displacement
    /// window is the same at 240 frames a second as at 60 (within what the half floats lose over the frames).
    /// </summary>
    [Fact]
    public void AFastDisplayPressesTheGrassAtTheSameSpeed()
    {
        var fast = PressedWindow(12, 1.0 / 240.0);
        var reference = PressedWindow(3, null);
        var push = new RenderSettings().GpuDriven.Grass.Push;
        var halfway = 0;
        var worst = 0f;
        for (var i = 0; i < reference.Length; i += 4)
        {
            var pushed = new Vector2(reference[i], reference[i + 1]).Length();
            if (pushed > 0.05f * push && pushed < 0.9f * push)
                halfway++;
            for (var c = 0; c < 4; c++)
                worst = MathF.Max(worst, MathF.Abs(fast[i + c] - reference[i + c]));
        }
        output.WriteLine($"{halfway} texels pushed part of the way, largest difference {worst:G3}");
        Assert.True(halfway > 4, $"{halfway} texels still on their way: the comparison needs some");
        Assert.True(worst < 0.01f * push, $"largest difference {worst}");
    }

    // The displacement window (64 x 64 texels of push x, push z, flatten, 0) after some frames with a mover standing still.
    private static float[] PressedWindow(int frames, double? elapsedSeconds)
    {
        var scene = GrassTests.LoadMeadow();
        var settings = new RenderSettings();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.DefaultCamera();
        renderer.GpuDriven.Movers.Set([new Vector4(3.1f, 0f, 2.7f, 1f)]);
        renderer.FrameSeconds = elapsedSeconds;
        for (var i = 0; i < frames; i++)
            renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        var grass = renderer.GpuDriven.Grass!;
        Assert.True(grass.InteractionActive);
        const int size = GrassSystem.WindowTexels;
        const int bytes = size * size * 8;
        var buffer = gpu.CreateBuffer("test.window", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            var source = new WGPUTexelCopyTextureInfo { texture = grass.Window(grass.WindowIndex).Texture, aspect = WGPUTextureAspect.All };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = size * 8, rowsPerImage = size } };
            var extent = new WGPUExtent3D { width = size, height = size, depthOrArrayLayers = 1 };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, bytes, out var message), message);
            var halves = new ReadOnlySpan<Half>(WGPU.BufferGetConstMappedRange(buffer, 0, bytes), size * size * 4);
            var values = new float[halves.Length];
            for (var i = 0; i < values.Length; i++)
                values[i] = (float)halves[i];
            WGPU.BufferUnmap(buffer);
            return values;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }

    private static T[] ReadBuffer<T>(GpuDevice gpu, WGPUBufferImpl* source, int count) where T : unmanaged
    {
        var bytes = (ulong)(count * sizeof(T));
        var buffer = gpu.CreateBuffer("test.read", Math.Max(bytes, 4), WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, source, 0, buffer, 0, bytes);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, (nuint)bytes, out var message), message);
            var data = new ReadOnlySpan<T>(WGPU.BufferGetConstMappedRange(buffer, 0, (nuint)bytes), count).ToArray();
            WGPU.BufferUnmap(buffer);
            return data;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }
}
