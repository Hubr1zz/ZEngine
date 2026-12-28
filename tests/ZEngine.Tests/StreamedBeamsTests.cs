using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>Beams of lamps in the fog of a streamed world (light.scatter_*): they come on top of the bake, near the camera (docs/预研规划.md D22 "光柱散射").</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class StreamedBeamsTests(ITestOutputHelper output) : IDisposable
{
    private const string Beam = "entity.a_lamp.light.scatter_intensity = 5\n";
    private static readonly CameraPose InRoom = new(new Vector3(2f, 2.2f, -2.6f), -2f, -0.15f);
    private readonly StreamedView.World _world = new(output);

    public void Dispose() => _world.Dispose();

    private static RenderSettings Settings(int rays = 128)
    {
        var settings = StreamedView.Settings(true, rays);
        (settings.FogEnabled, settings.FogDensity, settings.FogHeightDensity) = (true, 0.05f, 0f);
        return settings;
    }

    /// <summary>The rooms with a spot light in the first one that shines along it.</summary>
    private static (string Name, string Text)[] Rooms(string more = Beam)
    {
        var rooms = WorldProbeTests.Rooms();
        rooms[0].Text = rooms[0].Text.Replace("a_lamp.light.type = point", "a_lamp.light.type = spot", StringComparison.Ordinal).Replace("a_lamp.light.outer_cone = 45", "a_lamp.light.outer_cone = 20", StringComparison.Ordinal).Replace("a_lamp.transform.rotation = 0 0 0", "a_lamp.transform.rotation = -10 -90 0", StringComparison.Ordinal).Replace("a_lamp.transform.position = 6 3 0", "a_lamp.transform.position = 1.5 3 0", StringComparison.Ordinal) + more;
        return rooms;
    }

    /// <summary>The probes in the air of the first two rooms.</summary>
    private static float Sum(Half[] sh) => StreamedView.InAir(1, 24).Sum(probe => StreamedView.Light(sh, probe.X, probe.Y, probe.Z));

    /// <summary>The same light as in a scene that is not streamed, and nothing but the bake without a beam or without fog.</summary>
    [Fact]
    public void ABeamGivesWhatItGivesInAScene()
    {
        var settings = Settings(256);
        settings.ProbeRealtimeRays = 256;
        settings.ProbeBounces = 1; // a scene also sums the later bounces with its own rounding
        using var beam = _world.Open(settings, true, Rooms());
        beam.Draw(InRoom, settings);
        var with = Sum(beam.Probes.Read().Sh);
        Assert.Equal(1f, beam.Probes.BeamShare("a_lamp"));
        using var plain = _world.Open(settings, true, Rooms(""));
        plain.Draw(InRoom, settings);
        var bake = plain.Probes.Read().Sh;
        var without = Sum(bake);
        Assert.Equal(0f, plain.Probes.BeamShare("a_lamp"));

        using var gpu = GpuDevice.Create(null);
        var content = _world.Folder.Open(null, new StringWriter(), null, WorldProbeTests.Passages, Rooms());
        var scene = SceneLoader.Load(content.Scene, TestRepo.Root, TextWriter.Null);
        var volume = ProbeBaker.Bake(scene, settings);
        using var gi = new VoxelGi(gpu, VoxelGi.Voxelize(scene, settings, 0.125f), volume, 256);
        gi.Prepare(scene, settings);
        gi.TraceAll();
        gi.UpdateAll(gi.Plan(1));
        var dark = gi.Read();
        gi.Prepare(scene, settings, GiFog.From(AtmosphereSet.Blend(null, settings, Vector4.Zero), settings));
        gi.UpdateAll(gi.Plan(1));
        var lit = gi.Read();
        var wanted = 0f;
        var probes = StreamedView.InAir(1, 24).ToHashSet();
        for (var i = 0; i < lit.Count; i++)
        {
            var p = lit.Position(i);
            if (probes.Contains(((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z))))
                wanted += lit.ShOpen[i * 4] - dark.ShOpen[i * 4];
        }
        output.WriteLine($"beam: {with - without:G4} in the world, {wanted:G4} in a scene, the bake has {without:G4}");
        Assert.InRange((with - without) / wanted, 0.96f, 1.04f);

        settings.FogEnabled = false;
        beam.Draw(InRoom, settings);
        Assert.Equal(bake, beam.Probes.Read().Sh);
        // Still no glow: a beam that nobody sees lights nothing.
        Assert.Equal(1f, beam.Probes.BeamShare("a_lamp"));
    }

    /// <summary>A crate that moves into the beam, against the same crate written there.</summary>
    [Fact]
    public void AMovingThingStandsInTheBeam()
    {
        var settings = Settings();
        var (size, home, there) = (new Vector3(1.6f, 2.4f, 3f), new Vector3(8f, 1.4f, 2f), new Vector3(6f, 2f, 0f));
        using var actual = _world.Open(settings, true, Rooms(Beam + RainWorldFolder.Box("a_crate", home, size) + "entity.a_crate.movable.indirect = 1\n"));
        actual.World.Objects.Begin();
        actual.World.Objects.Set("entity.a_crate", there, Quaternion.Identity);
        actual.World.Objects.End();
        actual.Draw(InRoom, settings);
        var moved = actual.Probes.Read().Sh;
        using var baked = _world.Open(settings, true, Rooms(Beam + RainWorldFolder.Box("a_crate", there, size)));
        baked.Draw(InRoom, settings);
        var (expected, aux) = baked.Probes.Read();
        using var free = _world.Open(settings, true, Rooms());
        free.Draw(InRoom, settings);
        var open = free.Probes.Read().Sh;
        var (error, change, light) = (0f, 0f, 0f);
        foreach (var (x, y, z) in StreamedView.InAir(1, 24))
        {
            if (aux[StreamedView.Index(x, y, z) + 1] <= 127)
                continue;
            var wanted = StreamedView.Light(expected, x, y, z);
            light += wanted;
            error += MathF.Abs(StreamedView.Light(moved, x, y, z) - wanted);
            change += MathF.Abs(StreamedView.Light(open, x, y, z) - wanted);
        }
        output.WriteLine($"off by {error / light:P1} of the light, the crate changes {change / light:P1}");
        Assert.True(error < change * 0.15f, $"{error / change:P1} of the change");
    }

    /// <summary>GPU time per frame of a lamp that swings in every frame, for docs/预研规划.md D22: set ZENGINE_GI_BENCH=1.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasureFrames(bool hasBeam)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_BENCH") != "1")
            return;
        var settings = Settings(256);
        using var live = _world.Open(settings, false, Rooms(hasBeam ? Beam : ""));
        live.Renderer.EnableGpuTiming();
        live.World.Probes!.BakeAll();
        live.Settle(InRoom, settings);
        var times = new List<double>();
        for (var i = 0; i < 160; i++)
        {
            live.World.Lights.Begin();
            live.World.Lights.Set("entity.a_lamp", new LightChange { Direction = new Vector3(1f, -0.1f, 0.4f * MathF.Sin(i * 0.1f)) });
            live.World.Lights.End();
            live.Frame(InRoom, settings);
            if (i >= 32)
                times.Add(live.Probes.Milliseconds);
        }
        times.Sort();
        output.WriteLine($"beam {hasBeam}: GPU avg {times.Average():F2} ms, median {times[times.Count / 2]:F2}, 95% {times[times.Count * 95 / 100]:F2}, max {times[^1]:F2}; {live.Probes.VideoBytes >> 20} MiB");
    }

    /// <summary>In a window the glow goes while the beam comes, comes back when the lamp is too far for the probes, and a steady picture costs nothing.</summary>
    [Fact]
    public void TheGlowGivesWayAsTheBeamComes()
    {
        var settings = Settings(64);
        using var live = _world.Open(settings, false, Rooms());
        live.World.Probes!.BakeAll();
        var last = 0f;
        for (var frame = 0; frame < 2000 && last < 1f; frame++)
        {
            live.Frame(InRoom, settings);
            var share = live.Probes.BeamShare("a_lamp");
            Assert.InRange(share - last, 0f, 1f / settings.ProbeRealtimeFrames + 1e-4f);
            last = share;
        }
        Assert.Equal(1f, last);
        live.Settle(InRoom, settings);
        for (var i = 0; i < 4; i++)
        {
            live.Frame(InRoom, settings);
            Assert.Equal(0, live.Probes.Milliseconds);
            Assert.False(live.Probes.IsBusy);
        }

        // A lamp that swings all the time: the first frames make room.
        var turn = 0;
        for (var i = 0; i < 60; i++)
            Swing(i);
        Assert.Equal(0.0, ManagedAllocation.PerFrame(120, Swing));

        void Swing(int frame)
        {
            live.World.Lights.Begin();
            live.World.Lights.Set("entity.a_lamp", new LightChange { Direction = new Vector3(1f, -0.1f, 0.3f * MathF.Sin(++turn * 0.1f)) });
            live.World.Lights.End();
            live.Frame(InRoom, settings);
        }

        // Out of the window with the lamp, which leaves the beam no place in the probes.
        live.World.Lights.Begin();
        live.World.Lights.Set("entity.a_lamp", new LightChange { Position = new Vector3(1.5f, 3f, 60f) });
        live.World.Lights.End();
        live.Settle(InRoom, settings);
        Assert.Equal(0f, live.Probes.BeamShare("a_lamp"));

        // Nearer and turned towards the rooms it shines in: the beam is back though the lamp still stands outside the window
        // (32 m to either side of the rooms; it reaches 40 m).
        live.World.Lights.Begin();
        live.World.Lights.Set("entity.a_lamp", new LightChange { Position = new Vector3(1.5f, 3f, 40f), Direction = new Vector3(0f, 0f, -1f) });
        live.World.Lights.End();
        live.Settle(InRoom, settings);
        Assert.True(live.Probes.BeamShare("a_lamp") > 0f);
    }
}
