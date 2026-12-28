using System.Diagnostics;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Streaming;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>The probes of a streamed world (docs/预研规划.md D22 "流式世界的探针") without a device: bakes per region, blocks, the cache and what makes a bake old.</summary>
public sealed class WorldProbeTests : IDisposable
{
    private readonly RainWorldFolder _folder = new();
    private readonly LoadQueue _bakes = new(1);

    public void Dispose()
    {
        _bakes.Dispose();
        _folder.Dispose();
    }

    internal static RenderSettings Settings(int rays = 64) => new() { ProbeEnabled = true, ProbeSpacing = 1f, ProbeMaxSpacing = 4f, ProbeRays = rays, ProbeBounces = 2, ProbeSkyRadiance = 10f, ClearColor = Vector3.One };

    internal static string Lamp(string name, Vector3 position, float intensity) => FormattableString.Invariant($"""
        entity.{name}.light.bounce_row = none
        entity.{name}.light.color = 1 1 1
        entity.{name}.light.inner_cone = 0
        entity.{name}.light.intensity = {intensity}
        entity.{name}.light.outer_cone = 45
        entity.{name}.light.range = 40
        entity.{name}.light.tint = 0
        entity.{name}.light.type = point
        entity.{name}.light.vol_intensity = 1
        entity.{name}.light.vol_range = 0
        entity.{name}.transform.position = {position.X} {position.Y} {position.Z}
        entity.{name}.transform.rotation = 0 0 0
        entity.{name}.transform.scale = 1 1 1

        """);

    /// <summary>A room of 12 x 4 x 8 m from x on, open towards the next ones at its ends, with a lamp of its own.</summary>
    internal static (string Name, string Text) Room(string name, float x, float intensity, bool hasStart, bool hasEnd)
    {
        var middle = new Vector3(x + 6f, 2f, 0f);
        var text = RainWorldFolder.Region(name, middle, new Vector3(12f, 4f, 8f));
        text += RainWorldFolder.Box($"{name}_floor", middle + new Vector3(0f, -1.9f, 0f), new Vector3(12f, 0.2f, 8f));
        text += RainWorldFolder.Box($"{name}_roof", middle + new Vector3(0f, 1.9f, 0f), new Vector3(12f, 0.2f, 8f));
        text += RainWorldFolder.Box($"{name}_north", middle + new Vector3(0f, 0f, -3.9f), new Vector3(12f, 4f, 0.2f));
        text += RainWorldFolder.Box($"{name}_south", middle + new Vector3(0f, 0f, 3.9f), new Vector3(12f, 4f, 0.2f));
        // A wall at each end with a door 3 m wide.
        foreach (var (end, at) in (ReadOnlySpan<(string, float)>)[("start", x + 0.1f), ("end", x + 11.9f)])
        {
            var isOpen = end == "start" ? hasStart : hasEnd;
            text += RainWorldFolder.Box($"{name}_{end}_a", new Vector3(at, 2f, -2.75f), new Vector3(0.2f, 4f, 2.5f));
            text += RainWorldFolder.Box($"{name}_{end}_b", new Vector3(at, 2f, 2.75f), new Vector3(0.2f, 4f, 2.5f));
            if (!isOpen)
                text += RainWorldFolder.Box($"{name}_{end}_c", new Vector3(at, 2f, 0f), new Vector3(0.2f, 4f, 3f));
        }
        return (name, text + Lamp($"{name}_lamp", middle + new Vector3(0f, 1f, 0f), intensity));
    }

    /// <summary>Three rooms in a row, joined by doors; the first and the last are 12 m apart, so all belong to every bake. A fourth farther on belongs to none of the first.</summary>
    internal static (string Name, string Text)[] Rooms(float lastLamp = 20f) =>
    [
        Room("a", 0f, 50f, false, true),
        Room("b", 12f, 0f, true, true),
        Room("c", 24f, 80f, true, true),
        Room("d", 36f, lastLamp, true, false),
    ];

    internal static string Passages => Door("a", "b", 12f) + Door("b", "c", 24f) + Door("c", "d", 36f);

    private static string Door(string from, string to, float x) => FormattableString.Invariant($"""
        passage.{from}_{to}.from = entity.{from}
        passage.{from}_{to}.to = entity.{to}
        passage.{from}_{to}.position = {x} 2 0
        passage.{from}_{to}.size = 0.6 4 3

        """);

