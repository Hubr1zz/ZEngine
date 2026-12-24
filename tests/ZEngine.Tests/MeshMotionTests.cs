using System.Numerics;
using System.Runtime.InteropServices;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary><see cref="MeshMotionMath"/> and <see cref="GpuMeshMotion"/> (the mirror of geometry.wgsl's motion vectors) against System.Numerics.</summary>
public sealed class MeshMotionMathTests
{
    [Fact]
    public void MotionIsTheScreenPathOfThePointBetweenTheTwoFrames()
    {
        var random = new Random(31);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.05f, 1000f);
        for (var k = 0; k < 500; k++)
        {
            var before = RandomWorld(random);
            var now = RandomWorld(random);
            var viewBefore = Matrix4x4.CreateLookAt(new Vector3(random.NextSingle(), 2f, 12f + random.NextSingle()), Vector3.Zero, Vector3.UnitY) * projection;
            var viewNow = Matrix4x4.CreateLookAt(new Vector3(random.NextSingle(), 2f, 12f + random.NextSingle()), Vector3.Zero, Vector3.UnitY) * projection;
            var point = new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f);
            var motion = MeshMotionMath.Motion(GpuMeshMotion.From(now), GpuMeshMotion.From(before), viewNow, viewBefore, point);
            var expected = Screen(Vector3.Transform(point, now), viewNow) - Screen(Vector3.Transform(point, before), viewBefore);
            Assert.True(Vector2.Distance(expected, motion) < 1e-5f, $"expected {expected}, got {motion}");
            // The same transform in both frames and a still camera: nothing moves, exactly.
            Assert.Equal(Vector2.Zero, MeshMotionMath.Motion(GpuMeshMotion.From(now), GpuMeshMotion.From(now), viewNow, viewNow, point));
            // The rows are those of the instance record.
            var instance = GpuMeshInstance.From(now, Vector4.One, 0);
            Assert.Equal((instance.Row0, instance.Row1, instance.Row2), (GpuMeshMotion.From(now).Row0, GpuMeshMotion.From(now).Row1, GpuMeshMotion.From(now).Row2));
            Assert.Equal(instance.Point(point), GpuMeshMotion.From(now).Point(point));
        }
    }

    [Fact]
    public void APointBehindThePreviousCameraHasNoHistory()
    {
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.05f, 1000f);
        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 5f), Vector3.Zero, Vector3.UnitY) * projection;
        var before = GpuMeshMotion.From(Matrix4x4.CreateTranslation(0f, 0f, 9f));
        var now = GpuMeshMotion.From(Matrix4x4.Identity);
        Assert.Equal(MeshMotionMath.NoHistory, MeshMotionMath.Motion(now, before, view, view, Vector3.Zero));
    }

    [Fact]
    public void FlagsNameTheMotionEntryAndLeaveTheCullBitsAlone()
    {
        Assert.Equal(-1, MeshMotionMath.DynamicIndex(MeshCullMath.Live | MeshCullMath.Casts));
        foreach (var index in (ReadOnlySpan<int>)[0, 1, 77, 65535, MeshMotionMath.MaxDynamic - 1])
        {
            var flags = MeshCullMath.Live | MeshCullMath.Casts | MeshMotionMath.Flags(index);
            Assert.Equal(index, MeshMotionMath.DynamicIndex(flags));
            Assert.Equal(MeshCullMath.Live | MeshCullMath.Casts, flags & 3u);
        }
    }

    [Fact]
    public void OnlyAZeroLinearPartCountsAsHidden()
    {
        Assert.True(MeshMotionMath.Hidden(GpuMeshMotion.From(Matrix4x4.CreateScale(0f))));
        Assert.True(MeshMotionMath.Hidden(GpuMeshMotion.From(Matrix4x4.CreateScale(0f) * Matrix4x4.CreateTranslation(3f, 4f, 5f))));
        Assert.False(MeshMotionMath.Hidden(GpuMeshMotion.From(Matrix4x4.CreateScale(0.02f))));
        Assert.False(MeshMotionMath.Hidden(GpuMeshMotion.From(Matrix4x4.CreateScale(1f, 1f, 0f))));
    }

    private static Matrix4x4 RandomWorld(Random random)
    {
        var scale = new Vector3(0.3f + random.NextSingle() * 2f, 0.3f + random.NextSingle() * 2f, 0.3f + random.NextSingle() * 2f);
        var rotation = Matrix4x4.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() * 6f, random.NextSingle() * 6f);
        return Matrix4x4.CreateScale(scale) * rotation * Matrix4x4.CreateTranslation(random.NextSingle() * 4f - 2f, random.NextSingle() * 2f, random.NextSingle() * 4f - 2f);
    }

    private static Vector2 Screen(Vector3 world, Matrix4x4 viewProj)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        return new Vector2(clip.X / clip.W * 0.5f + 0.5f, 0.5f - clip.Y / clip.W * 0.5f);
    }
}

