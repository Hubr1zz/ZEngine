using System.Numerics;
using ZEngine.Render;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>The picture of a streamed world on a real device: what leaves view distance leaves the GPU, and comes back the same.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class StreamingGpuTests
{
    private const int Size = 160;

    private static readonly CameraPose Hall = new(new Vector3(-6.5f, 2.6f, 4.5f), -1.13f, -0.14f);

    private static readonly CameraPose Away = Hall with { Position = new Vector3(1000f, 0f, 0f) };

    private static WorldPresentation Present(OpenWorld rooms, bool waitForAll)
    {
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var presentation = new WorldPresentation(rooms.Content, palette, rooms.Queue, waitForAll, rooms.Log);
        presentation.Scene.PaletteOpen = palette;
        presentation.Scene.PaletteClosed = palette;
        return presentation;
    }

    [Fact]
    public void LeavingAndComingBackLeaksNothingAndShowsTheSamePicture()
    {
        using var rooms = OpenWorld.Rooms();
        var presentation = Present(rooms, waitForAll: true);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var settings = new RenderSettings();
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            renderer.Render(target, Hall, settings, readback);
            var first = (byte[])readback.Pixels.Clone();
            var shown = presentation.Stats;
            Assert.True(shown.Wanted > 0 && shown.GpuBytes > 0);
            Assert.Equal(shown.Wanted, shown.Shown);
            for (var lap = 0; lap < 3; lap++)
            {
                renderer.Render(target, Away, settings, readback);
                // Lingers in case the camera turns back.
                Assert.Equal((0, shown.GpuBytes), (presentation.Stats.Wanted, presentation.Stats.GpuBytes));
                for (var i = 0; i <= WorldPresentation.LingerFrames; i++)
                    renderer.Render(target, Away, settings, null);
                Assert.Equal(default, presentation.Stats);
                renderer.Render(target, Hall, settings, readback);
                Assert.Equal(shown, presentation.Stats);
                Assert.Equal(first, readback.Pixels);
            }
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>Shown blocks take mesh slots and pool room; once freed both are back where they started, and showing them again gives the same picture.</summary>
    [Fact]
    public void FreedBlocksGiveBackTheirSlotsAndPoolRoom()
    {
        using var rooms = OpenWorld.Rooms();
        var presentation = Present(rooms, waitForAll: true);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var settings = new RenderSettings();
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            renderer.Render(target, Away, settings, null);
            var meshes = renderer.Meshes;
            var pool = renderer.MeshPool;
            var empty = (meshes.SlotsUsed, meshes.LiveCount, pool.VerticesUsed, pool.IndicesUsed);
            renderer.Render(target, Hall, settings, readback);
            var first = (byte[])readback.Pixels.Clone();
            var shown = (meshes.SlotsUsed, meshes.LiveCount, pool.VerticesUsed, pool.IndicesUsed);
            Assert.True(shown.SlotsUsed > empty.SlotsUsed && shown.LiveCount > 0 && shown.VerticesUsed > empty.VerticesUsed && shown.IndicesUsed > empty.IndicesUsed, $"shown {shown}, empty {empty}");
            for (var lap = 0; lap < 2; lap++)
            {
                // Hidden at once (not drawn), freed after lingering.
                renderer.Render(target, Away, settings, null);
                Assert.Equal(0, meshes.LiveCount);
                for (var i = 0; i <= WorldPresentation.LingerFrames; i++)
                    renderer.Render(target, Away, settings, null);
                Assert.Equal(default, presentation.Stats);
                Assert.Equal(empty, (meshes.SlotsUsed, meshes.LiveCount, pool.VerticesUsed, pool.IndicesUsed));
                renderer.Render(target, Hall, settings, readback);
                Assert.Equal(shown, (meshes.SlotsUsed, meshes.LiveCount, pool.VerticesUsed, pool.IndicesUsed));
                Assert.Equal(first, readback.Pixels);
            }
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void AWindowNeverWaitsAfterItsFirstFrameAndSettlesOnTheSamePicture()
    {
        using var rooms = OpenWorld.Rooms(slowdown: 10);
        var presentation = Present(rooms, waitForAll: false);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var settings = new RenderSettings();
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            renderer.Render(target, Away, settings, null);
            renderer.Render(target, Hall, settings, null);
            Assert.True(presentation.Stats.Wanted > 0);
            Assert.Equal(0, presentation.Stats.Shown);
            for (var i = 0; i < 2000 && presentation.Stats.Shown < presentation.Stats.Wanted; i++)
            {
                renderer.Render(target, Hall, settings, null);
                Thread.Sleep(5);
            }
            Assert.Equal(presentation.Stats.Wanted, presentation.Stats.Shown);
            renderer.Render(target, Hall, settings, readback);
        }
        using var waiting = OpenWorld.Rooms();
        var reference = Headless.Render(Present(waiting, waitForAll: true).Scene, Size, Size, settings, Hall, log: TextWriter.Null);
        Assert.Equal(reference.Pixels, readback.Pixels);
        Assert.Equal(0, gpu.ErrorCount);
    }
}
