using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;
using static ZEngine.Tests.StreamedView;

namespace ZEngine.Tests;

/// <summary>Lamps of a streamed world that move, dim and go out: the picture and its probes against a bake of the world with the lamps written there (docs/预研规划.md D22 "流式世界的实时更新").</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class StreamedProbesTests(ITestOutputHelper output) : IDisposable
{
    private static readonly CameraPose InRoom = new(new Vector3(14f, 2f, 2f), -90f * MathUtil.DegToRad, -0.1f);

    private readonly RainWorldFolder _folder = new();
    private readonly LoadQueue _queue = new();
    private readonly LoadQueue _bakes = new(1);

    public void Dispose()
    {
        _bakes.Dispose();
        _queue.Dispose();
        _folder.Dispose();
    }

    private WorldPresentation Present(RenderSettings settings, bool waitForAll, params (string Name, string Text)[] regions) => Present(settings, new VoxelGiTests.OutputWriter(output), waitForAll, regions);

    private WorldPresentation Present(RenderSettings settings, TextWriter log, bool waitForAll, params (string Name, string Text)[] regions)
    {
        var world = new WorldPresentation(_folder.Open(null, new StringWriter(), null, WorldProbeTests.Passages, regions), Colours, _queue, waitForAll, log, true, (_bakes, settings));
        world.Scene.PaletteOpen = Colours;
        return world;
    }

    /// <summary>The rooms with the lamp of the first one elsewhere.</summary>
    private static (string Name, string Text)[] Rooms(Vector3 lamp, float intensity, string row = "none")
    {
        var rooms = WorldProbeTests.Rooms();
        rooms[0].Text = rooms[0].Text.Replace(WorldProbeTests.Lamp("a_lamp", new Vector3(6f, 3f, 0f), 50f), WorldProbeTests.Lamp("a_lamp", lamp, intensity).Replace("bounce_row = none", $"bounce_row = {row}", StringComparison.Ordinal), StringComparison.Ordinal);
        return rooms;
    }

    private static void Change(WorldPresentation world, LightChange? change)
    {
        world.Lights.Begin();
        if (change is { } now)
            world.Lights.Set("entity.a_lamp", now);
        world.Lights.End();
    }

    public static TheoryData<string, Vector3?, float, string> Changes => new()
    {
        { "moved", new Vector3(8.5f, 1.5f, 1.5f), 1f, "none" },
        { "a little", new Vector3(6.3f, 3f, 0f), 1f, "none" },
        { "brighter", null, 2.5f, "none" },
        { "off", null, 0f, "none" },
        { "with a row, moved", new Vector3(8.5f, 1.5f, 1.5f), 1f, "teal" },
        { "with a row, off", null, 0f, "teal" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void AChangedLampLightsLikeABakeOfIt(string name, Vector3? position, float brightness, string row)
    {
        if (row != "none")
            row = Colours.Rows.First(candidate => candidate.Secondary).Name;
        var settings = Settings();
        var home = new Vector3(6f, 3f, 0f);
        var camera = new CameraPose(new Vector3(10.5f, 2f, 2f), 90f * MathUtil.DegToRad, -0.1f);
        var world = Present(settings, true, Rooms(home, 50f, row));
        using var changed = new View(world, false);
        var before = changed.Draw(camera, settings);
        var (oldSh, oldAux) = changed.Probes.Read();
        Change(world, new LightChange { Position = position, Brightness = brightness });
        var actual = changed.Draw(camera, settings);
        var (sh, aux) = changed.Probes.Read();
        using var baked = new View(Present(settings, true, Rooms(position ?? home, 50f * brightness, row)), false);
        var expected = baked.Draw(camera, settings);
        var (bakedSh, bakedAux) = baked.Probes.Read();

        var (sum, error, change, brightest, worst) = (0.0, 0.0, 0.0, 0f, 0f);
        var (rowError, rowChange, count) = (0.0, 0.0, 0);
        foreach (var (x, y, z) in InAir(1, 24))
        {
            var (now, then, wanted) = (Light(sh, x, y, z), Light(oldSh, x, y, z), Light(bakedSh, x, y, z));
            sum += wanted;
            error += MathF.Abs(now - wanted);
            change += MathF.Abs(then - wanted);
            brightest = MathF.Max(brightest, then);
            worst = MathF.Max(worst, MathF.Abs(now - wanted));
            var at = StreamedView.Index(x, y, z) + 3;
            rowError += Math.Abs(aux[at] - bakedAux[at]);
            count++;
            rowChange += Math.Abs(oldAux[at] - bakedAux[at]);
        }
        var (toBake, toBefore) = (Difference(actual, expected), Difference(actual, before));
        output.WriteLine($"{name}: probes off by {error / sum:P2} of the new light, {error / change:P2} of the change, worst {worst / brightest:P2} of the brightest; row weights {rowError / count:F1} of {rowChange / count:F1} (of 255); picture {toBake:F3} from the bake, {toBefore:F3} from before (of 255)");
        Save(name, ("before", before), ("changed", actual), ("baked", expected));
        Assert.True(error < 0.1 * change || error < 0.01 * sum, $"probes off by {error / change:P1} of the change");
        Assert.True(rowError <= 0.2 * rowChange || rowError < 10 * count, $"row weights off by {rowError / count:F1}, changed by {rowChange / count:F1}");
        Assert.True(toBake < 1.0 && toBake < 0.2 * toBefore, $"picture {toBake:F3} from the bake, {toBefore:F3} from before");

        Change(world, null);
        Assert.Equal(before, changed.Draw(camera, settings));
        Assert.Equal(oldSh, changed.Probes.Read().Sh);
        Assert.Equal(oldAux, changed.Probes.Read().Aux);
    }

    /// <summary>
    /// probe.realtime is not written: a world in which nothing changes holds nothing for it and looks as with 0; the first lamp
    /// that is no longer as baked turns it on, and the picture is then the one of a world that had it on from the start.
    /// </summary>
    [Fact]
    public void WithoutTheKeyItTurnsOnWithTheFirstLampThatChanges()
    {
        var (unwritten, on, off) = (Settings(), Settings(), Settings(false));
        unwritten.ProbeRealtime = null;
        var home = new Vector3(6f, 3f, 0f);
        var camera = new CameraPose(new Vector3(10.5f, 2f, 2f), 90f * MathUtil.DegToRad, -0.1f);
        var world = Present(unwritten, true, Rooms(home, 50f));
        using var view = new View(world, false);
        var before = view.Draw(camera, unwritten);
        Assert.False(world.Scene.GiWindow!.IsWanted);
        Assert.Equal(0, view.Probes.VideoBytes);
        Assert.False(view.Probes.IsBusy);
        using (var never = new View(Present(off, true, Rooms(home, 50f)), false))
            Assert.Equal(never.Draw(camera, off), before);

        Change(world, new LightChange { Brightness = 0f });
        var changed = view.Draw(camera, unwritten);
        Assert.True(world.Scene.GiWindow.IsWanted);
        Assert.True(view.Probes.VideoBytes > 0);
        var always = Present(on, true, Rooms(home, 50f));
        using var expected = new View(always, false);
        expected.Draw(camera, on);
        Change(always, new LightChange { Brightness = 0f });
        var wanted = expected.Draw(camera, on);
        var (toWanted, toBefore) = (Difference(changed, wanted), Difference(changed, before));
        output.WriteLine($"picture {toWanted:F3} from the one that was on from the start, {toBefore:F3} from before (of 255)");
        Assert.True(toWanted < 0.05 && toWanted < 0.05 * toBefore, $"picture {toWanted:F3} from the one that was on from the start, {toBefore:F3} from before");
    }

    /// <summary>
    /// probe.realtime is not written: when the game changes a lamp without light.changes, the log names it and says what to
    /// write; with it the real-time probes were on from the start and nothing is said.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALampThatTheGameChangesWithoutTheMarkIsNamed(bool isMarked)
    {
        var settings = Settings();
        settings.ProbeRealtime = null;
        var rooms = WorldProbeTests.Rooms();
        if (isMarked)
            rooms[0].Text += "entity.a_lamp.light.changes = 1\n";
        var log = new StringWriter();
        var world = Present(settings, log, true, rooms);
        using var view = new View(world, false);
        view.Draw(InRoom, settings);
        Assert.Equal(isMarked, world.Scene.GiWindow!.IsWanted);
        Change(world, new LightChange { Brightness = 0.5f });
        view.Draw(InRoom, settings);
        output.WriteLine(log.ToString());
        Assert.True(world.Scene.GiWindow.IsWanted);
        Assert.Equal(!isMarked, log.ToString().Contains("write entity.a_lamp.light.changes = 1", StringComparison.Ordinal));
    }

    /// <summary>probe.realtime is not written: a light shaft, a lamp that the text says the game changes, or a thing that moves and shades, turns it on when the world is opened; 0 keeps it off.</summary>
    [Theory]
    [InlineData("entity.a_lamp.light.changes = 1\n", true)]
    [InlineData("entity.a_sun.light.type = directional\nentity.a_sun.light.changes = 1\n", false)]
    [InlineData("entity.a_lamp.light.scatter_intensity = 5\n", true)]
    [InlineData("entity.a_crate.movable.indirect = 1\n", true)]
    [InlineData("entity.a_crate.movable.indirect = 0\n", false)]
    [InlineData("", false)]
    public void WithoutTheKeyAShaftOrAMovingThingTurnsItOnAtOnce(string lines, bool isWanted)
    {
        var settings = Settings();
        settings.ProbeRealtime = null;
        var rooms = WorldProbeTests.Rooms();
        rooms[0].Text += RainWorldFolder.Box("a_crate", new Vector3(3f, 0.5f, 1f), new Vector3(0.5f)) + lines;
        Assert.Equal(isWanted, Present(settings, true, rooms).Scene.GiWindow!.IsWanted);
        settings.ProbeRealtime = false;
        Assert.Null(Present(settings, true, rooms).Scene.GiWindow);
    }

    /// <summary>At night a lamp that follows the sky (light.follow_sky) has less light to move, on surfaces and in the probes; a plain one has all of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALampThatFollowsTheSkyIsDimmedWithIt(bool isSky)
    {
        var night = Settings();
        night.Atmosphere = AtmosphereTests.Set("probe.sky_intensity = 0.2\n", "");
        var day = Settings();
        var (home, place) = (new Vector3(6f, 3f, 0f), new Vector3(8.5f, 1.5f, 1.5f));
        var camera = new CameraPose(new Vector3(10.5f, 2f, 2f), 90f * MathUtil.DegToRad, -0.1f);
        (string Name, string Text)[] With(Vector3 lamp, float intensity)
        {
            var rooms = Rooms(lamp, intensity);
            if (isSky)
                rooms[0].Text += "entity.a_lamp.light.follow_sky = 1\n";
            return rooms;
        }
        using var changed = new View(Present(night, true, With(home, 50f)), false);
        var before = changed.Draw(camera, night);
        Change(changed.World, new LightChange { Position = place });
        var actual = changed.Draw(camera, night);
        using var baked = new View(Present(night, true, With(place, 50f)), false);
        var expected = baked.Draw(camera, night);
        using var bright = new View(Present(day, true, With(place, 50f)), false);
        var byDay = bright.Draw(camera, day);
        using var dim = new View(Present(day, true, Rooms(place, 10f)), false);
        var asDim = dim.Draw(camera, day);
        var (toBake, toBefore, toDay, toDim) = (Difference(actual, expected), Difference(actual, before), Difference(expected, byDay), Difference(expected, asDim));
        output.WriteLine($"picture {toBake:F3} from the bake, {toBefore:F3} from before; the bake {toDay:F3} from the day, {toDim:F3} from a lamp of a fifth (of 255)");
        Assert.True(toBake < 1.0 && toBake < 0.2 * toBefore, $"picture {toBake:F3} from the bake, {toBefore:F3} from before");
        if (isSky)
            Assert.True(toDim < 0.2 * toDay, $"{toDim:F3} from a lamp of a fifth, {toDay:F3} from the day");
        else
            Assert.True(toDay < 0.2 * toDim, $"{toDay:F3} from the day, {toDim:F3} from a lamp of a fifth");
    }

    /// <summary>With no lamp changed the real-time probes are those of the bake, to the bit, wherever the window goes.</summary>
    [Fact]
    public void WithoutAChangeThePictureIsTheBake()
    {
        var (live, still) = (Settings(), Settings(false));
        using var actual = new View(Present(live, true, WorldProbeTests.Rooms()), false);
        using var expected = new View(Present(still, true, WorldProbeTests.Rooms()), false);
        foreach (var x in (ReadOnlySpan<float>)[14f, 40f, 3f])
        {
            var camera = InRoom with { Position = new Vector3(x, 2f, 2f) };
            Assert.Equal(expected.Draw(camera, still), actual.Draw(camera, live));
        }
    }

    /// <summary>In a window a change takes the frames it may, and ends where a picture without a clock is at once.</summary>
    [Fact]
    public void AWindowGlidesToTheSameLight()
    {
        var settings = Settings();
        var change = new LightChange { Position = new Vector3(8.5f, 1.5f, 1.5f), Brightness = 1.5f };
        var still = Present(settings, true, WorldProbeTests.Rooms());
        Change(still, change);
        using var expected = new View(still, false);
        var picture = expected.Draw(InRoom, settings);
        var world = Present(settings, false, WorldProbeTests.Rooms());
        world.Probes!.BakeAll();
        using var live = new View(world, true);
        output.WriteLine($"ready after {live.Settle(InRoom, settings)} frames, {live.Probes.VideoBytes >> 20} MiB");
        var before = Light(live.Probes.Read().Sh, 8, 2, 1);
        Change(world, change);
        var (frames, last, largest) = (0, before, 0f);
        do
        {
            live.Frame(InRoom, settings);
            frames++;
            var now = Light(live.Probes.Read().Sh, 8, 2, 1);
            largest = MathF.Max(largest, MathF.Abs(now - last));
            last = now;
        }
        while (live.Probes.IsBusy && frames < 100);
        output.WriteLine($"{frames} frames, from {before} to {last}, at most {largest} in one");
        Assert.InRange(frames, settings.ProbeRealtimeFrames * 2 - 1, settings.ProbeRealtimeFrames * 2 + 2);
        Assert.True(largest < 1.3f * MathF.Abs(last - before) / settings.ProbeRealtimeFrames, $"{largest} in one frame");
        Assert.Equal(expected.Probes.Read().Sh, live.Probes.Read().Sh);
        Assert.Equal(expected.Probes.Read().Aux, live.Probes.Read().Aux);
        Assert.True(Difference(picture, live.Draw(InRoom, settings)) < 0.05);
    }

    /// <summary>While the camera walks and the window follows it, the probes near a changed lamp stay as they are, never jump, and in the end nothing of the way is left.</summary>
    [Fact]
    public void AMovingWindowDoesNotShow()
    {
        var settings = Settings();
        var change = new LightChange { Position = new Vector3(8.5f, 1.5f, 1.5f), Brightness = 2f };
        var world = Present(settings, false, WorldProbeTests.Rooms());
        world.Probes!.BakeAll();
        Change(world, change);
        using var live = new View(world, true);
        Unpin(world.Scene);
        var at = new Vector3(2f, 2f, 2f);
        live.Settle(InRoom with { Position = at }, settings);
        var window = world.Scene.GiWindow!;
        var watched = InAir(1, 12).ToArray();
        var settled = watched.Select(probe => Light(live.Probes.Read().Sh, probe.X, probe.Y, probe.Z)).ToArray();
        var brightest = settled.Max();
        var last = (float[])settled.Clone();
        var (moves, first, largest, drift, frames) = (0, window.First, 0f, 0f, 0);
        // In a circle at 12 m/s, so far that the window moves in every direction and the room never comes near its edge.
        var from = at;
        for (var i = 0; i <= 600; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 300f);
            at = from + new Vector3(9.5f * (1f - cos), 6f * sin, 9.5f * sin);
            live.Frame(InRoom with { Position = at }, settings);
            frames++;
            var sh = live.Probes.Read().Sh;
            if (window.First != first)
                moves++;
            first = window.First;
            for (var k = 0; k < watched.Length; k++)
            {
                var now = Light(sh, watched[k].X, watched[k].Y, watched[k].Z);
                largest = MathF.Max(largest, MathF.Abs(now - last[k]));
                drift = MathF.Max(drift, MathF.Abs(now - settled[k]));
                last[k] = now;
            }
        }
        output.WriteLine($"{moves} moves in {frames} frames; at most {largest / brightest:P2} of the brightest probe in one frame, {drift / brightest:P2} in all");
        Assert.True(moves > 4, $"{moves} moves");
        Assert.True(largest < 0.02f * brightest, $"a probe jumped by {largest / brightest:P2} of the brightest");
        var end = InRoom with { Position = at };
        live.Settle(end, settings);

        var fresh = Present(settings, true, WorldProbeTests.Rooms());
        Change(fresh, change);
        using var expected = new View(fresh, false);
        expected.Draw(end, settings);
        Assert.Equal(expected.Renderer.StreamedProbes!.Read().Sh.Length, live.Probes.Read().Sh.Length);
        var (freshSh, liveSh) = (expected.Probes.Read().Sh, live.Probes.Read().Sh);
        var worst = watched.Max(probe => MathF.Abs(Light(freshSh, probe.X, probe.Y, probe.Z) - Light(liveSh, probe.X, probe.Y, probe.Z)));
        output.WriteLine($"after the way back at most {worst / brightest:P3} off");
        Assert.True(worst < 0.005f * brightest, $"{worst / brightest:P2} off a fresh window");

        // Out again: the lamp is as baked, and so are all probes.
        Change(world, null);
        live.Settle(end, settings);
        Change(fresh, null);
        expected.Draw(end, settings);
        Assert.Equal(expected.Probes.Read().Sh, live.Probes.Read().Sh);
        Assert.Equal(expected.Probes.Read().Aux, live.Probes.Read().Aux);
    }

    [Fact]
    public void AMovingLampAndWindowAllocateNoManagedMemory()
    {
        var settings = Settings(true, 16);
        var world = Present(settings, false, WorldProbeTests.Rooms());
        world.Probes!.BakeAll();
        using var live = new View(world, true);
        Unpin(world.Scene);
        live.Settle(InRoom, settings);
        var (frame, moves, first) = (0, 0, world.Scene.GiWindow!.First);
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
            Change(world, new LightChange { Position = new Vector3(2f + way * 8f, 2f, 0f) });
            live.Frame(InRoom with { Position = new Vector3(2f + way * 40f, 2f, 0f) }, settings);
            if (world.Scene.GiWindow!.First != first)
                moves++;
            first = world.Scene.GiWindow.First;
        }
    }

    /// <summary>The direct light: a changed lamp shines where it is now, wherever it is written, its glow goes with it, and what is not set any more is as in the text.</summary>
    [Fact]
    public void ChangedLampsShineWhereTheyAre()
    {
        var settings = Settings(true, 16);
        // Far enough that the cells of the second yard are not loaded from the first.
        var far = RainWorldFolder.Region("far", new Vector3(500f, 2f, 0f), new Vector3(12f, 4f, 8f)) + RainWorldFolder.Box("far_floor", new Vector3(500f, 0f, 0f), new Vector3(12f, 0.2f, 8f)) + WorldProbeTests.Lamp("far_lamp", new Vector3(500f, 3f, 0f), 30f) + "entity.far_lamp.light.scatter_intensity = 5\n";
        var log = new StringWriter();
        var content = _folder.Open(null, new StringWriter(), WorldProbeTests.Room("a", 0f, 50f, false, false), ("far", far));
        var world = new WorldPresentation(content, Colours, _queue, true, log, true, (_bakes, settings));
        using var view = new View(world, false);
        Assert.Equal(["a_lamp 6 50"], Shining());

        Set(("entity.far_lamp", new LightChange { Position = new Vector3(3f, 3f, 0f), Brightness = 2f }));
        var glow = SceneLoader.ReadLights(content.Scene).Single(light => light.IsGlow);
        var beam = Vector3.Distance(glow.Position, new Vector3(500f, 3f, 0f));
        Assert.Equal(["a_lamp 6 50", "far_lamp 3 60", "far_lamp glow 10"], Shining());
        Assert.Equal(beam, Vector3.Distance(world.Scene.Lights.Single(light => light.IsGlow).Position, new Vector3(3f, 3f, 0f)), 0.001f);

        Set(("entity.a_lamp", new LightChange { Brightness = 0f }), ("entity.nothing", new LightChange { Brightness = 0f }));
        Assert.Empty(Shining());
        Set(("entity.nothing", new LightChange { Brightness = 0f }));
        Assert.Equal(["a_lamp 6 50"], Shining());
        Assert.Empty(world.Scene.GiWindow!.Changes);
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("entity.nothing", StringComparison.Ordinal));

        Assert.Throws<ArgumentException>(() => world.Lights.Set("entity.a_lamp", new LightChange { Direction = Vector3.Zero }));
        Assert.Throws<ArgumentException>(() => world.Lights.Set("entity.a_lamp", new LightChange { Brightness = float.NaN }));

        void Set(params (string Entity, LightChange Change)[] changes)
        {
            world.Lights.Begin();
            foreach (var (entity, change) in changes)
                world.Lights.Set(entity, change);
            world.Lights.End();
        }

        string[] Shining()
        {
            view.Frame(InRoom with { Position = new Vector3(4f, 2f, 0f) }, settings);
            return [.. world.Scene.Lights.Select(light => FormattableString.Invariant($"{light.Name} {(light.IsGlow ? "glow" : $"{light.Position.X:0.##}")} {light.Intensity:0.##}")).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Voxels are derived once per region, and again only for the region that was edited.</summary>
    [Fact]
    public void VoxelsAreKept()
    {
        Assert.Contains("4 of 4", Derived(WorldProbeTests.Rooms()), StringComparison.Ordinal);
        Assert.Equal("", Derived(WorldProbeTests.Rooms()));
        // The strength of a lamp is nothing to them.
        Assert.Equal("", Derived(WorldProbeTests.Rooms(30f)));
        var rooms = WorldProbeTests.Rooms();
        rooms[2].Text += RainWorldFolder.Box("c_table", new Vector3(30f, 0.6f, 1f), new Vector3(1f, 1f, 1f));
        Assert.Contains("1 of 4", Derived(rooms), StringComparison.Ordinal);

        string Derived((string Name, string Text)[] regions)
        {
            var log = new StringWriter();
            var settings = Settings(true, 16);
            var content = _folder.Open(null, new StringWriter(), null, WorldProbeTests.Passages, regions);
            var materials = content.Regions.SelectMany(region => region.Index.Materials).ToArray();
            var first = new int[content.Regions.Count];
            for (var i = 1; i < first.Length; i++)
                first[i] = first[i - 1] + content.Regions[i - 1].Index.Materials.Count;
            var voxels = new WorldVoxels(content, new WorldProbes(content, materials, first, Colours, settings, _bakes, new StringWriter()), settings, _bakes, log);
            Assert.True(voxels.IsReady(true));
            return log.ToString();
        }
    }

    /// <summary>Voxels that cannot be written leave a window with the baked light, and do not end the game.</summary>
    [Fact]
    public void WithoutVoxelsTheLightStaysBaked()
    {
        var settings = Settings(true, 16);
        var log = new StringWriter();
        using (var whole = new View(Present(settings, true, WorldProbeTests.Rooms()), false))
            whole.Frame(InRoom, settings);
        // Folders in the place of the files.
        foreach (var file in Directory.GetFiles(_folder.PathOf("cache"), "*.voxels", SearchOption.AllDirectories))
        {
            File.Delete(file);
            Directory.CreateDirectory(file);
        }
        var world = new WorldPresentation(_folder.Open(null, new StringWriter(), null, WorldProbeTests.Passages, WorldProbeTests.Rooms()), Colours, _queue, false, log, true, (_bakes, settings));
        using var view = new View(world, true);
        for (var i = 0; i < 400 && !log.ToString().Contains("voxels: error", StringComparison.Ordinal); i++)
        {
            view.Frame(InRoom, settings);
            Thread.Sleep(5);
        }
        view.Frame(InRoom, settings);
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("voxels: error", StringComparison.Ordinal));
        Assert.False(world.Scene.GiWindow!.IsPlaced);
    }

    /// <summary>GPU time per frame while a lamp changes in every frame and the camera walks, and the longest frames of the CPU, for docs/预研规划.md D22: set ZENGINE_GI_BENCH=1.</summary>
    [Theory]
    [InlineData("three_rooms", "entity.hall_lamp")]
    [InlineData("rain_house", "entity.lower_lamp")]
    public void MeasureFrames(string name, string lamp)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_BENCH") != "1")
            return;
        var folder = Path.Combine(TestRepo.Root, "testbed", "assets", "worlds", name);
        var parameters = ParamFile.Load(Path.Combine(folder, $"{name}.params"));
        var settings = new RenderSettings();
        settings.Apply(parameters, TextWriter.Null);
        settings.ProbeRealtime = true;
        var file = WorldFile.Load(Path.Combine(folder, $"{name}.world"));
        var log = new VoxelGiTests.OutputWriter(output);
        var content = WorldContent.Open(file, ComposedScene.Load(file, TestScenes.Prefabs()), TestRepo.Root, _folder.PathOf("bench"), log, null, null);
        var world = new WorldPresentation(content, Colours, _queue, false, log, true, (_bakes, settings));
        world.Scene.PaletteOpen = Colours;
        world.Probes!.BakeAll();
        var lights = SceneLoader.ReadLights(content.Scene).Where(light => light.Type != LightType.Directional && !light.IsGlow).ToArray();
        output.WriteLine($"{lights.Length} lamps: {string.Join(", ", lights.Select(light => light.Name))}");
        lamp = lights.Any(light => $"entity.{light.Name}" == lamp) ? lamp : $"entity.{lights[0].Name}";
        var middle = lights.First(light => $"entity.{light.Name}" == lamp).Position;
        using var live = new View(world, true, log);
        live.Renderer.EnableGpuTiming();
        live.Settle(InRoom with { Position = middle }, settings);
        foreach (var walks in (ReadOnlySpan<bool>)[false, true])
        {
            var (gpu, cpu) = (new List<double>(), new List<double>());
            for (var i = 0; i < 480; i++)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                world.Lights.Begin();
                world.Lights.Set(lamp, new LightChange { Position = middle + new Vector3(MathF.Sin(i * 0.05f), 0f, 0f), Brightness = 1.5f });
                world.Lights.End();
                var way = walks ? MathF.Abs(i % 240 - 120f) * 0.2f : 0f;
                live.Frame(InRoom with { Position = middle + new Vector3(way, 0f, 0f) }, settings);
                if (i < 32)
                    continue;
                cpu.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                gpu.Add(live.Probes.Milliseconds);
            }
            gpu.Sort();
            cpu.Sort();
            output.WriteLine($"{name}, {(walks ? "camera at 12 m/s" : "camera stands")}: GPU avg {gpu.Average():F2} ms, 95% {gpu[gpu.Count * 95 / 100]:F2}, max {gpu[^1]:F2}; frame (CPU, with waiting for the GPU) median {cpu[cpu.Count / 2]:F2}, max {cpu[^1]:F2}; {live.Probes.VideoBytes >> 20} MiB");
        }
    }
}