/// <summary>The bookkeeping of moving instances (<see cref="MeshMotionTable"/>), frame by frame.</summary>
public sealed class MeshMotionTableTests
{
    private static Matrix4x4 At(float x) => Matrix4x4.CreateTranslation(x, 0f, 0f);

    private static GpuMeshMotion Rows(float x) => GpuMeshMotion.From(At(x));

    [Fact]
    public void AnInstanceHasNoMotionInTheFrameItFirstMovesThenTrailsByOneFrame()
    {
        var table = new MeshMotionTable();
        table.Reset(10);
        Assert.False(table.Advance(out _, out _));
        Assert.Equal(-1, table.IndexOf(4));
        Assert.True(table.Move(4, 17, At(1f), false));
        Assert.Equal((0, 17u, 1), (table.IndexOf(4), table.SlotOf(0), table.Count));
        // Frame 1: first move, previous = current.
        Assert.True(table.Advance(out var first, out var count));
        Assert.Equal((0, 1), (first, count));
        Assert.Equal(Rows(1f), table.Previous[0]);
        // Frame 2: moved again, previous = what frame 1 drew.
        Assert.False(table.Move(4, 17, At(2f), false));
        Assert.False(table.Advance(out _, out _));
        Assert.Equal(Rows(1f), table.Previous[0]);
        // Frame 3: moved twice between frames; only the last counts, previous = frame 2.
        table.Move(4, 17, At(2.5f), false);
        table.Move(4, 17, At(3f), false);
        Assert.True(table.Advance(out _, out _));
        Assert.Equal(Rows(2f), table.Previous[0]);
        // Frame 4: not moved, previous catches up with current.
        Assert.True(table.Advance(out _, out _));
        Assert.Equal(Rows(3f), table.Previous[0]);
        // Frame 5 on: at rest, no work.
        Assert.False(table.Advance(out _, out _));
        // Set to where it already is: still at rest.
        table.Move(4, 17, At(3f), false);
        Assert.False(table.Advance(out _, out _));
        Assert.Equal(Rows(3f), table.Previous[0]);
    }

    [Fact]
    public void ATeleportOrAReturnFromHidingGivesNoMotion()
    {
        var table = new MeshMotionTable();
        table.Reset(3);
        table.Move(1, 5, At(1f), false);
        table.Advance(out _, out _);
        table.Move(1, 5, At(2f), false);
        table.Advance(out _, out _);
        table.Move(1, 5, At(50f), true);
        Assert.True(table.Advance(out _, out _));
        Assert.Equal(Rows(50f), table.Previous[0]);
        table.Move(1, 5, At(51f), false);
        table.Advance(out _, out _);
        Assert.Equal(Rows(50f), table.Previous[0]);
        // Hidden (scale 0) for a frame, then back somewhere else: the hidden frame is no previous position.
        table.Move(1, 5, Matrix4x4.CreateScale(0f), false);
        table.Advance(out _, out _);
        table.Move(1, 5, At(7f), false);
        table.Advance(out _, out _);
        Assert.Equal(Rows(7f), table.Previous[0]);
        table.Move(1, 5, At(8f), false);
        table.Advance(out _, out _);
        Assert.Equal(Rows(7f), table.Previous[0]);
    }