    private WorldProbes Open(RenderSettings settings, string passages, params (string Name, string Text)[] regions)
    {
        var content = _folder.Open(null, new StringWriter(), null, passages, regions);
        var materials = content.Regions.SelectMany(region => region.Index.Materials).ToArray();
        var first = new int[content.Regions.Count];
        for (var i = 1; i < first.Length; i++)
            first[i] = first[i - 1] + content.Regions[i - 1].Index.Materials.Count;
        return new WorldProbes(content, materials, first, Palette.Default, settings, _bakes, new StringWriter());
    }

    private static int[] ReadyAfterCheck(WorldProbes probes)
    {
        // Nothing starts within the quiet time.
        probes.Window.Follow(Vector3.Zero);
        probes.Update(Vector3.Zero, false);
        return [.. Enumerable.Range(0, probes.States.Count).Where(i => probes.States[i] == ProbeState.Ready)];
    }

    /// <summary>A glow keeps what it is in the files of the cells: without a shadow, and nothing to the probes.</summary>
    [Fact]
    public void AGlowComesBackFromTheCells()
    {
        var (name, text) = Room("a", 0f, 50f, false, false);
        var content = _folder.Open(null, new StringWriter(), null, "", (name, text + "entity.a_lamp.light.scatter_intensity = 5\n"));
        Light[] lights = [.. content.Parts.SelectMany(part => content.LoadPart(part).Lights)];
        Assert.Equal([(50f, false), (5f, true)], lights.Select(light => (light.Intensity, light.IsGlow)).Order().Reverse());
    }

    [Fact]
    public void ABakeTakesTheWholeRegionsWithinReach()
    {
        var probes = Open(Settings(), Passages, Rooms());
        Assert.Equal([0, 1, 2], probes.Members(0));
        Assert.Equal([0, 1, 2, 3], probes.Members(1));
        Assert.Equal([1, 2, 3], probes.Members(3));
    }

    /// <summary>Region by region the probes come out as from one bake of the whole world, up to what the room out of reach reflects.</summary>
    [Fact]
    public void RegionsAgreeWithOneBakeOfTheWholeWorld()
    {
        var probes = Open(Settings(256), Passages, Rooms(0f));
        for (var region = 0; region < 4; region++)
        {
            var (own, first, last) = probes.Bake(region, probes.Members(region), WorldProbes.Reach, default);
            var (whole, wholeFirst, wholeLast) = probes.Bake(region, [0, 1, 2, 3], 1000f, default);
            Assert.Equal(last.Length, wholeLast.Length);
            var errors = new List<float>();
            var brightest = 0f;
            for (var i = 0; i < last.Length; i++)
            {
                Assert.Equal(whole.Position(wholeLast[i]), own.Position(last[i]));
                Assert.Equal(whole.IsValid(wholeLast[i]), own.IsValid(last[i]));
                var expected = ProbeVolume.MeanRadiance(whole.ShOpen.AsSpan(wholeLast[i] * ProbeVolume.Coefficients));
                var actual = ProbeVolume.MeanRadiance(own.ShOpen.AsSpan(last[i] * ProbeVolume.Coefficients));
                brightest = MathF.Max(brightest, expected);
                errors.Add(MathF.Abs(expected - actual));
            }
            errors.Sort();
            Assert.True(errors[^1] < 0.02f * brightest, $"region {region}: off by {errors[^1]}, brightest {brightest}");
        }
    }

    /// <summary>A door to a room that is left out lets in as little sky as a wall there; without the box in it the sky would shine in.</summary>
    [Fact]
    public void DoorsToRegionsOutOfReachLetNoSkyIn()
    {
        var rooms = Rooms();
        rooms[2] = Room("c", 24f, 80f, true, false);
        var walled = SkyIn(Open(Settings(256), "", rooms));
        var closed = SkyIn(Open(Settings(256), Passages, Rooms()));
        var open = SkyIn(Open(Settings(256), "", Rooms()));
        Assert.True(MathF.Abs(closed - walled) < 0.1f * (open - walled), $"walled {walled}, closed {closed}, open {open}");

        // On the line of the doors, where it would shine in the farthest.
        static float SkyIn(WorldProbes probes)
        {
            var (volume, _, last) = probes.Bake(0, probes.Members(0), WorldProbes.Reach, default);
            return last.Where(probe => volume.IsValid(probe) && volume.Position(probe) is { X: > 6f and < 12f, Y: 2f, Z: 0f }).Sum(probe => ProbeVolume.MeanRadiance(volume.Sky.AsSpan(probe * ProbeVolume.Coefficients)));
        }
    }

