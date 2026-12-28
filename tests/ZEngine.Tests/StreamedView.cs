using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Streaming;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>What the tests of the real-time probes of a streamed world share: small worlds, their pictures and their probes.</summary>
internal static unsafe class StreamedView
{
    /// <summary>Lets the windows follow the camera though the rooms of a test fit into them (<see cref="BoxWindow.Content"/>): for what a moving window does.</summary>
    public static void Unpin(Scene scene)
    {
        scene.ProbeWindow?.Content = null;
        scene.GiWindow?.Content = null;
        scene.MoistureWindow?.Content = null;
    }

    private const int Width = 320;
    private const int Height = 180;
    private const int Side = BoxWindow.Side * ProbeWindow.TileCells;
    private const int Levels = BoxWindow.Levels * ProbeWindow.TileCells;
    internal static readonly Palette Colours = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed", "assets", "palettes", "a2_shaft.open.palette"));

    internal static RenderSettings Settings(bool isRealtime = true, int rays = 256)
    {
        var settings = WorldProbeTests.Settings(rays);
        settings.BloomEnabled = false;
        settings.ProbeRealtime = isRealtime;
        settings.ProbeRealtimeRays = 128;
        return settings;
    }

    internal sealed class View : IDisposable
    {
        private readonly OffscreenTarget _target;
        private readonly Readback _readback;
        private readonly GpuDevice _gpu = GpuDevice.Create(null);

        public WorldPresentation World { get; }

        public View(WorldPresentation world, bool isLive, TextWriter? log = null)
        {
            World = world;
            _target = new OffscreenTarget(_gpu, Width, Height);
            _readback = new Readback(_gpu, Width, Height);
            Renderer = new Renderer(_gpu, world.Scene, _target.Format, log ?? TextWriter.Null);
            if (isLive)
                Renderer.FrameSeconds = 1.0 / 60.0;
        }

        public Renderer Renderer { get; }

        public StreamedProbes Probes => Renderer.StreamedProbes!;

        public byte[] Draw(CameraPose camera, RenderSettings settings)
        {
            Renderer.Render(_target, camera, settings, _readback);
            return (byte[])_readback.Pixels.Clone();
        }

        public void Frame(CameraPose camera, RenderSettings settings)
        {
            Renderer.Render(_target, camera, settings, null);
            WGPU.DevicePoll(_gpu.Device, WGPU.WGPU_TRUE, null);
        }

        public int Settle(CameraPose camera, RenderSettings settings)
        {
            var frames = 0;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            do
            {
                Frame(camera, settings);
                frames++;
            }
            while (Probes.IsBusy && DateTime.UtcNow < deadline);
            Assert.False(Probes.IsBusy, $"still busy after {frames} frames");
            return frames;
        }

        public void Dispose()
        {
            Assert.Equal(0, _gpu.ErrorCount);
            Renderer.Dispose();
            _readback.Dispose();
            _target.Dispose();
            _gpu.Dispose();
        }
    }

    /// <summary>A folder of worlds and the threads that load them.</summary>
    internal sealed class World(ITestOutputHelper output) : IDisposable
    {
        public RainWorldFolder Folder { get; } = new();

        public LoadQueue Queue { get; } = new();

        public LoadQueue Bakes { get; } = new(1);

        public View Open(RenderSettings settings, bool isWhole, params (string Name, string Text)[] regions) => new(Present(settings, isWhole, regions), !isWhole);

        public WorldPresentation Present(RenderSettings settings, bool waitForAll, params (string Name, string Text)[] regions)
        {
            var world = new WorldPresentation(Folder.Open(null, new StringWriter(), null, WorldProbeTests.Passages, regions), Colours, Queue, waitForAll, new VoxelGiTests.OutputWriter(output), true, (Bakes, settings));
            world.Scene.PaletteOpen = Colours;
            return world;
        }

        public void Dispose()
        {
            Bakes.Dispose();
            Queue.Dispose();
            Folder.Dispose();
        }
    }

    /// <summary>First of the four values of a probe by its number from the world origin, in the coefficients and in the aux texture.</summary>
    internal static int Index(int x, int y, int z) => 4 * ((x & (Side - 1)) + Side * ((y & (Levels - 1)) + Levels * (z & (Side - 1))));

    /// <summary>Mean light (c0) of a probe by its number from the world origin.</summary>
    internal static float Light(Half[] sh, int x, int y, int z) => (float)sh[Index(x, y, z)];

    /// <summary>The probes in the air of the rooms.</summary>
    internal static IEnumerable<(int X, int Y, int Z)> InAir(int from, int to)
    {
        for (var x = from; x < to; x++)
        {
            for (var y = 1; y < 4; y++)
            {
                for (var z = -3; z < 4; z++)
                {
                    if (x % 12 != 0)
                        yield return (x, y, z);
                }
            }
        }
    }

    /// <summary>Writes pictures to the folder ZENGINE_GI_PICTURES names, if any.</summary>
    internal static void Save(string name, params (string Kind, byte[] Picture)[] pictures)
    {
        if (Environment.GetEnvironmentVariable("ZENGINE_GI_PICTURES") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        foreach (var (kind, picture) in pictures)
            PngWriter.Write(Path.Combine(folder, $"{name.Replace(' ', '_')}-{kind}.png"), Width, Height, picture);
    }

    /// <summary>Mean difference of a channel (of 255).</summary>
    internal static double Difference(byte[] a, byte[] b)
    {
        var sum = 0L;
        for (var i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return sum / (a.Length * 0.75);
    }
}