    [Fact]
    public void TheUploadRangeCoversWhatChangedAndTheTableGrows()
    {
        var table = new MeshMotionTable();
        table.Reset(1000);
        for (var i = 0; i < 300; i++)
            Assert.True(table.Move(i, (uint)(i + 100), At(i), false));
        Assert.True(table.Capacity >= 300);
        Assert.True(table.Advance(out var first, out var count));
        Assert.Equal((0, 300), (first, count));
        Assert.False(table.Advance(out _, out _));
        table.Move(40, 140, At(-1f), false);
        table.Move(90, 190, At(-2f), false);
        // Their previous transforms are already right (they rested), so this frame uploads nothing...
        Assert.False(table.Advance(out _, out _));
        Assert.Equal((Rows(40f), Rows(90f)), (table.Previous[40], table.Previous[90]));
        // ...and the next one brings exactly those two up to date.
        Assert.True(table.Advance(out first, out count));
        Assert.Equal((40, 51), (first, count));
        Assert.Equal((Rows(-1f), Rows(-2f), Rows(41f)), (table.Previous[40], table.Previous[90], table.Previous[41]));
        for (var i = 0; i < 300; i++)
            Assert.Equal((i, (uint)(i + 100)), (table.IndexOf(i), table.SlotOf(i)));
        table.Reset(5);
        Assert.Equal(0, table.Count);
        Assert.Equal(-1, table.IndexOf(4));
        Assert.False(table.Advance(out _, out _));
    }
}