    /// <summary>A tile of the window has the values of the bake, interpolated ones included, and each probe from the region it stands in.</summary>
    [Fact]
    public void TilesHoldTheBakedProbes()
    {
        var settings = Settings();
        settings.MainCookie = true;
        var sun = RainWorldFolder.Region("yard", new Vector3(0f, 10f, 0f), new Vector3(70f, 20f, 50f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(70f, 0.2f, 50f)) + RainWorldFolder.Box("wall", new Vector3(3f, 2f, 0f), new Vector3(0.3f, 4f, 20f)) + Lamp("sun", new Vector3(0f, 9f, 0f), 3f).Replace("light.type = point", "light.type = directional", StringComparison.Ordinal);
        var probes = Open(settings, "", ("yard", sun), Room("shed", 100f, 40f, false, false));
        Assert.True(probes.Window.HasTwoStates);
        probes.BakeAll();
        var (volume, first, _) = probes.Bake(1, probes.Members(1), WorldProbes.Reach, default);
        var buffers = new ProbeBlocks.Buffers(true);
        var (checkedProbes, walls) = (0, 0);
        foreach (var tile in (ReadOnlySpan<(int X, int Y, int Z)>)[(0, 0, 0), (-1, 0, -1), (1, 1, 0), (-3, 0, 1)])
        {
            probes.Fill(tile, buffers);
            for (var i = 0; i < ProbeWindow.ProbesPerTile; i++)
            {
                var (x, y, z) = (tile.X * 16 + i % 16 - first.X, tile.Y * 16 + i / 16 % 16 - first.Y, tile.Z * 16 + i / 256 - first.Z);
                if (x < 4 || y < 4 || z < 4 || x >= volume.DimX - 4 || y >= volume.DimY - 4 || z >= volume.DimZ - 4)
                    continue;
                var probe = volume.Index(x, y, z);
                Assert.Equal(volume.IsValid(probe), buffers.Aux[i * 4 + 1] >= 128);
                Assert.InRange(buffers.Aux[i * 4] - volume.Aux[probe * 4], -1, 1);
                Assert.Equal(volume.Walls[probe], BitConverter.ToUInt32(buffers.Aux, (ProbeWindow.ProbesPerTile + i) * 4));
                walls += volume.Walls[probe] is > 0 and < (1u << 30) - 1 ? 1 : 0;
                Close(volume.ShOpen, 0);
                Close(volume.Sky, 1);
                Close(volume.ShClosed, 2);
                checkedProbes++;

                void Close(float[] sh, int layer)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        var actual = (float)BitConverter.ToHalf(buffers.Sh, ((layer * ProbeWindow.ProbesPerTile + i) * 4 + c) * 2);
                        Assert.True(MathF.Abs(sh[probe * 4 + c] - actual) <= 0.002f * (1f + MathF.Abs(actual)), $"tile {tile}, probe {i}, layer {layer}: {actual}, baked {sh[probe * 4 + c]}");
                    }
                }
            }
        }
        Assert.True(checkedProbes > 5000 && walls > 50, $"{checkedProbes}, {walls} of them beside a wall");
        probes.Fill((4, 0, 0), buffers);
        Assert.All(buffers.Aux, value => Assert.Equal(0, value));
        probes.Fill((6, 0, 0), buffers);
        Assert.Contains(buffers.Aux, value => value != 0);
    }

    /// <summary>An edit bakes the regions around it again and no others; what does not touch the light bakes nothing.</summary>
    [Fact]
    public void AnEditMakesOnlyTheRegionsAroundItOld()
    {
        var settings = Settings(16);
        Assert.Empty(ReadyAfterCheck(Open(settings, Passages, Rooms())));
        Open(settings, Passages, Rooms()).BakeAll();
        Assert.Equal([0, 1, 2, 3], ReadyAfterCheck(Open(settings, Passages, Rooms())));

        var edited = Open(settings, Passages, Rooms(30f));
        Assert.Equal([0], ReadyAfterCheck(edited));
        Assert.All(edited.States.Skip(1), state => Assert.Equal(ProbeState.Old, state));

        var rooms = Rooms();
        rooms[3].Text += "entity.d_mark.transform.position = 40 1 0\nentity.d_mark.transform.rotation = 0 0 0\nentity.d_mark.transform.scale = 1 1 1\n";
        Assert.Equal([0, 1, 2, 3], ReadyAfterCheck(Open(settings, Passages, rooms)));

        settings.ProbeRays = 32;
        Assert.Empty(ReadyAfterCheck(Open(settings, Passages, Rooms())));
        settings.ProbeSpacing = 2f;
        Assert.All(Checked(Open(settings, Passages, Rooms())).States, state => Assert.Equal(ProbeState.Missing, state));
    }

    private static WorldProbes Checked(WorldProbes probes)
    {
        ReadyAfterCheck(probes);
        return probes;
    }

    /// <summary>In the background the nearest region comes first, and stopping leaves the rest for later.</summary>
    [Fact]
    public void BackgroundBakesGoFromNearToFar()
    {
        var probes = Checked(Open(Settings(16), Passages, Rooms()));
        var camera = new Vector3(42f, 2f, 0f);
        var order = new List<int>();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (order.Count < 4 && DateTime.UtcNow < deadline)
        {
            probes.Update(camera, false);
            for (var i = 0; i < 4; i++)
            {
                if (probes.States[i] == ProbeState.Baking && !order.Contains(i))
                    order.Add(i);
            }
            Thread.Sleep(1);
        }
        Assert.Equal([3, 2, 1, 0], order);
        probes.Stop();
    }

    [Fact]
    public void ARegionTooLargeForABakeSaysSo()
    {
        var settings = Settings(16);
        settings.ProbeSpacing = 0.05f;
        settings.ProbeMaxSpacing = 0.2f;
        var probes = Open(settings, "", Room("hall", 0f, 10f, false, false));
        var error = Assert.Throws<InvalidOperationException>(probes.BakeAll);
        Assert.Contains("probe.spacing", error.Message, StringComparison.Ordinal);
    }
}

