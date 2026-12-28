using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>Large things that move through a streamed world: the light around them against a bake of the world with the thing written there (docs/预研规划.md D22 "会动的大型物体").</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class StreamedObjectsTests(ITestOutputHelper output) : IDisposable
{
    private static readonly Vector3 Size = new(1.6f, 2.4f, 3f);
    private static readonly Vector3 Home = new(3f, 1.4f, 0f);
    private readonly StreamedView.World _world = new(output);

    public void Dispose() => _world.Dispose();

    /// <summary>The rooms with a crate in the first one.</summary>
    /// <param name="kind">Lines about the crate besides its box, e.g. that it is movable.</param>
    private static (string Name, string Text)[] Rooms(Vector3 at, float yaw, string kind, string row = "none")
    {
        var rooms = WorldProbeTests.Rooms();
        var crate = RainWorldFolder.Box("a_crate", at, Size).Replace("a_crate.transform.rotation = 0 0 0", FormattableString.Invariant($"a_crate.transform.rotation = 0 {yaw} 0"), StringComparison.Ordinal);
        rooms[0].Text = rooms[0].Text.Replace("bounce_row = none", $"bounce_row = {row}", StringComparison.Ordinal) + crate + kind;
        return rooms;
    }

    private const string Movable = "entity.a_crate.movable.indirect = 1\n";
    private const string Unlit = "entity.a_crate.movable.indirect = 0\n";

    private static void Move(WorldPresentation world, Vector3? position, float yaw = 0f)
    {
        world.Objects.Begin();
        if (position is { } at)
            world.Objects.Set("entity.a_crate", at, Turn(yaw));
        world.Objects.End();
    }

    private static Quaternion Turn(float yaw) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * MathUtil.DegToRad);

    public static TheoryData<string, Vector3, float, bool, string> Places => new()
    {
        { "at the wall", new Vector3(8f, 1.4f, 2.2f), 90f, false, "none" },
        { "in the door", new Vector3(11.2f, 1.4f, 0f), 0f, false, "none" },
        { "turned", new Vector3(7.7f, 1.4f, 0.6f), 30f, false, "none" },
        { "with a moved lamp", new Vector3(8f, 1.4f, 2.2f), 90f, true, "none" },
        { "under a coloured lamp", new Vector3(7.7f, 1.4f, 0.6f), 30f, false, "teal" },
        { "with endless lamps", new Vector3(7.7f, 1.4f, 0.6f), 30f, false, "none" },
    };

    [Theory]
    [MemberData(nameof(Places))]
    public void AMovedThingLightsLikeABakeWithIt(string name, Vector3 position, float yaw, bool hasLamp, string row)
    {
        if (row != "none")
            row = StreamedView.Colours.Rows.First(candidate => candidate.Secondary).Name;
        var settings = StreamedView.Settings();
        settings.ProbeAlbedoScale = 0.4f;
        var camera = InRoom;
        var lamp = new LightChange { Position = new Vector3(4f, 3f, -1f) };

        using var actual = _world.Open(settings, true, Lit(Rooms(Home, 0f, Movable, row)));
        actual.Draw(camera, settings);
        Change(actual.World);
        Move(actual.World, position, yaw);
        var picture = actual.Draw(camera, settings);
        var (sh, _) = actual.Probes.Read();

        // As before this existed: the thing is drawn and shaded there, but the light around it does not know.
        using var unlit = _world.Open(settings, true, Lit(Rooms(Home, 0f, Unlit, row)));
        Change(unlit.World);
        Move(unlit.World, position, yaw);
        var before = unlit.Draw(camera, settings);
        var (oldSh, _) = unlit.Probes.Read();

        var rooms = Lit(Rooms(position, yaw, "", row));
        if (hasLamp)
            rooms[0].Text = rooms[0].Text.Replace("a_lamp.transform.position = 6 3 0", "a_lamp.transform.position = 4 3 -1", StringComparison.Ordinal);
        using var baked = _world.Open(settings, true, rooms);
        var expected = baked.Draw(camera, settings);
        var (bakedSh, bakedAux) = baked.Probes.Read();

        var (sum, error, change) = (0.0, 0.0, 0.0);
        var worst = (Off: 0f, At: (0, 0, 0), Now: 0f, Then: 0f, Wanted: 0f);
        foreach (var (x, y, z) in StreamedView.InAir(1, 24))
        {
            if (bakedAux[StreamedView.Index(x, y, z) + 1] <= 127)
                continue;
            var (now, then, wanted) = (StreamedView.Light(sh, x, y, z), StreamedView.Light(oldSh, x, y, z), StreamedView.Light(bakedSh, x, y, z));
            sum += wanted;
            error += MathF.Abs(now - wanted);
            change += MathF.Abs(then - wanted);
            if (MathF.Abs(now - wanted) > worst.Off)
                worst = (MathF.Abs(now - wanted), (x, y, z), now, then, wanted);
        }
        var (toBake, beforeToBake) = (StreamedView.Difference(picture, expected), StreamedView.Difference(before, expected));
        output.WriteLine($"{name}: probes off by {error / sum:P2} of the light, {error / change:P1} of the change ({change / sum:P1}), worst at {worst.At}: {worst.Then} -> {worst.Now}, baked {worst.Wanted}; picture {toBake:F3} from the bake, {beforeToBake:F3} without (of 255)");
        StreamedView.Save(name, ("before", before), ("moved", picture), ("baked", expected));
        Assert.True(error < 0.3 * change, $"probes off by {error / change:P1} of the change");
        Assert.True(toBake < 0.6 * beforeToBake, $"picture {toBake:F3} from the bake, {beforeToBake:F3} without");

        // 0 = no end, the default of a lamp.
        (string Name, string Text)[] Lit((string Name, string Text)[] regions) => name == "with endless lamps" ? [.. regions.Select(region => (region.Name, region.Text.Replace("light.range = 40", "light.range = 0", StringComparison.Ordinal)))] : regions;

        void Change(WorldPresentation world)
        {
            if (!hasLamp)
                return;
            world.Lights.Begin();
            world.Lights.Set("entity.a_lamp", lamp);
            world.Lights.End();
        }
    }

    private static readonly CameraPose InRoom = new(new Vector3(2f, 2.2f, -2.6f), -115f * MathUtil.DegToRad, -0.15f);

    /// <summary>Far from the camera a thing changes nothing, so the light is the bake again, bit for bit; the window glides to and back from its light.</summary>
    [Fact]
    public void AThingThatLeavesLeavesTheBake()
    {
        var settings = StreamedView.Settings(true, 64);
        using var live = _world.Open(settings, false, Rooms(Home, 0f, Movable));
        live.World.Probes!.BakeAll();
        var away = new Vector3(0f, 1.4f, 400f);
        Move(live.World, away);
        live.Settle(InRoom, settings);
        var baked = live.Probes.Read();

        // The bake does not know of the thing at all.
        using (var plain = _world.Open(settings, true, WorldProbeTests.Rooms()))
        {
            plain.Draw(InRoom, settings);
            var bare = plain.Probes.Read();
            Assert.All(StreamedView.InAir(1, 24), probe => Assert.Equal(StreamedView.Light(bare.Sh, probe.X, probe.Y, probe.Z), StreamedView.Light(baked.Sh, probe.X, probe.Y, probe.Z)));
        }

        // Nothing jumps while it comes in and drives through the room.
        var brightest = StreamedView.InAir(1, 12).Max(probe => StreamedView.Light(baked.Sh, probe.X, probe.Y, probe.Z));
        var (last, largest) = (baked.Sh, 0f);
        for (var i = 0; i < 90; i++)
        {
            Move(live.World, new Vector3(3f + i * 0.06f, 1.4f, 0.4f), i);
            live.Frame(InRoom, settings);
            var next = live.Probes.Read().Sh;
            foreach (var (x, y, z) in StreamedView.InAir(1, 12))
                largest = MathF.Max(largest, MathF.Abs(StreamedView.Light(next, x, y, z) - StreamedView.Light(last, x, y, z)));
            last = next;
        }
        output.WriteLine($"at most {largest / brightest:P1} of the brightest probe in one frame");
        Assert.True(largest < 0.12f * brightest, $"a probe jumped by {largest / brightest:P1}");

        // The window settles on what a whole update gives at once.
        var end = new Vector3(8f, 1.4f, 1f);
        Move(live.World, end, 40f);
        live.Settle(InRoom, settings);
        using (var whole = _world.Open(settings, true, Rooms(Home, 0f, Movable)))
        {
            Move(whole.World, end, 40f);
            whole.Draw(InRoom, settings);
            Assert.Equal(whole.Probes.Read().Sh, live.Probes.Read().Sh);
        }

        Move(live.World, away);
        live.Settle(InRoom, settings);
        Assert.Equal(baked.Sh, live.Probes.Read().Sh);
        Assert.Equal(baked.Aux, live.Probes.Read().Aux);
    }

    [Fact]
    public void AMovingThingAllocatesNoManagedMemory()
    {
        var settings = StreamedView.Settings(true, 16);
        using var live = _world.Open(settings, false, Rooms(Home, 0f, Movable));
        live.World.Probes!.BakeAll();
        StreamedView.Unpin(live.World.Scene);
        live.Settle(InRoom, settings);
        var (frame, moves, first) = (0, 0, live.World.Scene.GiWindow!.First);
        for (var i = 0; i < 480; i++)
            Frame();
        moves = 0;
        var perFrame = ManagedAllocation.PerFrame(240, _ => Frame());
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame, the window moved {moves} times");
        Assert.True(moves > 4, $"the window moved {moves} times");
        Assert.Equal(0.0, perFrame);

        void Frame()
        {
            var way = MathF.Abs(frame++ % 240 - 120f) / 120f;
            Move(live.World, new Vector3(2f + way * 8f, 1.4f, 0f), way * 90f);
            live.Frame(InRoom with { Position = new Vector3(2f + way * 40f, 2f, 0f) }, settings);
            if (live.World.Scene.GiWindow!.First != first)
                moves++;
            first = live.World.Scene.GiWindow.First;
        }
    }

    /// <summary>More things than there are places: the nearest ones count, and places are given again.</summary>
    [Fact]
    public void ManyThingsShareThePlaces()
    {
        var settings = StreamedView.Settings(true, 16);
        var rooms = WorldProbeTests.Rooms();
        for (var i = 0; i < 12; i++)
            rooms[0].Text += RainWorldFolder.Box($"box_{i:00}", new Vector3(2f + i * 0.7f, 0.4f, 2f), new Vector3(0.5f)) + $"entity.box_{i:00}.movable.indirect = 1\n";
        using var view = _world.Open(settings, true, rooms);
        view.Draw(InRoom, settings);
        for (var round = 0; round < 6; round++)
        {
            view.World.Objects.Begin();
            for (var i = 0; i < 12; i++)
                view.World.Objects.Set($"entity.box_{i:00}", new Vector3(2f + i * 0.7f, 0.4f, (i + round) % 3 == 0 ? 300f : 2f), Quaternion.Identity);
            view.World.Objects.End();
            view.Draw(InRoom, settings);
        }
        foreach (var (x, y, z) in StreamedView.InAir(1, 12))
            Assert.True(float.IsFinite(StreamedView.Light(view.Probes.Read().Sh, x, y, z)));
    }

    /// <summary>The things are drawn where they are set, are in no cell, bake or voxels, and what the text cannot mean is refused.</summary>
    [Fact]
    public void ThingsAreOutsideOfWhatIsBaked()
    {
        var settings = StreamedView.Settings(true, 16);
        var plain = _world.Present(settings, true, WorldProbeTests.Rooms());
        var world = _world.Present(settings, true, Rooms(Home, 0f, Movable));
        Assert.Equal(plain.Scene.Instances.Count + 1, world.Scene.Instances.Count);
        Assert.Single(world.Scene.GiWindow!.Objects);
        Assert.Empty(_world.Present(settings, true, Rooms(Home, 0f, Unlit)).Scene.GiWindow!.Objects);

        world.Objects.Begin();
        Assert.Throws<ArgumentException>(() => world.Objects.Set("entity.a_crate", new Vector3(float.NaN), Quaternion.Identity));
        Assert.Throws<ArgumentException>(() => world.Objects.Set("entity.a_crate", Home, default));
        world.Objects.Set("entity.nothing", Home, Quaternion.Identity);
        world.Objects.End();

        var solid = Assert.Throws<SceneFormatException>(() => _world.Present(settings, true, Rooms(Home, 0f, Movable + "entity.a_crate.collider.shape = box\nentity.a_crate.collider.size = 1 1 1\n")));
        Assert.Contains("collider", solid.Message, StringComparison.Ordinal);
    }

    private static List<BvhTriangle> Crate()
    {
        var triangles = new List<BvhTriangle>();
        foreach (var normal in (ReadOnlySpan<Vector3>)[Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ])
        {
            var side = new Vector3(MathF.Abs(normal.Y), MathF.Abs(normal.Z), MathF.Abs(normal.X));
            var up = Vector3.Cross(normal, side);
            var (a, b, c, d) = (Corner(-1f, -1f), Corner(1f, -1f), Corner(1f, 1f), Corner(-1f, 1f));
            triangles.Add(new BvhTriangle(a, b, c, 0, false, true));
            triangles.Add(new BvhTriangle(a, c, d, 0, false, true));

            Vector3 Corner(float x, float y) => (normal + side * x + up * y) * Size * 0.5f;
        }
        return triangles;
    }

    /// <summary>GPU time per frame while things move in every frame, for docs/预研规划.md D22: set ZENGINE_GI_BENCH=1.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void MeasureFrames(int things)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_BENCH") != "1")
            return;
        var folder = Path.Combine(TestRepo.Root, "testbed", "assets", "worlds", "rain_house");
        var settings = new RenderSettings();
        settings.Apply(ParamFile.Load(Path.Combine(folder, "rain_house.params")), TextWriter.Null);
        settings.ProbeRealtime = true;
        var file = WorldFile.Load(Path.Combine(folder, "rain_house.world"));
        var log = new VoxelGiTests.OutputWriter(output);
        var content = WorldContent.Open(file, ComposedScene.Load(file, TestScenes.Prefabs()), TestRepo.Root, _world.Folder.PathOf("bench"), log, null, null);
        var world = new WorldPresentation(content, StreamedView.Colours, _world.Queue, false, log, true, (_world.Bakes, settings));
        world.Scene.PaletteOpen = StreamedView.Colours;
        world.Probes!.BakeAll();
        var lights = SceneLoader.ReadLights(content.Scene).Where(light => light.Type != LightType.Directional && !light.IsGlow).ToArray();
        var middle = lights[0].Position;
        var window = world.Scene.GiWindow!;
        var triangles = Crate();
        for (var i = 0; i < things; i++)
            window.Objects.Add(new GiObject(triangles, [new VoxelMaterial(0.4f, 0f, false)], window.VoxelSize));
        using var live = new StreamedView.View(world, true, log);
        live.Renderer.EnableGpuTiming();
        live.Settle(InRoom with { Position = middle }, settings);
        foreach (var walks in (ReadOnlySpan<bool>)[false, true])
        {
            var gpu = new List<double>();
            for (var i = 0; i < 480; i++)
            {
                for (var k = 0; k < things; k++)
                    window.Objects[k].Position = middle + new Vector3(MathF.Sin(i * 0.05f + k) * 2f + k % 3 * 3f - 3f, -1f, k / 3 * 4f - 4f);
                var way = walks ? MathF.Abs(i % 240 - 120f) * 0.2f : 0f;
                live.Frame(InRoom with { Position = middle + new Vector3(way, 0f, 0f) }, settings);
                if (i >= 32)
                    gpu.Add(live.Probes.Milliseconds);
            }
            gpu.Sort();
            output.WriteLine($"BENCH {things} thing(s), {lights.Length} lamps, {(walks ? "camera at 12 m/s" : "camera stands")}: GPU avg {gpu.Average():F2} ms, 95% {gpu[gpu.Count * 95 / 100]:F2}, max {gpu[^1]:F2}; {live.Probes.VideoBytes >> 20} MiB");
        }
    }
}