/// <summary>gbuffer.motion of moving mesh instances on a real device, against <see cref="MeshMotionMath"/>.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class MeshMotionGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;
    private const int Mover = 0;
    private const int Still = 1;
    private const int Rester = 2;
    private const int Wall = 3;

    private static readonly Vector3 BoxMin = new(-0.5f, -0.4f, -0.6f);
    private static readonly Vector3 BoxMax = new(0.5f, 0.4f, 0.6f);
    // Wider than the view at its hiding place: the coarse pyramid texels the cull samples must be all wall.
    private static readonly Vector3 WallMin = new(-6f, -4f, -0.1f);
    private static readonly Vector3 WallMax = new(6f, 4f, 0.1f);
    private static readonly Matrix4x4 Away = Matrix4x4.CreateTranslation(0f, -60f, 0f);

    /// <summary>Three boxes in a row in front of the camera and a wall parked out of sight; no ground, so a pixel shows a box or nothing.</summary>
    private static Scene Boxes()
    {
        var scene = new Scene("mesh_motion_test");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("box", BoxMin, BoxMax));
        scene.Meshes.Add(BuiltinScenes.Box("wall", WallMin, WallMax));
        scene.Instances.Add(new MeshInstance(0, MoverAt(0), Vector4.One, material));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-2.6f, 0.2f, 0f), Vector4.One, material));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.CreateTranslation(2.6f, -1.2f, 0f), Vector4.One, material));
        scene.Instances.Add(new MeshInstance(1, Away, Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, -0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(0f, 0.3f, 6f), 0f, 0f);
        return scene;
    }

    /// <summary>The mover's path: it slides and turns a little every frame.</summary>
    private static Matrix4x4 MoverAt(int step) => Matrix4x4.CreateScale(1f, 1.2f, 0.8f) * Matrix4x4.CreateRotationX(0.07f * step) * Matrix4x4.CreateRotationY(0.3f + 0.12f * step) * Matrix4x4.CreateTranslation(-0.6f + 0.15f * step, 0.1f + 0.05f * step, 0f);

    private static RenderSettings Settings(bool taa) => new() { TaaEnabled = taa, WindStrength = 0f, BloomEnabled = false, FogEnabled = false, ProbeEnabled = false };

    private static Matrix4x4 ViewProj(CameraPose camera, RenderSettings settings) => FlyCamera.View(camera) * Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * MathUtil.DegToRad, Width / (float)Height, Renderer.NearPlane, 1000f);

    /// <summary>What one frame drew: every instance's transform now and one frame ago, and the two unjittered view-projections.</summary>
    private sealed record Frame(Matrix4x4[] Now, Matrix4x4[] Before, Matrix4x4 ViewProj, Matrix4x4 PrevViewProj);

    private static Vector2[] ReadMotion(GpuDevice gpu, Renderer renderer)
    {
        var texture = renderer.Graph.Texture("gbuffer.motion");
        var row = (uint)((Width * 4 + 255) / 256 * 256);
        var bytes = (ulong)(row * Height);
        var buffer = gpu.CreateBuffer("test.motion", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            var source = new WGPUTexelCopyTextureInfo { texture = texture.Texture, aspect = WGPUTextureAspect.All };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = row, rowsPerImage = Height } };
            var extent = new WGPUExtent3D { width = Width, height = Height, depthOrArrayLayers = 1 };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, (nuint)bytes, out var message), message);
            var raw = new ReadOnlySpan<byte>(WGPU.BufferGetConstMappedRange(buffer, 0, (nuint)bytes), (int)bytes);
            var result = new Vector2[Width * Height];
            for (var y = 0; y < Height; y++)
            {
                var halves = MemoryMarshal.Cast<byte, Half>(raw.Slice((int)(y * row), Width * 4));
                for (var x = 0; x < Width; x++)
                    result[y * Width + x] = new Vector2((float)halves[x * 2], (float)halves[x * 2 + 1]);
            }
            WGPU.BufferUnmap(buffer);
            return result;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }

    /// <summary>Nearest box the ray of a pixel centre hits (instance index, model-space point), or -1.</summary>
    private static (int Instance, Vector3 Point) Hit(Scene scene, Matrix4x4[] worlds, Matrix4x4 inverseRaster, int x, int y)
    {
        var ndc = new Vector2((x + 0.5f) / Width * 2f - 1f, 1f - (y + 0.5f) / Height * 2f);
        var near = Vector4.Transform(new Vector4(ndc, 0f, 1f), inverseRaster);
        var far = Vector4.Transform(new Vector4(ndc, 0.9f, 1f), inverseRaster);
        var origin = new Vector3(near.X, near.Y, near.Z) / near.W;
        var direction = new Vector3(far.X, far.Y, far.Z) / far.W - origin;
        var best = (Instance: -1, Point: Vector3.Zero);
        var bestT = float.MaxValue;
        for (var i = 0; i < worlds.Length; i++)
        {
            if (!Matrix4x4.Invert(worlds[i], out var inverse))
                continue;
            var mesh = scene.Meshes[scene.Instances[i].MeshIndex];
            var o = Vector3.Transform(origin, inverse);
            var d = Vector3.TransformNormal(direction, inverse);
            var t0 = (mesh.BoundsMin - o) / d;
            var t1 = (mesh.BoundsMax - o) / d;
            var enter = Vector3.Min(t0, t1);
            var exit = Vector3.Max(t0, t1);
            var tEnter = MathF.Max(MathF.Max(enter.X, enter.Y), enter.Z);
            var tExit = MathF.Min(MathF.Min(exit.X, exit.Y), exit.Z);
            if (!(tEnter < tExit) || tEnter <= 0f || tEnter >= bestT)
                continue;
            bestT = tEnter;
            best = (i, o + d * tEnter);
        }
        return best;
    }

    /// <summary>
    /// Compares gbuffer.motion with the CPU mirror at every pixel whose own ray and whose four neighbours' rays hit the
    /// same instance (interior pixels: no edge coverage questions). Returns the pixels checked per instance.
    /// </summary>
    private int[] Check(GpuDevice gpu, Renderer renderer, Scene scene, Frame frame, string what)
    {
        var motion = ReadMotion(gpu, renderer);
        Assert.True(Matrix4x4.Invert(renderer.Meshes.CurrentCull.ViewProj, out var inverseRaster));
        var hits = new (int Instance, Vector3 Point)[Width * Height];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
                hits[y * Width + x] = Hit(scene, frame.Now, inverseRaster, x, y);
        }
        var counts = new int[frame.Now.Length];
        var worst = 0f;
        for (var y = 1; y < Height - 1; y++)
        {
            for (var x = 1; x < Width - 1; x++)
            {
                var hit = hits[y * Width + x];
                if (hit.Instance < 0 || hits[y * Width + x - 1].Instance != hit.Instance || hits[y * Width + x + 1].Instance != hit.Instance || hits[(y - 1) * Width + x].Instance != hit.Instance || hits[(y + 1) * Width + x].Instance != hit.Instance)
                    continue;
                var expected = MeshMotionMath.Motion(GpuMeshMotion.From(frame.Now[hit.Instance]), GpuMeshMotion.From(frame.Before[hit.Instance]), frame.ViewProj, frame.PrevViewProj, hit.Point);
                var actual = motion[y * Width + x];
                var error = Vector2.Distance(expected, actual);
                // RG16Float keeps 11 bits of the value; the rest is float rounding of the interpolation.
                var tolerance = 1e-4f + 1e-3f * expected.Length();
                Assert.True(error <= tolerance, $"{what}: pixel ({x}, {y}) of instance {hit.Instance}: expected {expected}, got {actual}");
                worst = MathF.Max(worst, error);
                counts[hit.Instance]++;
            }
        }
        output.WriteLine($"{what}: checked {string.Join(" / ", counts)} pixels, worst error {worst * Width:F4} px");
        return counts;
    }

    private static float Largest(GpuDevice gpu, Renderer renderer, Scene scene, Matrix4x4[] worlds, int instance)
    {
        var motion = ReadMotion(gpu, renderer);
        Assert.True(Matrix4x4.Invert(renderer.Meshes.CurrentCull.ViewProj, out var inverseRaster));
        var largest = -1f;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (Hit(scene, worlds, inverseRaster, x, y).Instance == instance && motion[y * Width + x].X < 3f)
                    largest = MathF.Max(largest, motion[y * Width + x].Length());
            }
        }
        return largest;
    }

    private static Matrix4x4[] Worlds(Scene scene) => [.. scene.Instances.Select(instance => instance.World)];

    [Fact]
    public void AMovingBoxWritesItsOwnMotionAndNoneWhenItAppearsOrRests()
    {
        var scene = Boxes();
        var settings = Settings(false);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var camera = scene.Camera!.Value;
        var viewProj = ViewProj(camera, settings);

        // With TAA off the previous view-projection is the current one: only the instances' own motion shows.
        Frame Render(Matrix4x4[] before)
        {
            renderer.Render(target, camera, settings, null);
            return new Frame(Worlds(scene), before, viewProj, viewProj);
        }

        // As loaded: nothing is dynamic, nothing moves.
        var frame = Render(Worlds(scene));
        Assert.Equal(0, renderer.Meshes.DynamicCount);
        var counts = Check(gpu, renderer, scene, frame, "as loaded");
        Assert.True(counts[Mover] > 300 && counts[Still] > 300 && counts[Rester] > 300, "the three boxes are in view");
        Assert.Equal(0f, Largest(gpu, renderer, scene, frame.Now, Mover));

        // First move: the instances become dynamic, and the frame they appear in has no motion of their own.
        renderer.SetInstanceTransform(Mover, MoverAt(1));
        renderer.SetInstanceTransform(Rester, Matrix4x4.CreateRotationZ(0.4f) * Matrix4x4.CreateTranslation(2.4f, 0.3f, 0f));
        frame = Render(Worlds(scene));
        Assert.Equal(2, renderer.Meshes.DynamicCount);
        Assert.Equal((0, -1, 1), (renderer.Meshes.DynamicIndexOf(Mover), renderer.Meshes.DynamicIndexOf(Still), renderer.Meshes.DynamicIndexOf(Rester)));
        Check(gpu, renderer, scene, frame, "first move");
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Mover), 0f, 1e-6f);
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Rester), 0f, 1e-6f);

        // Sliding and turning: motion from the previous frame's transform.
        for (var step = 2; step <= 6; step++)
        {
            var before = Worlds(scene);
            renderer.SetInstanceTransform(Mover, MoverAt(step));
            frame = Render(before);
            counts = Check(gpu, renderer, scene, frame, $"step {step}");
            Assert.True(counts[Mover] > 300, "the mover is in view");
            Assert.True(Largest(gpu, renderer, scene, frame.Now, Mover) * Width > 4f, "the mover's motion is several pixels");
            Assert.Equal(0f, Largest(gpu, renderer, scene, frame.Now, Still));
            Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Rester), 0f, 1e-6f);
        }

        // At rest (not set, then set to the same place): a dynamic instance without motion.
        frame = Render(Worlds(scene));
        Check(gpu, renderer, scene, frame, "rest");
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Mover), 0f, 1e-6f);
        renderer.SetInstanceTransform(Mover, MoverAt(6));
        frame = Render(Worlds(scene));
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Mover), 0f, 1e-6f);

        // Teleport: no motion in that frame, ordinary motion from there on.
        renderer.TeleportInstance(Mover, MoverAt(0));
        frame = Render(Worlds(scene));
        Check(gpu, renderer, scene, frame, "teleport");
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Mover), 0f, 1e-6f);
        var jumped = Worlds(scene);
        renderer.SetInstanceTransform(Mover, MoverAt(1));
        frame = Render(jumped);
        Check(gpu, renderer, scene, frame, "after the teleport");
        Assert.True(Largest(gpu, renderer, scene, frame.Now, Mover) * Width > 4f);

        // Hidden by scale 0 (as the testbed hides bones), then back elsewhere: no vector from the origin.
        renderer.SetInstanceTransform(Mover, Matrix4x4.CreateScale(0f));
        Render(Worlds(scene));
        renderer.SetInstanceTransform(Mover, MoverAt(4));
        frame = Render(Worlds(scene));
        counts = Check(gpu, renderer, scene, frame, "back from hiding");
        Assert.True(counts[Mover] > 300);
        Assert.InRange(Largest(gpu, renderer, scene, frame.Now, Mover), 0f, 1e-6f);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void CameraAndInstanceMotionAddUpUnderTaa()
    {
        var scene = Boxes();
        var settings = Settings(true);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var start = scene.Camera!.Value;
        var camera = start;
        renderer.SetInstanceTransform(Mover, MoverAt(0));
        renderer.Render(target, camera, settings, null);
        for (var step = 1; step <= 6; step++)
        {
            var before = Worlds(scene);
            var previousCamera = camera;
            camera = start with { Position = start.Position + new Vector3(0.05f * step, 0.02f * step, -0.04f * step), Yaw = start.Yaw + 0.01f * step, Pitch = start.Pitch - 0.005f * step };
            renderer.SetInstanceTransform(Mover, MoverAt(step));
            renderer.Render(target, camera, settings, null);
            Assert.True(renderer.Taa.Active);
            // The raster is jittered (Check takes its matrix from the cull uniforms); motion uses the unjittered pair.
            var frame = new Frame(Worlds(scene), before, ViewProj(camera, settings), ViewProj(previousCamera, settings));
            var counts = Check(gpu, renderer, scene, frame, $"step {step}");
            Assert.True(counts[Mover] > 300 && counts[Still] > 300, "mover and still box are in view");
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>
    /// The second occlusion phase draws with the same shader: a wall hides the mover for a frame, then steps aside.
    /// The mover was culled by the previous frame's pyramid, so GeometryLate draws it, with its motion.
    /// </summary>
    [Fact]
    public void TheSecondOcclusionPhaseWritesTheSameMotion()
    {
        var scene = Boxes();
        var settings = Settings(false);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        renderer.Meshes.CollectStats = true;
        var camera = scene.Camera!.Value;
        var viewProj = ViewProj(camera, settings);
        var hiding = Matrix4x4.CreateTranslation(0f, 0.3f, 2.5f);
        renderer.SetInstanceTransform(Mover, MoverAt(3));
        renderer.TeleportInstance(Wall, hiding);
        for (var i = 0; i < 3; i++)
            renderer.Render(target, camera, settings, null);
        Assert.Equal(-1f, Largest(gpu, renderer, scene, Worlds(scene), Mover));
        var before = Worlds(scene);
        renderer.SetInstanceTransform(Mover, MoverAt(4));
        renderer.TeleportInstance(Wall, Away);
        renderer.Render(target, camera, settings, null);
        Assert.True(renderer.Meshes.LateActive);
        // All three boxes were behind the wall in the previous frame's pyramid.
        Assert.Equal(3, renderer.Meshes.LateDrawn);
        var counts = Check(gpu, renderer, scene, new Frame(Worlds(scene), before, viewProj, viewProj), "recovered by the second phase");
        Assert.True(counts[Mover] > 300, "the mover is back in view");
        Assert.True(Largest(gpu, renderer, scene, Worlds(scene), Mover) * Width > 4f);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void FramesWithMovingInstancesAllocateNoManagedMemory()
    {
        var scene = new Scene("mesh_motion_alloc_test");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("box", BoxMin, BoxMax));
        const int boxes = 400;
        for (var i = 0; i < boxes; i++)
            scene.Instances.Add(new MeshInstance(0, Matrix4x4.CreateTranslation(i % 20 - 10f, 0f, -(i / 20)), Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, -0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        var camera = new CameraPose(new Vector3(0f, 3f, 8f), 0f, -0.3f);
        var settings = new RenderSettings();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var tick = 0;
        void Step()
        {
            tick++;
            // Half of them move every frame, the rest every fourth frame.
            for (var i = 0; i < boxes; i++)
            {
                if (i % 2 == 0 || tick % 4 == 0)
                    renderer.SetInstanceTransform(i, Matrix4x4.CreateRotationY(0.05f * tick) * Matrix4x4.CreateTranslation(i % 20 - 10f, 0.3f * MathF.Sin(0.2f * tick + i), -(i / 20)));
            }
            renderer.Render(target, camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        }
        for (var i = 0; i < 8; i++)
            Step();
        Assert.Equal(boxes, renderer.Meshes.DynamicCount);
        const int frames = 120;
        var perFrame = ManagedAllocation.PerFrame(frames, _ => Step());
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame over {frames} frames, {boxes} moving instances");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
    }
}