/// <summary>The probes of a streamed world in the picture.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed unsafe class WorldProbeGpuTests(ITestOutputHelper output) : IDisposable
{
    private const int Width = 320;
    private const int Height = 180;

    private readonly RainWorldFolder _folder = new();
    private readonly LoadQueue _queue = new();
    private readonly LoadQueue _bakes = new(1);

    public void Dispose()
    {
        _bakes.Dispose();
        _queue.Dispose();
        _folder.Dispose();
    }

    private WorldPresentation Present(RenderSettings settings, bool waitForAll, string passages, params (string Name, string Text)[] regions) => new(_folder.Open(null, new StringWriter(), null, passages, regions), Palette.Default, _queue, waitForAll, TextWriter.Null, true, settings.ProbeEnabled ? (_bakes, settings) : null);

    /// <summary>The same rooms as a scene and as a world look the same, near the origin and where the window has wrapped around.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(-1000f)]
    public void AWorldIsLitLikeAScene(float x)
    {
        var settings = WorldProbeTests.Settings(256);
        settings.BloomEnabled = false;
        (string Name, string Text)[] rooms = [WorldProbeTests.Room("a", x, 60f, false, true), WorldProbeTests.Room("b", x + 12f, 0f, true, true), WorldProbeTests.Room("c", x + 24f, 60f, true, false)];
        var alone = SceneLoader.Load(TestScenes.Compose(string.Concat(rooms.Select(room => room.Text))), TestRepo.Root, TextWriter.Null);
        foreach (var camera in (ReadOnlySpan<CameraPose>)[new(new Vector3(x + 14f, 2f, 2f), -90f * MathUtil.DegToRad, -0.1f), new(new Vector3(x + 22f, 2f, -2f), 90f * MathUtil.DegToRad, -0.1f)])
        {
            var expected = Draw(alone, settings, camera);
            var world = Draw(Present(settings, true, "", rooms).Scene, settings, camera);
            var dark = Draw(alone, new RenderSettings { ProbeEnabled = false, BloomEnabled = false }, camera);
            var (different, without) = (Different(expected, world), Different(expected, dark));
            output.WriteLine($"{camera.Position}: {different} pixels differ, {without} without probes");
            Assert.True(different < Width * Height / 200, $"{different} pixels differ");
            Assert.True(without > Width * Height / 10, $"the probes show in only {without} pixels");
        }

        static byte[] Draw(Scene scene, RenderSettings settings, CameraPose camera) => Headless.Render(scene, Width, Height, settings, camera, log: TextWriter.Null).Pixels;
    }

    /// <summary>A window with regions that are not baked yet goes on without their light, and shows the picture of a finished bake once it is there.</summary>
    [Fact]
    public void AWindowNeverWaitsForABake()
    {
        var settings = WorldProbeTests.Settings(64);
        settings.BloomEnabled = false;
        var camera = new CameraPose(new Vector3(14f, 2f, 2f), -90f * MathUtil.DegToRad, -0.1f);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var readback = new Readback(gpu, Width, Height);
        var presentation = Present(settings, false, WorldProbeTests.Passages, WorldProbeTests.Rooms());
        using var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null);
        renderer.Render(target, camera, settings, readback);
        Assert.All(presentation.Probes!.States, state => Assert.Equal(ProbeState.Missing, state));
        var first = (byte[])readback.Pixels.Clone();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var (baking, idle) = (new List<double>(), new List<double>());
        while ((presentation.Probes.States.Any(state => state != ProbeState.Ready) || !presentation.Probes.Window.IsComplete) && DateTime.UtcNow < deadline)
            Frame(presentation.Probes.States.Contains(ProbeState.Baking) ? baking : idle);
        for (var i = 0; i < 200; i++)
            Frame(idle);
        Report("while baking", baking);
        Report("otherwise", idle);
        renderer.Render(target, camera, settings, readback);
        var after = readback.Pixels;
        var expected = Headless.Render(Present(settings, true, WorldProbeTests.Passages, WorldProbeTests.Rooms()).Scene, Width, Height, settings, camera, log: TextWriter.Null).Pixels;
        Assert.True(Different(expected, first) > Width * Height / 10);
        Assert.True(Different(expected, after) < Width * Height / 200, $"{Different(expected, after)} pixels differ");

        void Frame(List<double> times)
        {
            var started = Stopwatch.GetTimestamp();
            renderer.Render(target, camera, settings, null);
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        }

        void Report(string name, List<double> times)
        {
            times.Sort();
            output.WriteLine($"{name}: {times.Count} frames, CPU median {times[times.Count / 2]:F2} ms, 99% {times[times.Count * 99 / 100]:F2} ms, longest {times[^1]:F2} ms");
        }
    }

    [Fact]
    public void MovingTheWindowAllocatesNoManagedMemory()
    {
        var settings = WorldProbeTests.Settings(16);
        var presentation = Present(settings, false, WorldProbeTests.Passages, WorldProbeTests.Rooms());
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null);
        presentation.Probes!.BakeAll();
        StreamedView.Unpin(presentation.Scene);
        var window = presentation.Probes.Window;
        var (frame, moves, first) = (0, 0, window.First);
        for (var i = 0; i < 240; i++)
            Frame();
        moves = 0;
        var perFrame = ManagedAllocation.PerFrame(240, _ => Frame());
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame, the window moved {moves} times");
        Assert.True(moves > 4, $"the window moved {moves} times");
        Assert.Equal(0.0, perFrame);

        // Back and forth along the rooms, all of which stay in view.
        void Frame()
        {
            var at = MathF.Abs(frame++ % 120 - 60f) / 60f * 44f;
            renderer.Render(target, new CameraPose(new Vector3(at + 2f, 2f, 0f), -90f * MathUtil.DegToRad, 0f), settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
            if (window.First != first)
                moves++;
            first = window.First;
        }
    }

    private static int Different(byte[] a, byte[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > 8 || Math.Abs(a[i + 1] - b[i + 1]) > 8 || Math.Abs(a[i + 2] - b[i + 2]) > 8)
                count++;
        }
        return count;
    }
}
